using System.Globalization;
using System.Runtime.InteropServices;

namespace PatchStudio;

/// <summary>Command line for scripts and for the desktop shortcut.</summary>
internal static class Cli
{
    private const string Help = """
        Bongo Cat Patch Studio

        BongoCatPatchStudio.exe                 Open the app
        BongoCatPatchStudio.exe <command>

        Commands
          status                 Show the installed build, patch and backup
          check <dll>            Inspect any copy of Assembly-CSharp.dll
          patch                  Patch the installed game
          restore                Put the original DLL back
          play                   Patch if needed, then start the game
          help                   Show this text

        Patch settings (saved for next time, and shared with the app)
          --interval <seconds>       Time between checks, 0.5 to 3600
          --normal <on|off>          Claim normal chests
          --emote <on|off>           Claim emote chests
          --normal-delay <seconds>   First normal chest check after the game starts
          --emote-delay <seconds>    First emote chest check after the game starts
          --reserve <pets>           Never claim if fewer pets than this would remain

        Other options
          --game <folder>            Use this installation instead of the saved or detected one
          --input <dll> --output <dll>   With patch: write a patched copy and leave the game alone
          --launch                   With patch or restore: start the game afterwards
          --force                    End the game if it does not close when asked

        Exit codes: 0 success, 1 failure, 2 invalid command line
        """;

    private sealed class UsageException(string message) : Exception(message);

    /// <summary>Lets a windowed program print to the terminal that started it. Redirected output already works.</summary>
    public static void AttachToTerminal()
    {
        if (GetStdHandle(-11) is 0 or -1) AttachConsole(-1);
    }

    public static async Task<int> RunAsync(string[] args, string settingsFile, TextWriter output, TextWriter error)
    {
        try { return await ExecuteAsync(args, settingsFile, output).ConfigureAwait(false); }
        catch (UsageException ex)
        {
            error.WriteLine(ex.Message + " Run 'BongoCatPatchStudio.exe help' for usage.");
            return 2;
        }
        catch (Exception ex)
        {
            error.WriteLine("Failed: " + Explain(ex));
            return 1;
        }
    }

    public static string Explain(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows denied access to a file. Check the folder permissions, or run Patch Studio as administrator.",
        BadImageFormatException => "This file is not a readable .NET DLL.",
        _ => ex.Message
    };

