using System.Text.Json;

namespace WPods.Linux;

internal sealed record DevicePreferences(bool EarDetection = true, byte MicSide = 0, bool AllowOff = false, byte StemModes = 6);

internal sealed class Preferences
{
    private readonly string _path;
    private readonly Dictionary<string, DevicePreferences> _devices;
    public string? LastDevice { get; set; }
    public bool AutoPause { get; set; }

    public Preferences(string path)
    {
        _path = path;
        if (File.Exists(path))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path));
                _devices = saved?.Devices ?? [];
                LastDevice = saved?.LastDevice;
                AutoPause = saved?.AutoPause ?? false;
                return;
            }
            catch (JsonException) { Core.Log.Warn("linux", "Invalid preferences; using defaults until the next save."); }
        }
        _devices = [];
    }

    public DevicePreferences Get(string path) => _devices.GetValueOrDefault(path) ?? new();
    public void Set(string path, DevicePreferences value) { _devices[path] = value; Save(); }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Saved(_devices, LastDevice, AutoPause)));
        File.Move(temp, _path, overwrite: true);
    }

    private sealed record Saved(Dictionary<string, DevicePreferences> Devices, string? LastDevice, bool AutoPause);
}
