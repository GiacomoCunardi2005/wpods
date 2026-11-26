using System.Text.Json;
using WPods.Core;

namespace WPods.Linux;

internal sealed record BluezDevice(string Path, string Address, string AdapterAddress, string Name, bool Connected, ushort ProductId);
internal sealed record BluezSnapshot(IReadOnlyList<BluezDevice> Devices, bool HasAdapter, bool Powered);

internal interface IBluez
{
    Task<BluezSnapshot> SnapshotAsync(CancellationToken ct);
    Task SetConnectedAsync(BluezDevice device, bool connected, CancellationToken ct);
}

/// <summary>Use BlueZ's system D-Bus API; never parse translated bluetoothctl output or read pairing keys.</summary>
internal sealed class Bluez(ICommandRunner runner) : IBluez
{
    public async Task<BluezSnapshot> SnapshotAsync(CancellationToken ct)
    {
        string json = await runner.RunAsync("busctl",
            ["--system", "--json=short", "--timeout=30", "call", "org.bluez", "/", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects"], ct);
        return Parse(json);
    }

    internal static BluezSnapshot Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement objects = document.RootElement.GetProperty("data")[0];
        var devices = new List<BluezDevice>();
        bool hasAdapter = false, powered = false;
        foreach (JsonProperty item in objects.EnumerateObject())
        {
            if (item.Value.TryGetProperty("org.bluez.Adapter1", out JsonElement adapter))
            {
                hasAdapter = true;
                powered |= Boolean(adapter, "Powered");
            }
            if (!item.Value.TryGetProperty("org.bluez.Device1", out JsonElement properties)
                || !Boolean(properties, "Paired"))
            {
                continue;
            }
            string address = String(properties, "Address");
            string adapterPath = String(properties, "Adapter");
            if (!Mac.TryParse(address, out _) || !objects.TryGetProperty(adapterPath, out JsonElement adapterObject)
                || !adapterObject.TryGetProperty("org.bluez.Adapter1", out JsonElement deviceAdapter))
            {
                continue;
            }
            string name = String(properties, "Alias");
            if (name.Length == 0) name = String(properties, "Name");
            ushort product = ProductId(String(properties, "Modalias"));
            bool aap = properties.TryGetProperty("UUIDs", out JsonElement uuids)
                && uuids.GetProperty("data").EnumerateArray().Any(u =>
                    string.Equals(u.GetString(), "74ec2172-0bad-4d01-8f77-997b2be0722a", StringComparison.OrdinalIgnoreCase));
            if (!aap && Models.FromProximityId(product) is null && !name.Contains("AirPods", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            devices.Add(new BluezDevice(item.Name, address, String(deviceAdapter, "Address"),
                name.Length == 0 ? "AirPods" : name, Boolean(properties, "Connected"), product));
        }
        return new BluezSnapshot(devices, hasAdapter, powered);
    }

    public async Task SetConnectedAsync(BluezDevice device, bool connected, CancellationToken ct) =>
        _ = await runner.RunAsync("busctl", ["--system", "--timeout=30", "call", "org.bluez", device.Path,
            "org.bluez.Device1", connected ? "Connect" : "Disconnect"], ct);

    private static bool Boolean(JsonElement properties, string key) =>
        properties.TryGetProperty(key, out JsonElement value) && value.GetProperty("data").GetBoolean();

    private static string String(JsonElement properties, string key) =>
        properties.TryGetProperty(key, out JsonElement value) ? value.GetProperty("data").GetString() ?? "" : "";

    private static ushort ProductId(string modalias)
    {
        // BlueZ Device ID: bluetooth:v004Cp2014d.... Only Apple's vendor ID is accepted.
        const string prefix = "bluetooth:v004Cp";
        if (!modalias.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || modalias.Length < prefix.Length + 4)
            return 0;
        return ushort.TryParse(modalias.AsSpan(prefix.Length, 4), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out ushort product) ? product : (ushort)0;
    }
}
