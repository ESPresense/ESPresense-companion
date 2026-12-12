using ESPresense.Models;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Utils;

/// <summary>Receiver gain shared by optimization, scoring, and iterative localization.</summary>
public static class AntennaGain
{
    /// <summary>Gain in dB; unconfigured or partially calibrated receivers are isotropic.</summary>
    public static double Db(ConfigAntenna? profile, double? azimuth, double? elevation, Point3D receiver, Point3D transmitter)
    {
        if (profile == null || azimuth is not { } az || elevation is not { } el || !double.IsFinite(az) || !double.IsFinite(el)) return 0;
        var path = transmitter - receiver;
        if (path.Length < 1e-9) return 0;
        az *= Math.PI / 180;
        el *= Math.PI / 180;
        var cosine = Math.Clamp((Math.Sin(az) * Math.Cos(el) * path.X + Math.Cos(az) * Math.Cos(el) * path.Y + Math.Sin(el) * path.Z) / path.Length, -1, 1);
        // Peak at boresight, smooth front-lobe rolloff, and a bounded rear lobe.
        var gain = profile.GMaxDb + 10 * Math.Max(0, profile.PatternExponent) * Math.Log10(Math.Max(Math.Abs(cosine), 1e-6));
        if (cosine < 0) gain -= Math.Max(0, profile.BackLoss);
        return Math.Max(profile.GMaxDb - Math.Max(0, profile.BackLoss) - 60, gain);
    }

    internal static double? Azimuth(double? value) => value is { } v ? (Math.Round(v / 15) * 15 % 360 + 360) % 360 : null;
    internal static double? Elevation(double? value) => value is { } v ? Math.Clamp(Math.Round(v / 15) * 15, -90, 90) : null;
}
