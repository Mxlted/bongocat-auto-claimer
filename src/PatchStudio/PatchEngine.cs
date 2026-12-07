using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PatchStudio;

internal sealed record Inspection(Guid BuildId, bool Patched, bool Verified, ClaimTiming? Timing, bool WasPatched);
internal sealed record PatchResult(string? Backup);

internal sealed class PatchEngine : IDisposable
{
    private readonly DirectoryInfo workspace = Directory.CreateTempSubdirectory("BongoCatStudio-");

    public PatchEngine()
    {
        foreach (var name in new[] { "Mono.Cecil.dll", "PatchAutoClaim.ps1" })
        {
            using var embedded = typeof(PatchEngine).Assembly.GetManifestResourceStream("Worker." + name)
                ?? throw new InvalidDataException($"The application is missing {name}.");
            using var output = File.Create(Path.Combine(workspace.FullName, name));
            embedded.CopyTo(output);
        }
    }

    public Task<Inspection> InspectAsync(string dll) => RunWorkerAsync(dll, null);

    private async Task<Inspection> RunWorkerAsync(string dll, ClaimTiming? timing)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var value in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", Path.Combine(workspace.FullName, "PatchAutoClaim.ps1"), "-AssemblyPath", dll,
            "-CecilPath", Path.Combine(workspace.FullName, "Mono.Cecil.dll"), "-ReportJson" })
            info.ArgumentList.Add(value);
        if (timing is null) info.ArgumentList.Add("-ValidateOnly");
        else
        {
            if (!timing.IsValid) throw new ArgumentException("All timing values must be finite and greater than zero.");
            void AddSeconds(string name, float seconds)
            {
                info.ArgumentList.Add(name);
                info.ArgumentList.Add(seconds.ToString("R", CultureInfo.InvariantCulture));
            }
            AddSeconds("-IntervalSeconds", timing.Interval);
            AddSeconds("-NormalInitialDelaySeconds", timing.Normal);
            AddSeconds("-EmoteInitialDelaySeconds", timing.Emote);
        }

        using var process = Process.Start(info) ?? throw new IOException("Windows PowerShell could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw new IOException("The patcher timed out. Check the game folder and try again.");
        }
        var output = await stdout.ConfigureAwait(false);
        var error = (await stderr.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0) throw new InvalidDataException(error.Length > 0 ? error : "The patcher could not read this assembly.");
        return JsonSerializer.Deserialize<Inspection>(output) ?? throw new InvalidDataException("The patcher returned an empty result.");
    }

    public async Task<PatchResult> PatchAsync(string input, string output, ClaimTiming timing, Func<Task>? beforeWrite = null)
    {
        var inPlace = SamePath(input, output);
        var destinationHash = HashIfPresent(output);
        var staging = workspace.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        try
        {
            var staged = Path.Combine(staging.FullName, "Assembly-CSharp.dll");
            CopyContents(input, staged);
            if (inPlace && Hash(staged) != destinationHash) throw Changed();
            var report = await RunWorkerAsync(staged, timing).ConfigureAwait(false);
            if (!report.Verified || report.Timing != timing) throw new InvalidDataException("The patched copy failed verification.");
            return await CommitAsync(staged, output, destinationHash, inPlace && !report.WasPatched, beforeWrite).ConfigureAwait(false);
        }
        finally { staging.Delete(recursive: true); }
    }

    public async Task<PatchResult> InstallAsync(string source, string target, bool restore, Func<Task> beforeWrite)
    {
        if (SamePath(source, target)) throw new IOException("Choose a separate source file.");
        var destinationHash = Hash(target);
        var staging = workspace.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        try
        {
            var staged = Path.Combine(staging.FullName, "Assembly-CSharp.dll");
            CopyContents(source, staged);
            var reports = await Task.WhenAll(InspectAsync(target), InspectAsync(staged)).ConfigureAwait(false);
            var installed = reports[0];
            var incoming = reports[1];
            if (installed.BuildId != incoming.BuildId) throw new InvalidDataException("This DLL belongs to a different game build. Choose a file from the installed build.");
            if (restore && incoming.Patched) throw new InvalidDataException("This backup already contains the auto-claim patch.");
            if (!restore && !incoming.Verified) throw new InvalidDataException("Choose a DLL verified by this patcher, or build a fresh patched copy.");
            return await CommitAsync(staged, target, destinationHash, !restore && !installed.Patched, beforeWrite).ConfigureAwait(false);
        }
        finally { staging.Delete(recursive: true); }
    }

    public static Task<PatchResult> ExportAsync(string source, string output)
    {
        if (SamePath(source, output)) throw new IOException("Choose a different destination for the exported DLL.");
        return CommitAsync(source, output, HashIfPresent(output), false, null);
    }

    public static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    public static void CheckExportDestination(string destination)
    {
        if (Path.GetFullPath(destination).EndsWith(@"\BongoCat_Data\Managed\Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save the copy outside the game installation. Use Install patched DLL to deploy it.");
        if (destination.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a DLL filename to keep backup files available for recovery.");
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static string? HashIfPresent(string path) => File.Exists(path) ? Hash(path) : null;
    private static IOException Changed() => new("The destination file changed during this operation. Refresh the installation and try again.");

    private static async Task<PatchResult> CommitAsync(string source, string destination, string? expectedHash,
        bool preserveOriginal, Func<Task>? beforeWrite)
    {
        // Cooperating instances only lock the destination during the final verified swap.
        using var lease = new FileStream(destination + ".patchstudio.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (HashIfPresent(destination) != expectedHash) throw Changed();
        var sibling = Path.Combine(Path.GetDirectoryName(destination)!, ".patchstudio-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            CopyVerified(source, sibling);
            var backup = preserveOriginal ? PreserveOriginal(destination, expectedHash!) : null;
            if (beforeWrite is not null) await beforeWrite().ConfigureAwait(false);
            if (HashIfPresent(destination) != expectedHash) throw Changed();
            if (expectedHash is null) File.Move(sibling, destination);
            else File.Replace(sibling, destination, null);
            return new(backup);
        }
        finally { File.Delete(sibling); }
    }

    private static void CopyVerified(string source, string destination)
    {
        CopyContents(source, destination);
        if (Hash(source) != Hash(destination)) throw new IOException("The file copy failed SHA-256 verification.");
    }

    private static void CopyContents(string source, string destination)
    {
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static string PreserveOriginal(string target, string hash)
    {
        var path = target + ".pre-autoclaim.bak";
        if (File.Exists(path) && Hash(path) != hash) path = target + ".pre-autoclaim." + hash[..12].ToLowerInvariant() + ".bak";
        if (File.Exists(path))
        {
            if (Hash(path) != hash) throw new IOException("The versioned backup differs from the installed DLL. Check the backup before continuing.");
            return path;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            CopyVerified(target, temp);
            if (Hash(temp) != hash) throw Changed();
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }

    public static string? FindBackup(string dll, Guid build)
    {
        var folder = Path.GetDirectoryName(dll)!;
        var candidates = Directory.EnumerateFiles(folder, Path.GetFileName(dll) + ".pre-autoclaim.*.bak")
            .Concat([dll + ".pre-autoclaim.bak", dll + ".original.bak"])
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(File.GetLastWriteTimeUtc);
        foreach (var file in candidates)
        {
            try
            {
                using var input = File.OpenRead(file);
                using var pe = new PEReader(input);
                var metadata = pe.GetMetadataReader();
                if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != build) continue;
                foreach (var handle in metadata.TypeDefinitions)
                {
                    var type = metadata.GetTypeDefinition(handle);
                    if (metadata.GetString(type.Namespace) != "BongoCat" || metadata.GetString(type.Name) != "Shop") continue;
                    if (!type.GetMethods().Any(method => metadata.GetString(metadata.GetMethodDefinition(method).Name) == "AutoClaimTick"))
                        return file;
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public void Dispose()
    {
        try { workspace.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
