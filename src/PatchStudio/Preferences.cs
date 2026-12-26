using System.Text.Json;
using System.Text.Json.Serialization;

namespace PatchStudio;

internal sealed class Preferences
{
    public string? GameFolder { get; set; }
    public ClaimOptions Options { get; set; } = ClaimOptions.Defaults;
    public bool LaunchAfter { get; set; }
    /// <summary>The game build that was patched last, used to notice when a Steam update replaced the DLL.</summary>
    public Guid? PatchedBuild { get; set; }

    /// <summary>Settings written by Patch Studio 1.0.0.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LegacyTiming? Timing { get; set; }
    internal sealed record LegacyTiming(float Interval, float Normal, float Emote);

    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BongoCatPatchStudio", "settings.json");

    public static Preferences Load(string path)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new();
            if (settings.Timing is { } old) settings.Options = ClaimOptions.FromTimings(old.Interval, old.Normal, old.Emote);
            settings.Timing = null;
            if (settings.Options?.IsValid != true) settings.Options = ClaimOptions.Defaults;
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
