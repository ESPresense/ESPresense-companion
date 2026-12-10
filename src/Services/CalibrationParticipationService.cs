namespace ESPresense.Services;

/// <summary>Whether an identity may contribute to automatic calibration, independently of its saved position.</summary>
public sealed record CalibrationParticipation(string Id, bool Enabled);

/// <summary>
/// Persists calibration exclusions in Companion configuration. Both node roles and anchored devices use the
/// same exact, case-insensitive id list; this service never deletes their state or changes firmware settings.
/// </summary>
public class CalibrationParticipationService(ConfigLoader config)
{
    public CalibrationParticipation Get(string id)
    {
        id = ValidateId(id);
        var optimization = config.Config?.Optimization ?? throw new InvalidOperationException("Config not loaded.");
        return new CalibrationParticipation(id, !(optimization.Exclude ?? Array.Empty<string>()).Contains(id, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<CalibrationParticipation> SetAsync(string id, bool enabled)
    {
        id = ValidateId(id);
        await config.UpdateOptimizationAsync(optimization =>
        {
            // Remove every case variant so including an identity reverses an exclusion, including one
            // entered manually in YAML. Preserve unrelated ids and optimization settings.
            var excluded = (optimization.Exclude ?? Array.Empty<string>()).Where(other => !string.Equals(other, id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (!enabled) excluded.Add(id);
            optimization.Exclude = excluded.ToArray();
        });
        return Get(id);
    }

    private static string ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl))
            throw new ArgumentException("An id must contain 1 to 1024 characters and no control characters.", nameof(id));
        return id;
    }
}
