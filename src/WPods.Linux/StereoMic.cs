using System.Diagnostics;
using WPods.Core;

namespace WPods.Linux;

/// <summary>
/// AirPods studio-quality mic (AAP 0x58 AAC-ELD stream, H2 models) as a PulseAudio/PipeWire source "wpods_mic", so
/// audio stays in A2DP stereo. The stream runs only while an app records from the source. Audio units are wrapped in
/// a minimal Matroska stream and decoded by the ffmpeg CLI into a module-pipe-source FIFO.
/// </summary>
// ponytail: pipe-source runs on its own clock, so a long session may drop/insert a few samples; resample if it matters.
internal sealed class StereoMic : IAsyncDisposable
{
    public const string SourceName = "wpods_mic";
    private const int HeaderLength = 22;
    private const int RecordHeaderLength = 5; // u32 LE timestamp + u8 AU length
    // ER AAC-ELD (AOT 39), 48 kHz index, mono, 480-sample frames (as in the Windows decoder).
    private static readonly byte[] Config = [0xF8, 0xE6, 0x30, 0x00];
    public static readonly byte[] Start = [0x04, 0x00, 0x04, 0x00, 0x58, 0x00, 0x00, 0x00, 0x09, 0x00, 0x00, 0x01, 0x82, 0x00, 0x00, 0x00, 0x04, 0x96, 0x00];
    public static readonly byte[] Stop = [0x04, 0x00, 0x04, 0x00, 0x58, 0x00, 0x00, 0x00, 0x02, 0x00, 0x03, 0x01];

    private readonly ICommandRunner _runner;
    private readonly Func<byte[], CancellationToken, Task> _send;
    private readonly CancellationTokenSource _life = new();
    private readonly Lock _lock = new();
    private string? _module;
    private Process? _ffmpeg;
    private Stream? _input;
    private Task _loop = Task.CompletedTask;
    private bool _streaming;
    private long _blocks;

    private StereoMic(ICommandRunner runner, Func<byte[], CancellationToken, Task> send) { _runner = runner; _send = send; }

