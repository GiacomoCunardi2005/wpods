namespace WPods.Linux;

/// <summary>Optional MPRIS pause/resume, restricted to the AirPods being the default audio output.</summary>
internal sealed class EarPause(ICommandRunner runner)
{
    private int? _previous;
    private readonly HashSet<string> _paused = [];
    private long _expires;

    public void Reset() { _previous = null; _paused.Clear(); }

    public async Task UpdateAsync(LinuxSession session, bool enabled, CancellationToken ct)
    {
        (int? count, bool detection) = session.Ears;
        int? previous = _previous;
        _previous = count;
        if (!enabled || !detection || count is null)
        { _paused.Clear(); return; }
        if (previous is null || previous == count && _paused.Count == 0) return;
        try
        {
            string sink = await runner.RunAsync("pactl", ["get-default-sink"], ct);
            string address = session.Device.Address;
            if (!sink.Contains(address.Replace(':', '_'), StringComparison.OrdinalIgnoreCase)
                && !sink.Contains(address, StringComparison.OrdinalIgnoreCase))
            { _paused.Clear(); return; }
            string[] players = (await runner.RunAsync("playerctl", ["--list-all"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var playing = new List<string>();
            foreach (string player in players)
            {
                string status = await runner.RunAsync("playerctl", ["--player", player, "status"], ct);
                if (status.Trim() == "Playing") playing.Add(player);
            }
            if (count == previous)
            {
                if (playing.Count > 0 || Environment.TickCount64 >= _expires) _paused.Clear();
                return;
            }
            if (count < previous)
            {
                foreach (string player in playing)
                {
                    await runner.RunAsync("playerctl", ["--player", player, "pause"], ct);
                    _paused.Add(player);
                }
                _expires = Environment.TickCount64 + 15_000;
            }
            else
            {
                if (Environment.TickCount64 < _expires && playing.Count == 0)
                {
                    foreach (string player in _paused.Intersect(players))
                    {
                        if ((await runner.RunAsync("playerctl", ["--player", player, "status"], ct)).Trim() == "Paused")
                            await runner.RunAsync("playerctl", ["--player", player, "play"], ct);
                    }
                }
                _paused.Clear();
            }
        }
        catch (IOException e) { _paused.Clear(); Core.Log.Warn("earpause", e.Message); }
    }
}
