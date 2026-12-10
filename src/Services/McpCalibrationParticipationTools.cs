using System.ComponentModel;
using System.Text.Json;
using ESPresense.Utils;
using ModelContextProtocol.Server;

namespace ESPresense.Services;

[McpServerToolType]
public class McpCalibrationParticipationTools(CalibrationParticipationService service)
{
    [McpServerTool(Name = "get_calibration_participation", ReadOnly = true)]
    [Description("Get whether a node or anchored device is included in automatic calibration. Its position and live readings are independent of this setting.")]
    public string GetCalibrationParticipation(
        [Description("Exact node or device id, matched case-insensitively")] string id)
    {
        try
        {
            return JsonSerializer.Serialize(service.Get(id), JsonDefaults.Web);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "set_calibration_participation", Destructive = false, Idempotent = true)]
    [Description("Include or exclude a node or anchored device from automatic calibration. Excluding a node covers both transmitter and receiver roles. Saves Companion configuration without deleting the identity, changing its position, or writing firmware settings.")]
    public async Task<string> SetCalibrationParticipation(
        [Description("Exact node or device id, matched case-insensitively; an old id may be excluded before it appears again")] string id,
        [Description("True to use this identity for calibration; false to exclude it")] bool enabled)
    {
        try
        {
            return JsonSerializer.Serialize(await service.SetAsync(id, enabled), JsonDefaults.Web);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Error(ex.Message);
        }
    }

    private static string Error(string error) => JsonSerializer.Serialize(new { ok = false, error }, JsonDefaults.Web);
}
