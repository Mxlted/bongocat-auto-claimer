using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PatchStudio;

internal sealed record GameInstall(string Root)
{
    private const string AppId = "3419430";
    public string Managed => Path.Combine(Root, "BongoCat_Data", "Managed");
    public string Dll => Path.Combine(Managed, "Assembly-CSharp.dll");
    public string Exe => Path.Combine(Root, "BongoCat.exe");

    public static GameInstall? FromFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        var dir = new DirectoryInfo(path);
        if (dir.Name.Equals("Managed", StringComparison.OrdinalIgnoreCase)) dir = dir.Parent;
        if (dir?.Name.Equals("BongoCat_Data", StringComparison.OrdinalIgnoreCase) == true) dir = dir.Parent;
        if (dir is null) return null;
        var game = new GameInstall(DisplayCase(dir));
        return File.Exists(game.Exe) && File.Exists(game.Dll) ? game : null;
    }

    // Steam stores its own path in lowercase. Use the names on disk instead.
    private static string DisplayCase(DirectoryInfo folder)
    {
        if (folder.Parent is not { } parent) return folder.FullName.ToUpperInvariant();
        try { return Path.Combine(DisplayCase(parent), parent.EnumerateDirectories(folder.Name).FirstOrDefault()?.Name ?? folder.Name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Path.TrimEndingDirectorySeparator(folder.FullName); }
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
            var manifest = ReadIfAvailable(Path.Combine(apps, $"appmanifest_{AppId}.acf"));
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

    /// <summary>Steam's view of this installation, or null when the folder is outside a Steam library.</summary>
    public (string Build, bool UpdatePending)? SteamBuild()
    {
        var apps = Directory.GetParent(Root)?.Parent?.FullName;
        if (apps is null) return null;
        var manifest = ReadIfAvailable(Path.Combine(apps, $"appmanifest_{AppId}.acf"));
        string Value(string key) => Regex.Match(manifest, $"""(?im)^\s*"{key}"\s+"(\d+)"\s*$""").Groups[1].Value;
        var build = Value("buildid");
        if (build.Length == 0) return null;
        var target = Value("TargetBuildID");
        return (build, target.Length > 0 && target != "0" && target != build);
    }

    public bool IsRunning
    {
        get
        {
            var running = FindProcesses();
            foreach (var process in running) process.Dispose();
            return running.Count > 0;
        }
    }

    // Other copies of the game are left alone.
    private List<Process> FindProcesses()
    {
        var matches = new List<Process>();
        foreach (var process in Process.GetProcessesByName("BongoCat"))
        {
            if (string.Equals(ImagePath(process.Id), Exe, StringComparison.OrdinalIgnoreCase)) matches.Add(process);
            else process.Dispose();
        }
        return matches;
    }

    /// <summary>Asks the game to close. <paramref name="confirmForce"/> decides whether to end it if it stays open.</summary>
    public async Task CloseAsync(Func<Task<bool>>? confirmForce)
    {
        foreach (var process in FindProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.CloseMainWindow() && await ExitsWithinAsync(process, 6).ConfigureAwait(false)) continue;
                    if (process.HasExited) continue;
                    if (confirmForce is null || !await confirmForce().ConfigureAwait(false)) throw StillRunning();
                    process.Kill();
                    if (!await ExitsWithinAsync(process, 5).ConfigureAwait(false)) throw StillRunning();
                }
                catch (InvalidOperationException) { } // It exited between two calls.
                catch (Win32Exception) { throw StillRunning(); }
            }
        }
    }

    private static async Task<bool> ExitsWithinAsync(Process process, int seconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    private static IOException StillRunning() => new("Bongo Cat is still running. Quit it from its tray menu, then try again.");

    public void Launch() => Process.Start(new ProcessStartInfo(Exe) { WorkingDirectory = Root, UseShellExecute = true })?.Dispose();

    // The full path keeps Windows from picking up an explorer.exe placed beside Patch Studio.
    public void OpenFolder() => Process.Start(new ProcessStartInfo(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { ArgumentList = { "/select,", Dll } })?.Dispose();

    public static void VerifyWithSteam() => Process.Start(new ProcessStartInfo($"steam://validate/{AppId}") { UseShellExecute = true })?.Dispose();

    // Unlike Process.MainModule, this also works when the game runs as administrator.
    private static string? ImagePath(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        var handle = OpenProcess(queryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            var length = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, [Out] char[] path, ref int length);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
