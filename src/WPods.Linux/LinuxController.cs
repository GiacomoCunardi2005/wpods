using System.Text.Json;
using WPods.Core;

namespace WPods.Linux;

internal sealed class LinuxController : BackgroundService
{
    private readonly IBluez _bluez;
    private readonly Preferences _preferences;
    private readonly EarPause _earPause;
    private readonly ICommandRunner _runner;
    private readonly Func<BluezDevice, CancellationToken, Task<IPacketChannel>> _open;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _viewLock = new();
    private readonly HashSet<string> _suppressed = [];
    private BluezSnapshot _snapshot = new([], false, false);
    private LinuxSession? _session;
    private CancellationTokenSource? _opening;
    private string? _error;
    private string? _connecting;
    private long _retryAt;

    public LinuxController(IBluez bluez, Preferences preferences, ICommandRunner runner,
        Func<BluezDevice, CancellationToken, Task<IPacketChannel>>? open = null)
    {
        _bluez = bluez;
        _preferences = preferences;
        _earPause = new EarPause(runner);
        _runner = runner;
        _open = open ?? L2cap.OpenAsync;
    }

    public object Snapshot()
    {
        lock (_viewLock)
            return new
            {
                devices = _snapshot.Devices.Select(d => new { id = d.Path, d.Name, d.Connected }),
                hasAdapter = _snapshot.HasAdapter, powered = _snapshot.Powered,
                attached = _session?.Device.Path, connecting = _connecting,
                error = _error, autoPause = _preferences.AutoPause, state = _session?.Snapshot(),
            };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _gate.WaitAsync(stoppingToken);
                try
                {
                    BluezSnapshot snapshot = await _bluez.SnapshotAsync(stoppingToken);
                    lock (_viewLock) _snapshot = snapshot;
                    _suppressed.RemoveWhere(path => !snapshot.Devices.Any(d => d.Path == path && d.Connected));
                    if (_session is not null && (_session.Ended || !snapshot.Devices.Any(d => d.Path == _session.Device.Path && d.Connected)))
                    {
                        lock (_viewLock) _error = _session.Error;
                        await DetachAsync();
                        _retryAt = Environment.TickCount64 + 5000;
                    }
                    if (_session is null && Environment.TickCount64 >= _retryAt)
                    {
                        BluezDevice? device = snapshot.Devices.Where(d => d.Connected && !_suppressed.Contains(d.Path))
                            .OrderByDescending(d => d.Address == _preferences.LastDevice).FirstOrDefault();
                        if (device is not null) await AttachAsync(device, stoppingToken);
                    }
                    if (_session is not null) await _earPause.UpdateAsync(_session, _preferences.AutoPause, stoppingToken);
                }
                catch (Exception e) when (e is IOException or TimeoutException or JsonException or OperationCanceledException)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    lock (_viewLock) _error = e is OperationCanceledException ? "Connection cancelled or timed out. Retry Connect." : e.Message;
                    _retryAt = Environment.TickCount64 + 15_000;
                }
                finally { _gate.Release(); }
                await Task.Delay(2000, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None);
            try { await DetachAsync(); }
            finally { _gate.Release(); }
        }
    }

    public void CancelConnection()
    {
        lock (_viewLock) _opening?.Cancel();
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        CancelConnection();
        return base.StopAsync(cancellationToken);
    }

    public async Task CommandAsync(string action, string? devicePath, string? control, JsonElement value, CancellationToken ct)
    {
        if (action is "connect" or "disconnect" or "cancel") CancelConnection();
        await _gate.WaitAsync(ct);
        try
        {
            if (action == "cancel")
            {
                foreach (BluezDevice device in _snapshot.Devices.Where(d => d.Connected)) _suppressed.Add(device.Path);
                return;
            }
            if (action == "autoPause")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Expected on or off.");
                lock (_viewLock) _preferences.AutoPause = value.GetBoolean();
                _preferences.Save();
                _earPause.Reset();
                return;
            }
            if (action == "set")
            {
                if (_session is null || _session.Device.Path != devicePath) throw new InvalidOperationException("Connect these AirPods first.");
                await _session.SetAsync(control ?? "", value, ct);
                return;
            }
            if (action is not ("connect" or "disconnect")) throw new ArgumentException("Unknown action.");
            BluezSnapshot snapshot = await _bluez.SnapshotAsync(ct);
            lock (_viewLock) _snapshot = snapshot;
            BluezDevice selected = snapshot.Devices.FirstOrDefault(d => d.Path == devicePath)
                ?? throw new ArgumentException("These AirPods are no longer paired. Refresh Bluetooth settings.");
            if (action == "disconnect")
            {
                _suppressed.Add(selected.Path);
                if (_session?.Device.Path == selected.Path) await DetachAsync();
                await _bluez.SetConnectedAsync(selected, false, ct);
                return;
            }
            _suppressed.Remove(selected.Path);
            await DetachAsync();
            await AttachAsync(selected, ct, connect: true);
        }
        finally { _gate.Release(); }
    }

    private async Task AttachAsync(BluezDevice device, CancellationToken ct, bool connect = false)
    {
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        opening.CancelAfter(TimeSpan.FromSeconds(80));
        lock (_viewLock) { _opening = opening; _connecting = device.Path; _error = null; }
        LinuxSession? session = null;
        try
        {
            if (connect && !device.Connected) await _bluez.SetConnectedAsync(device, true, opening.Token);
            IPacketChannel channel = await _open(device, opening.Token);
            session = new LinuxSession(device, channel, _preferences);
            lock (_viewLock) _session = session;
            await session.StartAsync(opening.Token);
            if (session.HasStereoMic) session.Mic = await StereoMic.TryStartAsync(device.Name, _runner, session.SendRawAsync, opening.Token);
            _preferences.LastDevice = device.Address;
            _preferences.Save();
            _earPause.Reset();
        }
        catch
        {
            if (session is not null) await DetachAsync();
            throw;
        }
        finally { lock (_viewLock) { _opening = null; _connecting = null; } }
    }

    private async Task DetachAsync()
    {
        LinuxSession? session;
        lock (_viewLock) { session = _session; _session = null; }
        if (session is not null) await session.DisposeAsync();
        _earPause.Reset();
    }
}
