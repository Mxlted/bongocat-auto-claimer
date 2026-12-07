using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PatchStudio;

internal sealed record GameInstall(string Root)
{
    public string Dll => Path.Combine(Root, "BongoCat_Data", "Managed", "Assembly-CSharp.dll");
    public string Exe => Path.Combine(Root, "BongoCat.exe");

    public static GameInstall? FromFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        var dir = new DirectoryInfo(path);
        if (dir.Name.Equals("Managed", StringComparison.OrdinalIgnoreCase)) dir = dir.Parent;
        if (dir?.Name.Equals("BongoCat_Data", StringComparison.OrdinalIgnoreCase) == true) dir = dir.Parent;
        if (dir is null) return null;
        var game = new GameInstall(dir.FullName);
        return File.Exists(game.Exe) && File.Exists(game.Dll) ? game : null;
    }

    public static GameInstall? Detect(string? savedFolder)
    {
        var selected = FromFolder(savedFolder) ?? FromFolder(Environment.GetEnvironmentVariable("BONGOCAT_MANAGED_DIR"));
        if (selected is not null) return selected;

        using var userSteam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        using var machineSteam = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
        string?[] roots = [
            userSteam?.GetValue("SteamPath") as string, machineSteam?.GetValue("InstallPath") as string,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        ];
        return FromSteamRoots(roots.OfType<string>());
    }

    internal static GameInstall? FromSteamRoots(IEnumerable<string> roots)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists).Select(Path.GetFullPath))
        {
            libraries.Add(root);
            var vdf = ReadIfAvailable(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
            foreach (Match entry in Regex.Matches(vdf, """(?im)^\s*"(?:path|\d+)"\s+"([^"]+)"\s*$"""))
            {
                var library = entry.Groups[1].Value.Replace(@"\\", @"\");
                if (Path.IsPathFullyQualified(library)) libraries.Add(Path.GetFullPath(library));
            }
        }
        foreach (var library in libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            var manifest = ReadIfAvailable(Path.Combine(apps, "appmanifest_3419430.acf"));
            var name = Regex.Match(manifest, """(?im)^\s*"installdir"\s+"([^"]+)"\s*$""").Groups[1].Value;
            if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name)) continue;
            var game = FromFolder(Path.Combine(apps, "common", name));
            if (game is not null) return game;
        }
        return libraries.Select(library => FromFolder(Path.Combine(library, "steamapps", "common", "BongoCat")))
            .FirstOrDefault(game => game is not null);
    }

    private static string ReadIfAvailable(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    // Only the selected installation may be asked to close.
    public async Task CloseForWriteAsync()
    {
        foreach (var process in Process.GetProcessesByName("BongoCat"))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    if (!string.Equals(process.MainModule?.FileName, Exe, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!process.CloseMainWindow()) throw CloseManually();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (Win32Exception) { throw CloseManually(); }
                catch (OperationCanceledException) { throw CloseManually(); }
            }
        }
    }

    private static IOException CloseManually() => new("Quit Bongo Cat from its tray menu, then try again.");

    public void Launch()
    {
        Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Root, UseShellExecute = true });
    }
}
