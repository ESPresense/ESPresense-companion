using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using ESPresense.Models;
using ESPresense.Utils;
using ModelContextProtocol.Server;

namespace ESPresense.Services;

/// <summary>
/// MCP tools for a tracked device's settings (name, alias, rssi@1m, anchor), backed by the same
/// <see cref="DeviceSettingsStore"/> as GET/PUT /api/device/{id}, so they publish the same retained
/// <c>espresense/settings/{id}/config</c> message the device page does.
/// </summary>
[McpServerToolType]
public class McpDeviceTools(DeviceSettingsStore store, State state)
{
    private static readonly JsonSerializerOptions Json = JsonDefaults.Web;

    private static string Error(string error) => JsonSerializer.Serialize(new { ok = false, error }, Json);

    [McpServerTool(Name = "get_device_settings", ReadOnly = true)]
    [Description("Get a device's stored settings: id (its alias: the id nodes publish it under, if set), originalId (the id the settings are stored under), name, rssi@1m (reference RSSI at 1 m, used to turn RSSI into distance), the anchor position x/y/z (metres) if it is anchored, and calibrate (false when the anchor is kept out of automatic calibration; absent means it is used). A device nodes have seen but with no stored settings returns just id and originalId. tracked says whether Companion is currently tracking (locating) it.")]
    public string GetDeviceSettings(
        [Description("Device identifier or alias")] string deviceId)
    {
        var settings = store.Get(deviceId);
        if (settings == null && !IsKnown(deviceId))
            return Error($"Unknown device '{deviceId}': no stored settings and not seen by any node.");

        return JsonSerializer.Serialize(new
        {
            ok = true,
            deviceId,
            settings = settings ?? new DeviceSettings { Id = deviceId, OriginalId = deviceId },
            tracked = state.Devices.TryGetValue(settings?.Id ?? deviceId, out var device) && device.Track
        }, Json);
    }

    [McpServerTool(Name = "set_device_settings")]
    [Description("Set a device's settings via retained MQTT, like the device page. Only the fields passed change; the rest of the stored settings are kept. Write to the device's original id, not its alias. Pass an empty string for name or alias to clear it.")]
    public async Task<string> SetDeviceSettings(
        [Description("Device identifier (the original id the settings are stored under)")] string deviceId,
        [Description("Display name, up to 128 characters")] string? name = null,
        [Description("Alias, up to 64 characters: stored as the settings' id. Nodes then publish the device under this id instead of deviceId, so its Home Assistant entities move to the new id.")] string? alias = null,
        [Description("rssi@1m: the reference RSSI (dBm) this device is received at 1 m, -127..128. Distance is computed from it, so a device that reads too far on every node needs a lower (more negative) value, too near a higher one.")] int? rssiAt1m = null,
        [Description("Anchor X position, metres. An anchor needs x, y and z.")] double? x = null,
        [Description("Anchor Y position, metres")] double? y = null,
        [Description("Anchor Z position (height), metres")] double? z = null,
        [Description("Remove the anchor position (x, y, z). Cannot be combined with x, y or z.")] bool clearAnchor = false,
        [Description("Whether automatic calibration uses this anchored device's known position. False keeps it anchored and visible but leaves its links out of fitting and validation.")] bool? calibrate = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return Error("deviceId is required.");

        if (store.Get(deviceId) == null && !IsKnown(deviceId))
            return Error($"Unknown device '{deviceId}': no stored settings and not seen by any node.");

        if (clearAnchor && (x.HasValue || y.HasValue || z.HasValue))
            return Error("clearAnchor cannot be combined with x, y or z.");

        string? invalid = null;
        DeviceSettings? merged;
        try
        {
            // Patch merges from the newest settings, including an earlier set whose MQTT echo has not come back yet.
            merged = await store.Patch(deviceId, existing =>
            {
                var next = new DeviceSettings
                {
                    Id = existing?.Id,
                    Name = existing?.Name,
                    RefRssi = existing?.RefRssi,
                    X = existing?.X,
                    Y = existing?.Y,
                    Z = existing?.Z,
                    Calibrate = existing?.Calibrate,
                };
                if (name != null) next.Name = name.Length == 0 ? null : name;
                if (alias != null) next.Id = alias.Length == 0 ? null : alias;
                if (rssiAt1m.HasValue) next.RefRssi = rssiAt1m;
                if (x.HasValue) next.X = x;
                if (y.HasValue) next.Y = y;
                if (z.HasValue) next.Z = z;
                if (clearAnchor) next.X = next.Y = next.Z = null;
                // Stored only when off: an unset value already means "used".
                if (calibrate.HasValue) next.Calibrate = calibrate.Value ? null : false;

                invalid = Validate(next);
                return invalid == null ? next : null;
            });
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }

        if (invalid != null || merged == null)
            return Error(invalid ?? "Nothing was published.");

        return JsonSerializer.Serialize(new { ok = true, deviceId, settings = merged }, Json);
    }

    // Every device a node has reported, tracked or not; Device.Track says whether the tracker follows it.
    private bool IsKnown(string id) => state.Devices.ContainsKey(id);

    private static string? Validate(DeviceSettings settings)
    {
        // The model's own attributes: id 64, name 128, rssi@1m -127..128.
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(settings, new ValidationContext(settings), results, validateAllProperties: true))
            return string.Join(" ", results.Select(r => r.ErrorMessage));

        double?[] axes = [settings.X, settings.Y, settings.Z];
        if (axes.Any(a => a.HasValue && !double.IsFinite(a.Value)))
            return "Anchor x, y and z must be finite numbers.";
        var set = axes.Count(a => a.HasValue);
        if (set is > 0 and < 3)
            return "An anchor needs x, y and z; pass all three (or clearAnchor to remove it).";

        return null;
    }
}