    private static async Task<int> ExecuteAsync(string[] args, string settingsFile, TextWriter output)
    {
        var preferences = Preferences.Load(settingsFile);
        var options = preferences.Options;
        string? command = null, file = null, folder = null, input = null, copy = null;
        bool launch = false, force = false;

        var queue = new Queue<string>(args);
        string Next(string name) => queue.TryDequeue(out var value) ? value : throw new UsageException($"{name} needs a value.");
        float Seconds(string name, float min) => ClaimOptions.ParseSeconds(Next(name), min)
            ?? throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"{name} must be between {min} and {ClaimOptions.MaxSeconds} seconds."));
        bool Switch(string name) => Next(name).ToLowerInvariant() switch
            { "on" or "true" or "1" => true, "off" or "false" or "0" => false, _ => throw new UsageException($"{name} must be on or off.") };

        while (queue.TryDequeue(out var arg))
        {
            switch (arg.ToLowerInvariant())
            {
                case "--interval": options = options with { Interval = Seconds(arg, ClaimOptions.MinInterval) }; break;
                case "--normal-delay": options = options with { NormalDelay = Seconds(arg, 0) }; break;
                case "--emote-delay": options = options with { EmoteDelay = Seconds(arg, 0) }; break;
                case "--normal": options = options with { Normal = Switch(arg) }; break;
                case "--emote": options = options with { Emote = Switch(arg) }; break;
                case "--reserve": options = options with { Reserve = ClaimOptions.ParsePets(Next(arg)) ?? throw new UsageException("--reserve must be a whole number.") }; break;
                case "--game": folder = Next(arg); break;
                case "--input": input = Next(arg); break;
                case "--output": copy = Next(arg); break;
                case "--launch": launch = true; break;
                case "--force": force = true; break;
                case "-h" or "--help" or "/?": command = "help"; break;
                default:
                    if (arg.StartsWith('-')) throw new UsageException($"Unknown option {arg}.");
                    if (command is null) command = arg.ToLowerInvariant();
                    else if (command == "check" && file is null) file = arg;
                    else throw new UsageException($"Unexpected argument {arg}.");
                    break;
            }
        }
        if (!options.IsValid) throw new UsageException("Turn on at least one kind of chest.");
        if (input is null != copy is null) throw new UsageException("Use --input and --output together.");

        GameInstall? Find() => folder is null ? GameInstall.Detect(preferences.GameFolder) : GameInstall.FromFolder(folder);
        GameInstall Game() => Find() ?? throw new DirectoryNotFoundException("Bongo Cat was not found. Use --game to give its folder.");
        Task Close(GameInstall game) => game.CloseAsync(force ? () => Task.FromResult(true) : null);

        switch (command)
        {
            case null or "help":
                output.WriteLine(Help);
                return 0;
            case "check":
                output.WriteLine(Describe(PatchEngine.Inspect(file ?? throw new UsageException("check needs a DLL."))));
                return 0;
            case "status":
            {
                var game = Game();
                output.WriteLine("Game    " + game.Root + (game.IsRunning ? " (running)" : ""));
                if (game.SteamBuild() is { } steam) output.WriteLine("Build   " + steam.Build + (steam.UpdatePending ? " (Steam update pending)" : ""));
                var found = PatchEngine.Inspect(game.Dll);
                output.WriteLine("Patch   " + Describe(found));
                output.WriteLine("Backup  " + (PatchEngine.FindBackup(game.Dll, found.BuildId) ?? "None for this build"));
                return 0;
            }
            case "patch" when input is not null:
                await PatchEngine.BuildCopyAsync(input, copy!, options, Find()?.Managed).ConfigureAwait(false);
                output.WriteLine("Saved " + Path.GetFullPath(copy!) + Environment.NewLine + options.Describe());
                return 0;
            case "patch":
            {
                var game = Game();
                await PatchAsync(game).ConfigureAwait(false);
                if (launch) game.Launch();
                return 0;
            }
            case "restore":
            {
                var game = Game();
                var backup = await PatchEngine.RestoreAsync(game.Dll, () => Close(game)).ConfigureAwait(false);
                Remember(preferences.Options, null);
                output.WriteLine(backup is null ? "Removed the patch. No backup was available for this build." : "Restored " + backup);
                if (launch) game.Launch();
                return 0;
            }
            case "play":
            {
                var game = Game();
                if (PatchEngine.Inspect(game.Dll).State != PatchState.Current) await PatchAsync(game).ConfigureAwait(false);
                if (!game.IsRunning) game.Launch();
                return 0;
            }
            default:
                throw new UsageException($"Unknown command {command}.");
        }

        async Task PatchAsync(GameInstall game)
        {
            var backup = await PatchEngine.InstallAsync(game.Dll, options, () => Close(game)).ConfigureAwait(false);
            Remember(options, PatchEngine.Inspect(game.Dll).BuildId);
            output.WriteLine("Patched " + game.Dll + Environment.NewLine + options.Describe());
            if (backup is not null) output.WriteLine("Backup  " + backup);
        }

        // "play" and the app reuse these. A game given with --game is a one-off and does not replace them.
        void Remember(ClaimOptions used, Guid? build)
        {
            if (folder is not null) return;
            (preferences.Options, preferences.PatchedBuild) = (used, build);
            try { preferences.Save(settingsFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // The DLL itself was changed successfully.
        }
    }

    public static string Describe(Inspection found) => found.State switch
    {
        PatchState.Current => "Auto-claim is on. " + found.Options!.Describe(),
        PatchState.Outdated => "An older auto-claim patch is present and can be updated.",
        _ => "Original DLL, compatible with this patcher."
    };

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