    public static async Task<StereoMic?> TryStartAsync(string name, ICommandRunner runner, Func<byte[], CancellationToken, Task> send, CancellationToken ct)
    {
        var mic = new StereoMic(runner, send);
        try
        {
            string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
            string fifo = Path.Combine(runtime, "wpods-mic");
            await mic.UnloadStaleAsync(ct);
            mic._module = (await runner.RunAsync("pactl", ["load-module", "module-pipe-source", $"source_name={SourceName}",
                $"file={fifo}", "format=s16le", "rate=48000", "channels=1",
                $"source_properties='device.description=\"{name.Replace("\"", "").Replace("'", "")} HQ Mic\"'"], ct)).Trim();
            var info = new ProcessStartInfo("ffmpeg") { RedirectStandardInput = true, UseShellExecute = false };
            // The ASC declares 48 kHz, but 480-sample frames come at 64 kHz; +12 dB make-up gain as on Windows.
            foreach (string a in (string[])["-hide_banner", "-loglevel", "error", "-fflags", "nobuffer", "-probesize", "4096",
                "-analyzeduration", "0", "-f", "matroska", "-i", "pipe:0", "-af", "asetrate=64000,aresample=48000,volume=4,alimiter=limit=0.98",
                "-ac", "1", "-ar", "48000", "-f", "s16le", "-flush_packets", "1", "-y", fifo])
                info.ArgumentList.Add(a);
            mic._ffmpeg = Process.Start(info) ?? throw new IOException("Cannot start ffmpeg.");
            mic._input = mic._ffmpeg.StandardInput.BaseStream;
            mic._input.Write(Header());
            mic._loop = mic.WatchAsync();
            Log.Info("mic", $"stereo mic source {SourceName} ready");
            return mic;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            Log.Error("mic", "stereo mic unavailable (needs pactl and ffmpeg)", e);
            await mic.DisposeAsync();
            return null;
        }
    }

    /// <summary>Read loop: one inbound AAP packet; 0x58 audio goes to the decoder.</summary>
    public void OnPacket(byte[] packet)
    {
        if (packet.Length < HeaderLength || packet[0] != 0x04 || packet[2] != 0x04 || packet[4] != 0x58
            || packet[6] != 0x01 || packet[7] != 0x00) return;
        Stream? input;
        lock (_lock) input = _streaming ? _input : null;
        if (input is null) return;
        int offset = HeaderLength;
        try
        {
            while (packet.Length - offset >= RecordHeaderLength)
            {
                int length = packet[offset + 4];
                int start = offset + RecordHeaderLength;
                if (length == 0 || start + length > packet.Length) break;
                input.Write(Block(packet.AsSpan(start, length), _blocks++));
                offset = start + length;
            }
            input.Flush();
        }
        catch (IOException e) { Log.Error("mic", "ffmpeg input closed", e); lock (_lock) _input = null; }
    }

    // Matroska (EBML) element: id bytes, 8-byte size (or unknown), payload.
    private static byte[] Element(uint id, ReadOnlySpan<byte> payload, bool unknownSize = false)
    {
        var bytes = new List<byte>();
        for (int shift = 24; shift >= 0; shift -= 8) if (id >> shift != 0) bytes.Add((byte)(id >> shift));
        bytes.Add(0x01);
        for (int shift = 48; shift >= 0; shift -= 8) bytes.Add(unknownSize ? (byte)0xFF : (byte)((ulong)payload.Length >> shift));
        bytes.AddRange(payload);
        return [.. bytes];
    }

    private static byte[] Uint(uint id, ulong value) => Element(id, [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);

    /// <summary>Matroska header with one A_AAC track whose CodecPrivate is the AAC-ELD AudioSpecificConfig.</summary>
    internal static byte[] Header()
    {
        byte[] ebml = Element(0x1A45DFA3, [.. Element(0x4282, "matroska"u8), .. Uint(0x4287, 4), .. Uint(0x4285, 2)]);
        byte[] info = Element(0x1549A966, Uint(0x2AD7B1, 1_000_000));
        byte[] audio = Element(0xE1, [.. Element(0xB5, [0x47, 0x3B, 0x80, 0x00]), .. Uint(0x9F, 1)]); // 48000.0f, mono
        byte[] track = Element(0xAE, [.. Uint(0xD7, 1), .. Uint(0x73C5, 1), .. Uint(0x83, 2), .. Element(0x86, "A_AAC"u8),
            .. Element(0x63A2, Config), .. audio]);
        byte[] tracks = Element(0x1654AE6B, track);
        return [.. ebml, .. Element(0x18538067, [], unknownSize: true), .. info, .. tracks];
    }

    /// <summary>One AU as a SimpleBlock; a new Cluster starts every 1000 blocks (10 s) to keep relative times in range.</summary>
    internal static byte[] Block(ReadOnlySpan<byte> au, long index)
    {
        // Timestamps follow the declared 48 kHz (480 samples = 10 ms); asetrate fixes the real rate afterwards.
        long ms = index * 10;
        short relative = (short)(ms % 10_000);
        byte[] block = Element(0xA3, [0x81, (byte)(relative >> 8), (byte)relative, 0x80, .. au]);
        return relative == 0 ? [.. Element(0x1F43B675, [], unknownSize: true), .. Uint(0xE7, (ulong)ms), .. block] : block;
    }

    // Starts the 0x58 stream while some app records from the source, stops it when none does.
    private async Task WatchAsync()
    {
        CancellationToken ct = _life.Token;
        try
        {
            while (true)
            {
                bool wanted = await RecordingAsync(ct);
                bool streaming;
                lock (_lock) streaming = _streaming;
                if (wanted != streaming)
                {
                    await _send(wanted ? Start : Stop, ct);
                    lock (_lock) _streaming = wanted;
                    Log.Info("mic", wanted ? "stereo mic started" : "stereo mic stopped");
                }
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException e) { Log.Error("mic", "stereo mic watch ended", e); }
    }

    private async Task<bool> RecordingAsync(CancellationToken ct)
    {
        string? index = (await _runner.RunAsync("pactl", ["list", "short", "sources"], ct)).Split('\n')
            .Select(l => l.Split('\t')).FirstOrDefault(c => c.Length > 1 && c[1] == SourceName)?[0];
        if (index is null) return false;
        return (await _runner.RunAsync("pactl", ["list", "short", "source-outputs"], ct)).Split('\n')
            .Any(l => l.Split('\t') is { Length: > 1 } c && c[1] == index);
    }

    private async Task UnloadStaleAsync(CancellationToken ct)
    {
        foreach (string line in (await _runner.RunAsync("pactl", ["list", "short", "modules"], ct)).Split('\n'))
            if (line.Contains("module-pipe-source") && line.Contains($"source_name={SourceName}"))
                try { await _runner.RunAsync("pactl", ["unload-module", line.Split('\t')[0]], ct); } catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _life.CancelAsync();
        await _loop;
        bool streaming;
        lock (_lock) { streaming = _streaming; _streaming = false; }
        if (streaming) try { await _send(Stop, CancellationToken.None); } catch (Exception e) when (e is IOException or OperationCanceledException) { }
        try { _input?.Dispose(); } catch (IOException) { }
        if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill();
        _ffmpeg?.Dispose();
        if (_module is not null)
            try { await _runner.RunAsync("pactl", ["unload-module", _module], CancellationToken.None); } catch (IOException) { }
        _life.Dispose();
    }
}
