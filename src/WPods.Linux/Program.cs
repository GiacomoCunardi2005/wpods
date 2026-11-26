using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using WPods.Core;

namespace WPods.Linux;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("This build of WPods requires Linux."); return 1; }
        if (args.Contains("--help"))
        {
            Console.WriteLine("WPods Linux: WPods.Linux [--no-browser]\nPair AirPods using your desktop's Bluetooth settings before connecting.");
            return 0;
        }
        if (args.Any(a => a != "--no-browser")) { Console.Error.WriteLine("Unknown option. Use --help."); return 1; }
        string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !Path.IsPathRooted(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        string folder = Path.Combine(config, "wpods");
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string instancePath = Path.Combine(folder, "instance.json");
        FileStream instance;
        try
        {
            instance = new FileStream(Path.Combine(folder, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(instancePath));
                string? existing = document.RootElement.GetProperty("url").GetString();
                if (existing is not null && Uri.TryCreate(existing, UriKind.Absolute, out Uri? uri)
                    && uri.Scheme == "http" && uri.Host == "127.0.0.1")
                {
                    if (!args.Contains("--no-browser")) OpenBrowser(existing);
                    Console.WriteLine("WPods is already running.");
                    return 0;
                }
            }
            catch (Exception e) when (e is IOException or JsonException) { }
            Console.Error.WriteLine("WPods is starting in another process. Try again in a moment.");
            return 1;
        }
        using (instance)
        {
            try
            {
                var preferences = new Preferences(Path.Combine(folder, "settings.json"));
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                {
                    Args = [], ContentRootPath = AppContext.BaseDirectory, WebRootPath = "wwwroot",
                });
                builder.Configuration.Sources.Clear();
                // Ignore ASPNETCORE_URLS and other endpoint configuration: this service is local to the desktop.
                builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
                builder.Logging.ClearProviders(); // request URLs and credentials must not enter logs
                builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
                var runner = new ProcessRunner();
                var controller = new LinuxController(new Bluez(runner), preferences, runner);
                builder.Services.AddSingleton(controller);
                builder.Services.AddHostedService(_ => controller);
                await using WebApplication app = builder.Build();
                string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string? authority = null;
                app.Use(async (context, next) =>
                {
                    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    context.Response.Headers.CacheControl = "no-store";
                    if (context.Request.Host.Value != authority
                        || context.Request.Headers.Origin.Count > 0 && context.Request.Headers.Origin != "http://" + authority)
                    { context.Response.StatusCode = 403; return; }
                    if (context.Request.Path.StartsWithSegments("/api")
                        && context.Request.Headers.Authorization != "Bearer " + token)
                    { context.Response.StatusCode = 401; return; }
                    await next(context);
                });
                app.UseDefaultFiles();
                app.UseStaticFiles();
                app.MapGet("/api/state", () => controller.Snapshot());
                app.MapPost("/api/command", async (Command command, HttpContext context, CancellationToken ct) =>
                {
                    try
                    {
                        if (command.Action == "quit")
                        {
                            context.Response.OnCompleted(() => { app.Lifetime.StopApplication(); return Task.CompletedTask; });
                            return Results.Ok();
                        }
                        await controller.CommandAsync(command.Action, command.Device, command.Control, command.Value, ct);
                        return Results.Ok();
                    }
                    catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
                    {
                        return Results.BadRequest(new { error = e is OperationCanceledException ? "Connection cancelled or timed out. Retry Connect." : e.Message });
                    }
                });
                app.MapGet("/LICENSE.txt", () => Results.File(Path.Combine(AppContext.BaseDirectory, "LICENSE.txt"), "text/plain"));
                app.MapGet("/THIRD-PARTY-NOTICES.txt", () => Results.File(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"), "text/plain"));
                await app.StartAsync();
                string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                authority = new Uri(address).Authority;
                string url = address + "/#" + token;
                await File.WriteAllTextAsync(instancePath, JsonSerializer.Serialize(new { url }));
                File.SetUnixFileMode(instancePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine("WPods is running. Open it from your applications menu. Press Ctrl+C to stop.");
                if (!args.Contains("--no-browser")) OpenBrowser(url);
                await app.WaitForShutdownAsync();
                return 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine(e.Message); return 1; }
            finally { File.Delete(instancePath); Log.Flush(); }
        }
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            var info = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            info.ArgumentList.Add(url);
            Process.Start(info)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        { Console.Error.WriteLine("Could not open a browser. Install xdg-utils and launch WPods again."); }
    }

    private sealed record Command(string Action, string? Device, string? Control, JsonElement Value);
}
