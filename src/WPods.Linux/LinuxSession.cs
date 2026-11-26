using System.Text.Json;
using WPods.Core;

namespace WPods.Linux;

internal sealed record Choice(int Value, string Label);
internal sealed record Control(string Id, string Label, string Kind, object? Value, Choice[]? Choices = null);

/// <summary>Owns one native packet channel. All commands and state changes are serialized.</summary>
internal sealed class LinuxSession : IAsyncDisposable
{
    private readonly IPacketChannel _channel;
    private readonly Preferences _preferences;
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstSetting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DeviceState _state;
    private Task _reader = Task.CompletedTask;
    private Task _heart = Task.CompletedTask;
    private CancellationTokenSource? _heartLife;
    private byte _sequence;
    private string? _error;

    public BluezDevice Device { get; }
    public StereoMic? Mic { get; set; }
    public bool HasStereoMic { get { lock (_stateLock) return Models.HasStereoMic(_state.ModelNumber); } }
    public Task SendRawAsync(byte[] packet, CancellationToken ct) => SendAsync(packet, ct);
    public bool Ended => _reader.IsCompleted;
    public string? Error { get { lock (_stateLock) return _error; } }
    public (int? Count, bool Enabled) Ears
    {
        get
        {
            lock (_stateLock)
                return (_state.PrimaryEar is null && _state.SecondaryEar is null ? null
                    : (_state.PrimaryEar == EarStatus.InEar ? 1 : 0) + (_state.SecondaryEar == EarStatus.InEar ? 1 : 0),
                    _state.EarDetection == true);
        }
    }

