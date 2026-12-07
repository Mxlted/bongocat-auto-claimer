using System.Globalization;
using System.Text.Json;

namespace PatchStudio;

internal sealed record ClaimTiming(float Interval, float Normal, float Emote)
{
    public static ClaimTiming Defaults => new(5, 1, 2);
    public bool IsValid => Positive(Interval) && Positive(Normal) && Positive(Emote);
    private static bool Positive(float value) => float.IsFinite(value) && value > 0;

    public static float ReadSeconds(string text)
    {
        if ((float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
             float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && Positive(value))
            return value;
        throw new FormatException("Enter a number greater than zero in each timing field.");
    }
}

internal sealed class Preferences
{
    public string? GameFolder { get; set; }
    public ClaimTiming Timing { get; set; } = ClaimTiming.Defaults;
    public bool LaunchAfter { get; set; }

    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BongoCatPatchStudio", "settings.json");

    public static Preferences Load(string path)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path));
            if (settings is null) return new();
            if (settings.Timing?.IsValid != true) settings.Timing = ClaimTiming.Defaults;
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
