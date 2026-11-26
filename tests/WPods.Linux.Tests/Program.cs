using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using WPods.Core;
using WPods.Linux;

namespace WPods.Linux.Tests;

// Dependency-free integration runner: a failing check gives CI a nonzero exit code.
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal static partial class Program
{
    private static readonly BluezDevice Device = new("/org/bluez/hci1/dev_11_22_33_44_55_66", "11:22:33:44:55:66", "AA:BB:CC:DD:EE:FF", "My AirPods", true, 0x2014);

    public static async Task<int> Main(string[] args)
    {
        (string Name, Func<Task> Run)[] checks = [
            ("BlueZ discovery, renamed pairs and adapter selection", TestBluez),
            ("Native Linux packet boundaries, cancellation and peer loss", TestNative),
            ("AAP handshake, batteries, ears and validated controls", TestSession),
            ("AAP disconnect during initialization", TestClosedHandshake),
            ("Reconnect, explicit disconnect and device switching", TestController),
            ("Cancel while BlueZ is connecting", TestCancel),
            ("MPRIS pause/resume only on the selected audio output", TestEarPause),
            ("Local dashboard authentication, binding and shutdown", () => TestDashboard(args.Single())),
            ("Stereo mic Matroska framing for the ffmpeg decoder", TestStereoMicFraming),
        ];
        int failures = 0;
        foreach ((string name, Func<Task> run) in checks)
        {
            try { await run().WaitAsync(TimeSpan.FromSeconds(45)); Console.WriteLine($"PASS {name}"); }
            catch (Exception e) { failures++; Console.Error.WriteLine($"FAIL {name}: {e}"); }
        }
        return failures == 0 ? 0 : 1;
    }

    private static Task TestBluez()
    {
        static object Variant(string type, object value) => new { type, data = value };
        var objects = new Dictionary<string, object>
        {
            ["/org/bluez/hci1"] = new Dictionary<string, object> { ["org.bluez.Adapter1"] = new {
                Address = Variant("s", Device.AdapterAddress), Powered = Variant("b", true) } },
            [Device.Path] = new Dictionary<string, object> { ["org.bluez.Device1"] = new {
                Address = Variant("s", Device.Address), Adapter = Variant("o", "/org/bluez/hci1"),
                Alias = Variant("s", "Renamed headphones"), Connected = Variant("b", true),
                Paired = Variant("b", true), Modalias = Variant("s", "bluetooth:v004Cp2014d0001") } },
            ["/org/bluez/hci1/unpaired"] = new Dictionary<string, object> { ["org.bluez.Device1"] = new {
                Address = Variant("s", "00:00:00:00:00:01"), Adapter = Variant("o", "/org/bluez/hci1"),
                Name = Variant("s", "AirPods"), Paired = Variant("b", false) } },
        };
        BluezSnapshot snapshot = Bluez.Parse(JsonSerializer.Serialize(new { type = "a{oa{sa{sv}}}", data = new[] { objects } }));
        Equal(true, snapshot.Powered);
        Equal(1, snapshot.Devices.Count);
        Equal(Device.AdapterAddress, snapshot.Devices[0].AdapterAddress);
        Equal((ushort)0x2014, snapshot.Devices[0].ProductId);
        Equal("Renamed headphones", snapshot.Devices[0].Name);
        byte[] address = L2cap.Address(Device.Address, 0x1001);
        Equal("1F00011066554433221100000000", Convert.ToHexString(address));
        return Task.CompletedTask;
    }

    private static async Task TestStereoMicFraming()
    {
        byte[] header = StereoMic.Header();
        Equal("1A45DFA3", Convert.ToHexString(header, 0, 4));
        byte[] first = StereoMic.Block([0x01, 0x02], 0), second = StereoMic.Block([0x01, 0x02], 1);
        Equal("1F43B675", Convert.ToHexString(first, 0, 4)); // a Cluster opens every 10 s of blocks
        Equal("A3", Convert.ToHexString(second, 0, 1));
        Equal(true, StereoMic.Block([0x01], 1000)[0] == 0x1F);
        string file = Path.Combine(Path.GetTempPath(), $"wpods-mic-{Environment.ProcessId}.mkv");
        await File.WriteAllBytesAsync(file, [.. header, .. first, .. second]);
        try
        {
            // ffprobe must see the AAC-ELD AudioSpecificConfig as the track's codec parameters.
            string probe = await new ProcessRunner().RunAsync("ffprobe", ["-v", "error", "-show_entries",
                "stream=codec_name,sample_rate,channels", "-of", "csv=p=0", file], CancellationToken.None);
            Equal("aac,48000,1", probe.Trim());
        }
        catch (IOException e) when (e.Message.StartsWith("Cannot start")) { Console.WriteLine("SKIP ffprobe not installed"); }
        finally { File.Delete(file); }
    }

    private static async Task TestNative()
    {
        int[] pair = new int[2];
        Equal(0, socketpair(1 /* AF_UNIX */, 5 | 0x800 | 0x80000, 0, pair));
        await using var first = new L2cap(new SafeFileHandle(pair[0], true));
        var second = new L2cap(new SafeFileHandle(pair[1], true));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await first.SendAsync([1, 2, 3], timeout.Token);
        await first.SendAsync([4, 5], timeout.Token);
        Equal("010203", Convert.ToHexString(await second.ReceiveAsync(timeout.Token)));
        Equal("0405", Convert.ToHexString(await second.ReceiveAsync(timeout.Token)));
        byte[] large = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        await second.SendAsync(large, timeout.Token);
        Equal(Convert.ToHexString(large), Convert.ToHexString(await first.ReceiveAsync(timeout.Token)));
        using var cancel = new CancellationTokenSource(150);
        await Throws<OperationCanceledException>(() => first.ReceiveAsync(cancel.Token));
        await second.DisposeAsync();
        await Throws<IOException>(() => first.SendAsync([1], timeout.Token));
    }

    private static async Task TestSession()
    {
        using var folder = new TempFolder();
        var preferences = new Preferences(Path.Combine(folder.Path, "settings.json"));
        var channel = new FakeChannel();
        await using var session = new LinuxSession(Device, channel, preferences);
        await session.StartAsync(CancellationToken.None);
        Equal(Convert.ToHexString(Aap.Handshake), Convert.ToHexString(channel.Sent[0]));
        Equal(Convert.ToHexString(Aap.FeatureFlags), Convert.ToHexString(channel.Sent[1]));
        JsonElement state = Json(session.Snapshot());
        Equal(73, state.GetProperty("batteries").GetProperty("left").GetProperty("Percent").GetInt32());
        Equal<int?>(2, session.Ears.Count);
        await session.SetAsync("listeningMode", Json(4), CancellationToken.None);
        Equal("0400040009000D04000000", Convert.ToHexString(channel.Sent[^1]));
        await session.SetAsync("toneVolume", Json(100), CancellationToken.None);
        Equal("0400040009001F64500000", Convert.ToHexString(channel.Sent[^1]));
        int sent = channel.Sent.Count;
        await Throws<ArgumentException>(() => session.SetAsync("toneVolume", Json(101), CancellationToken.None));
        await Throws<ArgumentException>(() => session.SetAsync("stemModes", Json(2), CancellationToken.None));
        await Throws<ArgumentException>(() => session.SetAsync("unknown", Json(true), CancellationToken.None));
        Equal(sent, channel.Sent.Count);
        await session.SetAsync("earDetection", Json(false), CancellationToken.None);
        var reloaded = new Preferences(Path.Combine(folder.Path, "settings.json"));
        Equal(false, reloaded.Get(Device.Address).EarDetection);
        await session.SetAsync("allowOff", Json(true), CancellationToken.None);
        await session.SetAsync("stemModes", Json(3), CancellationToken.None);
        await session.SetAsync("allowOff", Json(false), CancellationToken.None);
        Equal((byte)6, preferences.Get(Device.Address).StemModes);
    }

    private static async Task TestClosedHandshake()
    {
        using var folder = new TempFolder();
        var channel = new FakeChannel { CloseOnHandshake = true };
        await using var session = new LinuxSession(Device, channel, new Preferences(Path.Combine(folder.Path, "settings.json")));
        await Throws<OperationCanceledException>(() => session.StartAsync(CancellationToken.None));
        Equal(true, session.Ended);
        Equal("Disconnected", session.Error);
    }

    private static async Task TestController()
    {
        using var folder = new TempFolder();
        var bluez = new FakeBluez();
        var channels = new List<FakeChannel>();
        using var controller = new LinuxController(bluez, new Preferences(Path.Combine(folder.Path, "settings.json")), new FakeRunner(),
            (_, _) => { var channel = new FakeChannel(); channels.Add(channel); return Task.FromResult<IPacketChannel>(channel); });
        await controller.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => Json(controller.Snapshot()).GetProperty("state") is var state
                && state.ValueKind != JsonValueKind.Null && state.GetProperty("ready").GetBoolean());
            Equal(1, channels.Count);
            channels[0].Drop();
            await Until(() => channels.Count == 2 && Json(controller.Snapshot()).GetProperty("state") is var state
                && state.ValueKind != JsonValueKind.Null && state.GetProperty("ready").GetBoolean());
            Equal(true, channels[0].Disposed);
            await controller.CommandAsync("disconnect", Device.Path, null, default, CancellationToken.None);
            Equal(false, bluez.Connected);
            Equal(true, channels[1].Disposed);
            await controller.CommandAsync("connect", Device.Path, null, default, CancellationToken.None);
            Equal(true, bluez.Connected);
            Equal(3, channels.Count);
            await controller.CommandAsync("connect", bluez.Second.Path, null, default, CancellationToken.None);
            Equal(bluez.Second.Path, Json(controller.Snapshot()).GetProperty("attached").GetString());
            Equal(true, channels[2].Disposed);
            await Throws<ArgumentException>(() => controller.CommandAsync("connect", "/arbitrary/path", null, default, CancellationToken.None));
        }
        finally { await controller.StopAsync(CancellationToken.None); }
        Equal(true, channels.All(c => c.Disposed));
    }

    private static async Task TestCancel()
    {
        using var folder = new TempFolder();
        var bluez = new FakeBluez(connected: false, blockConnect: true);
        using var controller = new LinuxController(bluez, new Preferences(Path.Combine(folder.Path, "settings.json")), new FakeRunner());
        Task connecting = controller.CommandAsync("connect", Device.Path, null, default, CancellationToken.None);
        await Until(() => Json(controller.Snapshot()).GetProperty("connecting").ValueKind != JsonValueKind.Null);
        await controller.CommandAsync("cancel", Device.Path, null, default, CancellationToken.None);
        await Throws<OperationCanceledException>(() => connecting);
        Equal(JsonValueKind.Null, Json(controller.Snapshot()).GetProperty("connecting").ValueKind);
    }

    private static async Task TestEarPause()
    {
        using var folder = new TempFolder();
        var channel = new FakeChannel();
        var runner = new FakeRunner();
        await using var session = new LinuxSession(Device, channel, new Preferences(Path.Combine(folder.Path, "settings.json")));
        await session.StartAsync(CancellationToken.None);
        var pause = new EarPause(runner);
        await pause.UpdateAsync(session, true, CancellationToken.None); // first report must never play/pause
        Equal(0, runner.Calls.Count);
        channel.Push([4, 0, 4, 0, 6, 0, 1, 0]);
        await Until(() => session.Ears.Count == 1);
        await pause.UpdateAsync(session, true, CancellationToken.None);
        Equal(true, runner.Calls.Any(c => c == "playerctl --player test pause"));
        channel.Push([4, 0, 4, 0, 6, 0, 0, 0]);
        await Until(() => session.Ears.Count == 2);
        await pause.UpdateAsync(session, true, CancellationToken.None);
        Equal(true, runner.Calls.Any(c => c == "playerctl --player test play"));
        runner.Calls.Clear(); runner.Sink = "alsa_output.internal";
        channel.Push([4, 0, 4, 0, 6, 0, 1, 0]);
        await Until(() => session.Ears.Count == 1);
        await pause.UpdateAsync(session, true, CancellationToken.None);
        Equal(false, runner.Calls.Any(c => c.EndsWith(" pause", StringComparison.Ordinal)));
    }

    private static async Task TestDashboard(string appDll)
    {
        using var folder = new TempFolder();
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../../dotnet"));
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(Path.GetFullPath(appDll)); info.ArgumentList.Add("--no-browser");
        info.Environment["XDG_CONFIG_HOME"] = folder.Path;
        info.Environment["ASPNETCORE_URLS"] = "http://0.0.0.0:56999";
        info.Environment["Kestrel__Endpoints__External__Url"] = "http://0.0.0.0:56998";
        using Process process = Process.Start(info)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        try
        {
            string instance = Path.Combine(folder.Path, "wpods", "instance.json");
            await Until(() => File.Exists(instance) || process.HasExited);
            if (process.HasExited) throw new Exception("Dashboard startup failed: " + await error);
            using JsonDocument saved = JsonDocument.Parse(await File.ReadAllTextAsync(instance));
            var url = new Uri(saved.RootElement.GetProperty("url").GetString()!);
            Equal("127.0.0.1", url.Host);
            Equal(false, url.Port is 56998 or 56999);
            Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(instance));
            using (Process second = Process.Start(info)!)
            {
                Task<string> secondOutput = second.StandardOutput.ReadToEndAsync();
                Task<string> secondError = second.StandardError.ReadToEndAsync();
                await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Equal(0, second.ExitCode);
                Equal(true, (await secondOutput).Contains("already running", StringComparison.Ordinal));
                await secondError;
            }
            using var client = new HttpClient { BaseAddress = new Uri(url.GetLeftPart(UriPartial.Authority)) };
            HttpResponseMessage html = await client.GetAsync("/");
            Equal(HttpStatusCode.OK, html.StatusCode);
            Equal(true, (await html.Content.ReadAsStringAsync()).Contains("Your AirPods", StringComparison.Ordinal));
            Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/state")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", url.Fragment[1..]);
            Equal(HttpStatusCode.OK, (await client.GetAsync("/api/state")).StatusCode);
            client.DefaultRequestHeaders.Add("Origin", "https://example.invalid");
            Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/state")).StatusCode);
            client.DefaultRequestHeaders.Remove("Origin");
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/state");
            request.Headers.Host = "example.invalid";
            Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
            using var invalid = new StringContent("{\"action\":\"bad\"}", Encoding.UTF8, "application/json");
            Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/command", invalid)).StatusCode);
            using var quit = new StringContent("{\"action\":\"quit\"}", Encoding.UTF8, "application/json");
            Equal(HttpStatusCode.OK, (await client.PostAsync("/api/command", quit)).StatusCode);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Equal(0, process.ExitCode);
            Equal(false, File.Exists(instance));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
        }
    }

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
    private static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}"); }
    private static async Task Throws<T>(Func<Task> run) where T : Exception
    { try { await run(); } catch (T) { return; } throw new Exception($"Expected {typeof(T).Name}"); }
    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!predicate()) await Task.Delay(25, timeout.Token);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wpods-tests-" + Guid.NewGuid().ToString("N"));
        public TempFolder() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class FakeChannel : IPacketChannel
    {
        private readonly Channel<byte[]> _packets = Channel.CreateUnbounded<byte[]>();
        public List<byte[]> Sent { get; } = [];
        public bool CloseOnHandshake { get; init; }
        public bool Disposed { get; private set; }
        public void Drop() => _packets.Writer.TryComplete(new IOException("Disconnected"));
        public void Push(byte[] packet) => _packets.Writer.TryWrite(packet);
        public Task SendAsync(byte[] packet, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Sent.Add(packet.ToArray());
            if (packet.SequenceEqual(Aap.Handshake))
            {
                if (CloseOnHandshake) _packets.Writer.TryComplete(new IOException("Disconnected"));
                else Push([0, 0, 4, 0, 1, 0, 2, 0]);
            }
            if (packet.Length > 5 && packet[4] == 0x0F)
            {
                Push(Aap.Setting(Aap.ListeningModeId, 2));
                Push([4, 0, 4, 0, 4, 0, 2, 4, 0, 73, 2, 0, 2, 0, 80, 1, 0]);
                Push([4, 0, 4, 0, 6, 0, 0, 0]);
            }
            return Task.CompletedTask;
        }
        public async Task<byte[]> ReceiveAsync(CancellationToken ct)
        {
            try { return await _packets.Reader.ReadAsync(ct); }
            catch (ChannelClosedException e) { throw e.InnerException ?? new IOException("Disconnected"); }
        }
        public ValueTask DisposeAsync() { Disposed = true; _packets.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeBluez(bool connected = true, bool blockConnect = false) : IBluez
    {
        public bool Connected { get; private set; } = connected;
        public BluezDevice Second { get; } = Device with { Path = "/org/bluez/hci1/dev_11_22_33_44_55_77", Address = "11:22:33:44:55:77" };
        public Task<BluezSnapshot> SnapshotAsync(CancellationToken ct) => Task.FromResult(new BluezSnapshot([Device with { Connected = Connected }, Second], true, true));
        public async Task SetConnectedAsync(BluezDevice device, bool connected, CancellationToken ct)
        {
            if (connected && blockConnect) await Task.Delay(Timeout.Infinite, ct);
            Connected = connected;
        }
    }

    private sealed class FakeRunner : ICommandRunner
    {
        public List<string> Calls { get; } = [];
        public string Sink { get; set; } = "bluez_output.11_22_33_44_55_66.1";
        private bool _playing = true;
        public Task<string> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls.Add(command + " " + string.Join(' ', arguments));
            string last = arguments[^1];
            if (last == "pause") _playing = false;
            if (last == "play") _playing = true;
            return Task.FromResult(command == "pactl" ? Sink : last switch {
                "--list-all" => "test\n", "status" => _playing ? "Playing" : "Paused", _ => "" });
        }
    }

    [LibraryImport("libc", SetLastError = true)] private static partial int socketpair(int domain, int type, int protocol, [Out] int[] pair);
}
