using System.ComponentModel;
using System.Diagnostics;

namespace WPods.Linux;

internal interface ICommandRunner
{
    Task<string> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken ct);
}

internal sealed class ProcessRunner : ICommandRunner
{
    public async Task<string> RunAsync(string command, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            throw new IOException($"Cannot start {command}. Install it and restart WPods.", e);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            string result = await output;
            string details = await error;
            if (process.ExitCode != 0)
            {
                throw new IOException($"{command}: {details.Trim()}");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync(CancellationToken.None);
            // Observe both readers even when the process timed out.
            try { await Task.WhenAll(output, error); } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            throw new IOException($"{command} did not answer within 35 seconds.");
        }
    }
}