    public LinuxSession(BluezDevice device, IPacketChannel channel, Preferences preferences)
    {
        Device = device;
        _channel = channel;
        _preferences = preferences;
        string? model = Models.ModelNumberOf(device.ProductId);
        _state = new DeviceState(DeviceCapabilities.None, Models.FromModelNumber(model)?.Capabilities ?? DeviceCapabilities.None,
            PodSettings.None) { ModelNumber = model };
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _reader = ReadAsync();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(65));
        CancellationToken token = linked.Token;
        await SendAsync(Aap.Handshake, token);
        await _first.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        await Task.Delay(100, token);
        await SendAsync(Aap.FeatureFlags, token);
        DevicePreferences prefs = _preferences.Get(Device.Address);
        await SendAsync(Aap.RequestNotifications(prefs.EarDetection), token);
        await _firstSetting.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
        await Task.Delay(1000, token);
        lock (_stateLock) { _state.Status = SessionStatus.Ready; _state.FinishInitialReport(); }
        if (Supports(DeviceCapabilities.AllowOff)) await SendSettingAsync(Aap.Setting(Aap.AllowOffId, Aap.Bool(prefs.AllowOff)), token);
        if (Supports(DeviceCapabilities.ListeningMode))
        {
            StemModes modes = (StemModes)prefs.StemModes;
            if (!Supports(DeviceCapabilities.Adaptive)) modes &= ~StemModes.Adaptive;
            if (Supports(DeviceCapabilities.AllowOff) && !prefs.AllowOff) modes &= ~StemModes.Off;
            if (!Aap.IsValidStemModes(modes)) modes = StemModes.NoiseCancellation | StemModes.Transparency;
            await SendSettingAsync(Aap.Setting(Aap.StemModesId, (byte)modes), token);
        }
        if (Supports(DeviceCapabilities.EarDetection)) await SendSettingAsync(Aap.Setting(Aap.EarDetectionId, Aap.Bool(prefs.EarDetection)), token);
        if (Supports(DeviceCapabilities.MicSide)) await SendSettingAsync(Aap.Setting(Aap.MicSideId, Math.Min(prefs.MicSide, (byte)2)), token);
    }

    public object Snapshot()
    {
        lock (_stateLock)
        {
            return new
            {
                name = _state.Name ?? Device.Name,
                model = _state.ModelName ?? Models.FromModelNumber(_state.ModelNumber)?.Name ?? "AirPods",
                ready = _state.Status == SessionStatus.Ready && !Ended,
                batteries = new { left = _state.LeftBattery, right = _state.RightBattery, @case = _state.CaseBattery, headphones = _state.HeadphoneBattery },
                ears = new { left = _state.LeftEar, right = _state.RightEar, primary = _state.PrimaryEar },
                heartRate = _state.HeartRate,
                bpm = _state.HeartRateBpm,
                controls = Controls(),
            };
        }
    }

    private List<Control> Controls()
    {
        var list = new List<Control>();
        void Add(DeviceCapabilities cap, string id, string label, string kind, object? value, Choice[]? choices = null)
        { if ((_state.Capabilities & cap) != 0) list.Add(new(id, label, kind, value, choices)); }
        Choice[] modes = [new(1, "Off"), new(2, "Noise Cancellation"), new(3, "Transparency")];
        if (Supports(DeviceCapabilities.Adaptive)) modes = [.. modes, new(4, "Adaptive")];
        Add(DeviceCapabilities.ListeningMode, "listeningMode", "Noise control", "select", (int?)_state.ListeningMode, modes);
        Add(DeviceCapabilities.EarDetection, "earDetection", "Ear detection", "toggle", _state.EarDetection);
        Add(DeviceCapabilities.ConversationAwareness, "conversationAwareness", "Conversation awareness", "toggle", _state.ConversationAwareness);
        Add(DeviceCapabilities.PersonalizedVolume, "personalizedVolume", "Personalized Volume", "toggle", _state.PersonalizedVolume);
        Add(DeviceCapabilities.OneBudAnc, "oneBudAnc", "Noise cancellation with one AirPod", "toggle", _state.OneBudAnc);
        Add(DeviceCapabilities.AllowOff, "allowOff", "Allow Off in listening modes", "toggle", _state.AllowOff);
        Add(DeviceCapabilities.MicSide, "micSide", "Microphone side", "select", (int?)_state.MicSide,
            [new(0, "Automatic"), new(1, "Right"), new(2, "Left")]);
        Add(DeviceCapabilities.PressSpeed, "pressSpeed", "Double-press speed", "select", (int?)_state.PressSpeed,
            [new(0, "Default"), new(1, "Slower"), new(2, "Slowest")]);
        Add(DeviceCapabilities.HoldDuration, "holdDuration", "Press-and-hold duration", "select", (int?)_state.HoldDuration,
            [new(0, "Default"), new(1, "Shorter"), new(2, "Shortest")]);
        Add(DeviceCapabilities.ListeningMode, "stemModes", "Press and hold cycles through (choose at least two)", "flags", (int?)_state.StemModes,
            modes.Where(m => m.Value != 1 || !Supports(DeviceCapabilities.AllowOff) || _state.AllowOff == true)
                .Select(m => new Choice(1 << (m.Value - 1), m.Label)).ToArray());
        Add(DeviceCapabilities.ToneVolume, "toneVolume", "Tone volume", "range", _state.ToneVolume);
        if (_state.HearingAidEnrolled == true)
            Add(DeviceCapabilities.HearingAid, "hearingAid", "Hearing Aid (configured on your iPhone)", "toggle", _state.HearingAidEnabled);
        if (_state.MediaAssistRecord is not null)
        {
            Add(DeviceCapabilities.MediaAssist, "mediaAssistMedia", "Media Assist for music and video", "toggle", _state.MediaAssistMedia);
            Add(DeviceCapabilities.MediaAssist, "mediaAssistCalls", "Media Assist for calls", "toggle", _state.MediaAssistCalls);
        }
        Add(DeviceCapabilities.HeartRate, "heartRate", "Heart rate", "toggle", _state.HeartRate != HeartRateStatus.Off);
        return list;
    }

    public async Task SetAsync(string id, JsonElement value, CancellationToken ct)
    {
        await _commands.WaitAsync(ct);
        try
        {
            Control control;
            lock (_stateLock)
            {
                if (_state.Status != SessionStatus.Ready || Ended) throw new InvalidOperationException("AirPods are not ready. Reconnect and retry.");
                control = Controls().SingleOrDefault(c => c.Id == id) ?? throw new ArgumentException("This feature is not supported by these AirPods.");
            }
            int number;
            if (control.Kind == "toggle")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Expected on or off.");
                number = value.GetBoolean() ? 1 : 2;
            }
            else
            {
                if (!value.TryGetInt32(out number)) throw new ArgumentException("Expected a whole number.");
                if (control.Kind == "select" && !control.Choices!.Any(c => c.Value == number)
                    || control.Kind == "range" && number is < 0 or > 100
                    || control.Kind == "flags" && (!Aap.IsValidStemModes((StemModes)number)
                        || (number & ~control.Choices!.Aggregate(0, (mask, c) => mask | c.Value)) != 0))
                    throw new ArgumentException("Invalid setting value. Stem controls need at least two supported modes.");
            }
            byte v = checked((byte)number);
            if (id == "heartRate") { await SetHeartAsync(number == 1, ct); return; }
            if (id is "hearingAid" or "mediaAssistMedia" or "mediaAssistCalls")
            {
                await SetHearingAsync(id, number == 1, ct);
                return;
            }
            byte setting = id switch
            {
                "listeningMode" => Aap.ListeningModeId, "earDetection" => Aap.EarDetectionId,
                "conversationAwareness" => Aap.ConversationAwarenessId, "personalizedVolume" => Aap.PersonalizedVolumeId,
                "oneBudAnc" => Aap.OneBudAncId, "allowOff" => Aap.AllowOffId, "micSide" => Aap.MicSideId,
                "pressSpeed" => Aap.PressSpeedId, "holdDuration" => Aap.HoldDurationId,
                "toneVolume" => Aap.ToneVolumeId, "stemModes" => Aap.StemModesId,
                _ => throw new ArgumentException("Unknown control."),
            };
            await SendSettingAsync(id == "toneVolume" ? Aap.ToneVolume(v) : Aap.Setting(setting, v), ct);
            DevicePreferences prefs = _preferences.Get(Device.Address);
            prefs = id switch
            {
                "earDetection" => prefs with { EarDetection = number == 1 }, "micSide" => prefs with { MicSide = v },
                "allowOff" => prefs with { AllowOff = number == 1 }, "stemModes" => prefs with { StemModes = v }, _ => prefs,
            };
            _preferences.Set(Device.Address, prefs);
            if (id == "earDetection") await SendAsync(Aap.RequestNotifications(prefs.EarDetection), ct);
            if (id == "allowOff" && number == 2 && Supports(DeviceCapabilities.ListeningMode))
            {
                StemModes modes = (StemModes)prefs.StemModes & ~StemModes.Off;
                if (!Aap.IsValidStemModes(modes)) modes = StemModes.NoiseCancellation | StemModes.Transparency;
                await SendSettingAsync(Aap.Setting(Aap.StemModesId, (byte)modes), ct);
                _preferences.Set(Device.Address, prefs with { StemModes = (byte)modes });
            }
        }
        finally { _commands.Release(); }
    }

    private async Task SetHearingAsync(string id, bool on, CancellationToken ct)
    {
        bool aid, calls, media;
        byte[]? record;
        lock (_stateLock)
        {
            aid = id == "hearingAid" ? on : _state.HearingAidEnabled;
            calls = id == "mediaAssistCalls" ? on : _state.MediaAssistCalls == true;
            media = id == "mediaAssistMedia" ? on : _state.MediaAssistMedia == true;
            record = _state.MediaAssistRecord;
        }
        if (id == "hearingAid") await SendSettingAsync(Aap.HearingAid(on), ct);
        else if (record is not null)
        {
            byte[] packet = Aap.MediaAssist(record, calls, media);
            await SendAsync(packet, ct);
            lock (_stateLock) Aap.Apply(packet, _state);
        }
        await SendSettingAsync(Aap.Setting(Aap.HearingAssistId, Aap.Bool(aid || calls || media)), ct);
    }

    private async Task SetHeartAsync(bool on, CancellationToken ct)
    {
        if (_heartLife is not null) { await _heartLife.CancelAsync(); await _heart; _heartLife.Dispose(); }
        lock (_stateLock) { _state.HeartRate = on ? HeartRateStatus.Starting : HeartRateStatus.Off; _state.HeartRateBpm = null; }
        if (!on)
        {
            await SendAsync(Aap.HeartRateStream(++_sequence, Aap.HeartRateService, 0), ct);
            await SendAsync(Aap.HeartRateStream(++_sequence, Aap.HeartRateLegacyService, 0), ct);
            return;
        }
        _heartLife = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _heart = RunHeartAsync(_heartLife.Token);
    }

    private async Task RunHeartAsync(CancellationToken ct)
    {
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                foreach ((byte[] packet, int delay) in new (byte[], int)[] {
                    (Aap.HeartRateConnectService0, 180), (Aap.HeartRateCapabilitiesService0, 220),
                    (Aap.HeartRateConnectService4, 180), (Aap.HeartRateCapabilitiesService4, 220),
                    (Aap.HeartRatePowerOn, 120), (Aap.HeartRateStream(++_sequence, Aap.HeartRateService, 1_000_000), 120),
                    (Aap.HeartRateStream(++_sequence, Aap.HeartRateLegacyService, 1_000_000), 0) })
                { await SendAsync(packet, ct); await Task.Delay(delay, ct); }
                await Task.Delay(TimeSpan.FromSeconds(12), ct);
                lock (_stateLock) if (_state.HeartRate == HeartRateStatus.Streaming) return;
            }
            lock (_stateLock) _state.HeartRate = HeartRateStatus.NoReading;
        }
        catch (OperationCanceledException) { }
        catch (IOException) { lock (_stateLock) _state.HeartRate = HeartRateStatus.Failed; }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (true)
            {
                byte[] packet = await _channel.ReceiveAsync(_life.Token);
                _first.TrySetResult();
                Mic?.OnPacket(packet);
                lock (_stateLock) Aap.Apply(packet, _state);
                if (Aap.IsSetting(packet)) _firstSetting.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        catch (IOException e) { lock (_stateLock) _error = e.Message; }
        finally { await _life.CancelAsync(); }
    }

    private readonly SemaphoreSlim _writes = new(1, 1);
    private async Task SendAsync(byte[] packet, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await _writes.WaitAsync(timeout.Token);
        try { await _channel.SendAsync(packet, timeout.Token); }
        finally { _writes.Release(); }
    }

    private async Task SendSettingAsync(byte[] packet, CancellationToken ct)
    {
        await SendAsync(packet, ct);
        lock (_stateLock) Aap.ApplySetting(packet, _state);
    }

    private bool Supports(DeviceCapabilities capability) { lock (_stateLock) return (_state.Capabilities & capability) != 0; }

    public async ValueTask DisposeAsync()
    {
        if (Mic is not null) await Mic.DisposeAsync();
        await _life.CancelAsync();
        await _reader;
        await _heart;
        _heartLife?.Dispose();
        await _channel.DisposeAsync();
        _life.Dispose();
    }
}
