using System.Security.Cryptography;

namespace PatchStudio;

internal sealed record BackupFile(string Path, long Size, bool MatchesInstalled);

/// <summary>File operations around <see cref="AutoClaimPatch"/>: verified writes, backups and recovery.</summary>
internal static class PatchEngine
{
    public static Inspection Inspect(string dll) => AutoClaimPatch.Inspect(File.ReadAllBytes(dll));

    /// <summary>Writes a patched copy of <paramref name="source"/> and leaves the source alone.</summary>
    public static async Task BuildCopyAsync(string source, string output, ClaimOptions options, string? managedFolder)
    {
        if (SamePath(source, output)) throw new IOException("Choose a different destination for the patched copy.");
        CheckCopyDestination(output);
        var expected = HashIfPresent(output);
        var folders = new[] { Path.GetDirectoryName(Path.GetFullPath(source)), managedFolder }.OfType<string>();
        await CommitAsync(AutoClaimPatch.Apply(File.ReadAllBytes(source), options, folders), output, expected, null, null).ConfigureAwait(false);
    }

    /// <summary>Patches the game DLL in place. Returns the path of the clean backup when the DLL was unpatched.</summary>
    public static async Task<string?> InstallAsync(string dll, ClaimOptions options, Func<Task> closeGame)
    {
        var original = File.ReadAllBytes(dll);
        var wasClean = !AutoClaimPatch.Inspect(original).Patched;
        var patched = AutoClaimPatch.Apply(original, options, [Path.GetDirectoryName(dll)!]);
        return await CommitAsync(patched, dll, Hash(original), wasClean ? original : null, closeGame).ConfigureAwait(false);
    }

    /// <summary>Restores the matching backup, or removes the injected code when no backup exists. Returns the backup used.</summary>
    public static async Task<string?> RestoreAsync(string dll, Func<Task> closeGame)
    {
        var current = File.ReadAllBytes(dll);
        var installed = AutoClaimPatch.Inspect(current);
        if (!installed.Patched) throw new InvalidDataException("The installed DLL is not patched.");
        var backup = FindBackup(dll, installed.BuildId);
        var clean = backup is null ? AutoClaimPatch.Remove(current, [Path.GetDirectoryName(dll)!]) : File.ReadAllBytes(backup);
        await CommitAsync(clean, dll, Hash(current), null, closeGame).ConfigureAwait(false);
        return backup;
    }

    public static string? FindBackup(string dll, Guid build) => BackupFiles(dll).FirstOrDefault(file => IsCleanBuild(file, build));

    public static IReadOnlyList<BackupFile> ListBackups(string dll, Guid build) =>
        BackupFiles(dll).Select(file => new BackupFile(file, new FileInfo(file).Length, IsCleanBuild(file, build))).ToArray();

    private static IEnumerable<string> BackupFiles(string dll) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(dll)!, Path.GetFileName(dll) + ".*.bak")
            .Where(file =>
            {
                var suffix = Path.GetFileName(file)[Path.GetFileName(dll).Length..];
                return suffix.StartsWith(".pre-autoclaim.", StringComparison.OrdinalIgnoreCase) || suffix.Equals(".original.bak", StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(File.GetLastWriteTimeUtc);

    private static bool IsCleanBuild(string file, Guid build)
    {
        try { return Inspect(file) is { State: PatchState.Clean } found && found.BuildId == build; }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    public static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static void CheckCopyDestination(string destination)
    {
        if (Path.GetFullPath(destination).EndsWith(@"\BongoCat_Data\Managed\Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save the copy outside the game folder. Use Apply patch to change the installed game.");
        if (destination.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a DLL filename so that backups stay available for recovery.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string? HashIfPresent(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;
    private static IOException Changed() => new("The DLL changed during this operation, probably because of a Steam update. Refresh and try again.");

    private static async Task<string?> CommitAsync(byte[] content, string destination, string? expectedHash, byte[]? original, Func<Task>? closeGame)
    {
        // Keeps two copies of Patch Studio from swapping the same file at once.
        using var lease = new FileStream(destination + ".patchstudio.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (HashIfPresent(destination) != expectedHash) throw Changed();
        var staged = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, ".patchstudio-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            WriteVerified(staged, content);
            var backup = original is null ? null : PreserveOriginal(destination, original);
            if (closeGame is not null) await closeGame().ConfigureAwait(false);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (HashIfPresent(destination) != expectedHash) throw Changed();
                    if (expectedHash is null) File.Move(staged, destination);
                    else File.Replace(staged, destination, null);
                    return backup;
                }
                // Windows can hold the DLL briefly after the game exits.
                catch (IOException ex) when (attempt < 10 && (ex.HResult & 0xFFFF) is 32 or 33 or 1175)
                {
                    await Task.Delay(200).ConfigureAwait(false);
                }
            }
        }
        finally { File.Delete(staged); }
    }

    private static void WriteVerified(string path, byte[] content)
    {
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(content);
        if (Hash(File.ReadAllBytes(path)) != Hash(content)) throw new IOException("The file copy failed SHA-256 verification.");
    }

    private static string PreserveOriginal(string dll, byte[] original)
    {
        var hash = Hash(original);
        var path = dll + ".pre-autoclaim.bak";
        if (File.Exists(path) && HashIfPresent(path) != hash) path = dll + ".pre-autoclaim." + hash[..12].ToLowerInvariant() + ".bak";
        if (File.Exists(path))
        {
            if (HashIfPresent(path) != hash) throw new IOException("An existing backup is damaged: " + path);
            return path;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteVerified(temp, original);
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }
}
