using System.Globalization;

namespace PatchStudio;

/// <summary>Everything the user can configure about the injected patch. These values are stored in the DLL itself.</summary>
internal sealed record ClaimOptions(float Interval, bool Normal, float NormalDelay, bool Emote, float EmoteDelay, int Reserve)
{
    public const float MinInterval = 0.5f, MaxSeconds = 3600;
    public const int MaxReserve = 1_000_000_000;

    public static ClaimOptions Defaults { get; } = new(5, true, 1, true, 2, 0);

    public bool IsValid => InRange(Interval, MinInterval) && InRange(NormalDelay, 0) && InRange(EmoteDelay, 0)
        && Reserve is >= 0 and <= MaxReserve && (Normal || Emote);

    /// <summary>Brings timings written by older releases, which had no upper or lower limits, into the supported range.</summary>
    public static ClaimOptions FromTimings(float interval, float normal, float emote)
    {
        static float Limit(float value, float min, float fallback) => float.IsFinite(value) ? Math.Clamp(value, min, MaxSeconds) : fallback;
        return Defaults with
        {
            Interval = Limit(interval, MinInterval, Defaults.Interval),
            NormalDelay = Limit(normal, 0, Defaults.NormalDelay),
            EmoteDelay = Limit(emote, 0, Defaults.EmoteDelay)
        };
    }

    public static float? ParseSeconds(string text, float min) =>
        (float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
         float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && InRange(value, min) ? value : null;

    /// <summary>Accepts grouped numbers such as "10 000" or "10,000".</summary>
    public static int? ParsePets(string text)
    {
        var digits = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '.' or '\'')));
        if (digits.Length == 0) return 0;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= MaxReserve ? value : null;
    }

    public string Describe()
    {
        var chests = (Normal, Emote) switch { (true, true) => "Normal and emote chests", (true, false) => "Normal chests only", _ => "Emote chests only" };
        var reserve = Reserve > 0 ? $", keeping {Reserve:N0} pets in reserve" : "";
        return $"{chests}, checked every {Interval:0.##} s{reserve}.";
    }

    private static bool InRange(float value, float min) => float.IsFinite(value) && value >= min && value <= MaxSeconds;
}
