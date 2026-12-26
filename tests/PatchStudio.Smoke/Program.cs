using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PatchStudio;

// Supply a clean game DLL. Every write goes to a disposable installation.
internal static class Program
{
    private const string Usage = "Usage: PatchStudio.Smoke <engine|runtime|gui|all> <clean DLL> [--managed <game Managed folder>] [--legacy <DLL patched by 1.0.0>] [--previews <folder>]";
    private static readonly ClaimOptions Custom = new(7.5f, true, 0.25f, false, 3, 12_345);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("engine" or "runtime" or "gui" or "all")) { Console.Error.WriteLine(Usage); return 2; }
        string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i ? args[i + 1] : null;
        var (suite, source) = (args[0], args[1]);
        var managedSource = Option("--managed") ?? Path.GetDirectoryName(Path.GetFullPath(source))!;
        var scratch = Directory.CreateTempSubdirectory("PatchStudioTest-");
        try
        {
            var root = scratch.CreateSubdirectory(Path.Combine("Steam library [test] & files", "steamapps", "common", "BongoCat"));
            var managed = root.CreateSubdirectory(Path.Combine("BongoCat_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(root.FullName, "BongoCat.exe"), []);
            foreach (var file in Directory.EnumerateFiles(managedSource, "*.dll")) File.Copy(file, Path.Combine(managed.FullName, Path.GetFileName(file)));
            var dll = Path.Combine(managed.FullName, "Assembly-CSharp.dll");
            File.Copy(source, dll, true);
            var original = Hash(dll);

            if (suite is "engine" or "all")
            {
                Detection(scratch, root, managed, dll);
                Task.Run(() => EngineChecks(scratch.FullName, dll, Option("--legacy"))).GetAwaiter().GetResult();
                Check(Hash(dll) == original, "Engine restored the exact original bytes");
                Task.Run(() => CliChecks(scratch.FullName, root.FullName, dll)).GetAwaiter().GetResult();
                Check(Hash(dll) == original, "Command line restored the exact original bytes");
            }
            if (suite is "runtime" or "all") RuntimeChecks(dll);
            if (suite is "gui" or "all")
            {
                var settings = Path.Combine(scratch.FullName, "settings.json");
                File.WriteAllText(settings, $$"""{"GameFolder":{{System.Text.Json.JsonSerializer.Serialize(root.FullName)}},"Timing":{"Interval":6,"Normal":1,"Emote":2},"LaunchAfter":false}""");
                WindowChecks(settings, dll, Option("--previews"));
                Check(Hash(dll) == original, "GUI restored the exact original bytes");
            }
            Check(!Directory.EnumerateFiles(managed.FullName).Any(f => f.EndsWith(".tmp") || f.EndsWith(".lock")), "Staging and lock files cleaned up");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            scratch.Delete(recursive: true);
        }
    }

    private static void Detection(DirectoryInfo scratch, DirectoryInfo root, DirectoryInfo managed, string dll)
    {
        Check(GameInstall.FromFolder(managed.FullName)?.Dll == dll, "Root and Managed folder detection");
        Check(GameInstall.FromFolder(root.FullName.ToLowerInvariant())?.Root == root.FullName, "Folder names use their case on disk");
        var steamApps = scratch.CreateSubdirectory(Path.Combine("Steam", "steamapps"));
        var otherApps = root.Parent!.Parent!;
        File.WriteAllText(Path.Combine(steamApps.FullName, "libraryfolders.vdf"),
            "\"path\"\t\"" + otherApps.Parent!.FullName.Replace(@"\", @"\\") + "\"");
        File.WriteAllText(Path.Combine(otherApps.FullName, "appmanifest_3419430.acf"),
            "\"installdir\"\t\"BongoCat\"\n\"buildid\"\t\"100\"\n\"TargetBuildID\"\t\"101\"");
        var game = GameInstall.FromSteamRoots([steamApps.Parent!.FullName]);
        Check(game?.Dll == dll, "Secondary Steam library and game manifest detection");
        Check(game!.SteamBuild() is ("100", true) && !game.IsRunning, "Steam build and pending update are read from the manifest");
    }

    private static async Task EngineChecks(string scratch, string dll, string? legacy)
    {
        static Task Closed() => Task.CompletedTask;
        var hash = Hash(dll);
        var managed = Path.GetDirectoryName(dll)!;
        var clean = PatchEngine.Inspect(dll);
        Check(clean is { State: PatchState.Clean, Options: null }, "Clean input passed compatibility checks");

        var copy = Path.Combine(scratch, "patched copy (é).dll");
        File.SetAttributes(dll, FileAttributes.ReadOnly);
        try { await PatchEngine.BuildCopyAsync(dll, copy, Custom, null); }
        finally { File.SetAttributes(dll, FileAttributes.Normal); }
        Check(PatchEngine.Inspect(copy) is { State: PatchState.Current } p && p.Options == Custom && p.BuildId == clean.BuildId && Hash(dll) == hash,
            "Patched copy keeps its settings and build ID, and leaves the source alone");
        await Reject(() => PatchEngine.BuildCopyAsync(copy, dll, Custom, null));
        Check(Hash(dll) == hash, "Copies cannot overwrite the installed game");

        // Simulate a backup left behind by an earlier game build.
        File.WriteAllText(dll + ".pre-autoclaim.bak", "unrelated older backup");
        var backup = await PatchEngine.InstallAsync(dll, Custom, Closed);
        Check(backup is not null && backup == PatchEngine.FindBackup(dll, clean.BuildId) && Hash(backup) == hash &&
            File.ReadAllText(dll + ".pre-autoclaim.bak") == "unrelated older backup", "Versioned backup preserves the previous backup");
        Check(PatchEngine.ListBackups(dll, clean.BuildId) is { Count: 2 } list && list.Count(b => b.MatchesInstalled) == 1, "Old backups are told apart from the matching one");
        Check(await PatchEngine.InstallAsync(dll, ClaimOptions.Defaults, Closed) is null
            && PatchEngine.Inspect(dll).Options == ClaimOptions.Defaults && Hash(backup!) == hash, "Repatching updates settings and retains the original");
        Check(await PatchEngine.RestoreAsync(dll, Closed) == backup && Hash(dll) == hash, "Restore uses the matching backup");

        // Without a backup the injected code itself is removed.
        var folders = new[] { managed };
        var bytes = File.ReadAllBytes(dll);
        var patched = AutoClaimPatch.Apply(bytes, Custom, folders);
        var stripped = AutoClaimPatch.Remove(patched, folders);
        Check(AutoClaimPatch.Inspect(stripped).State == PatchState.Clean && Listing(stripped) == Listing(bytes), "Removal without a backup leaves Shop identical to the original");
        Check(Listing(AutoClaimPatch.Apply(patched, ClaimOptions.Defaults, folders)) == Listing(AutoClaimPatch.Apply(bytes, ClaimOptions.Defaults, folders)), "Repatching never stacks code");

        if (legacy is not null)
        {
            var old = File.ReadAllBytes(legacy);
            Check(AutoClaimPatch.Inspect(old) is { State: PatchState.Outdated, Options: not null }, "Patch from 1.0.0 is recognized with its timings");
            Check(AutoClaimPatch.Inspect(AutoClaimPatch.Apply(old, Custom, folders)).Options == Custom, "Patch from 1.0.0 can be upgraded");
            Check(AutoClaimPatch.Inspect(AutoClaimPatch.Remove(old, folders)).State == PatchState.Clean, "Patch from 1.0.0 can be removed");
        }

        // Rename the Steamworks reference to an absolute path of a DLL that exists, outside the search folders.
        var outside = Path.Combine(scratch, "outside");
        File.Copy(Path.Combine(managed, "com.rlabrecque.steamworks.net.dll"), outside + ".dll");
        using (var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(bytes)))
        {
            var reference = module.AssemblyReferences.Single(r => r.Name == "com.rlabrecque.steamworks.net");
            var constant = module.GetTypes().SelectMany(t => t.Fields).FirstOrDefault(f => f.HasConstant && f.FieldType.Scope == reference);
            if (constant is not null) // Only builds since 23 December 2026 make Cecil resolve this reference.
            {
                var crafted = RenameReference(bytes, reference.Name, outside);
                var refused = false;
                try { AutoClaimPatch.Apply(crafted, Custom, folders); }
                catch (InvalidDataException ex) { refused = ex.Message.Contains("invalid assembly reference"); }
                Check(refused, "A reference that names a path is refused");
            }
        }

        var damaged = Path.Combine(scratch, "invalid.dll");
        File.WriteAllText(damaged, "invalid input");
        await Reject(() => PatchEngine.InstallAsync(damaged, Custom, Closed));
        Check(File.ReadAllText(damaged) == "invalid input", "Unreadable input is left alone");
        await Reject(() => PatchEngine.InstallAsync(dll, Custom, () => throw new IOException("Game still running")));
        Check(Hash(dll) == hash, "Failed game shutdown leaves the destination intact");
        await Reject(() => PatchEngine.InstallAsync(dll, Custom, () => { File.AppendAllText(dll, "external update"); return Task.CompletedTask; }));
        Check(Hash(dll) != hash && File.ReadAllText(dll).EndsWith("external update"), "Concurrent update survives a pending patch");
        File.WriteAllBytes(dll, bytes);

        var held = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(700).ContinueWith(_ => held.Dispose());
        await PatchEngine.InstallAsync(dll, Custom, Closed);
        Check(PatchEngine.Inspect(dll).Options == Custom, "Waits for a DLL that Windows is still holding");
        await PatchEngine.RestoreAsync(dll, Closed);

        Check(ClaimOptions.ParsePets("12 345") == 12345 && ClaimOptions.ParsePets("1,000") == 1000 && ClaimOptions.ParsePets("-1") is null
            && ClaimOptions.ParseSeconds("NaN", 0) is null && ClaimOptions.ParseSeconds("0.1", 0.5f) is null, "Number fields reject bad input");
    }

    private static async Task CliChecks(string scratch, string root, string dll)
    {
        var settings = Path.Combine(scratch, "cli settings.json");
        async Task<(int Code, string Text)> Run(params string[] args)
        {
            var output = new StringWriter();
            return (await Cli.RunAsync(args, settings, output, output), output.ToString());
        }
        Check((await Run("status", "--game", root)).Text.Contains("Original DLL"), "Command line reports status");
        Check((await Run("patch", "--game", root, "--interval", "9", "--emote", "off", "--reserve", "500")).Code == 0 &&
            PatchEngine.Inspect(dll).Options == (ClaimOptions.Defaults with { Interval = 9, Emote = false, Reserve = 500 }), "Command line patches with custom settings");
        Check(!File.Exists(settings), "A game given with --game leaves the saved settings alone");
        Check((await Run("restore", "--game", root)).Code == 0, "Command line restores");
        new Preferences { GameFolder = root }.Save(settings);
        await Run("patch", "--reserve", "700");
        Check(Preferences.Load(settings) is { Options.Reserve: 700, PatchedBuild: not null } && PatchEngine.Inspect(dll).Options!.Reserve == 700, "Command line settings are saved for the shortcut");
        await Run("restore");
        Check(Preferences.Load(settings) is { Options.Reserve: 700, PatchedBuild: null }, "Restoring is not mistaken for a game update later");
        var link = Shortcut.Create(Path.Combine(scratch, "shortcut.lnk"));
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic saved = shell.CreateShortcut(link);
        Check((string)saved.Arguments == "play" && string.Equals((string)saved.TargetPath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase), "Desktop shortcut runs the play command");
        Check((await Run("patch", "--interval", "0")).Code == 2 && (await Run("patch", "--normal", "off", "--emote", "off")).Code == 2
            && (await Run("frobnicate")).Code == 2 && (await Run("status", "--game", scratch)).Code == 1, "Command line rejects bad input");
    }

    /// <summary>Loads the patched assembly and runs the injected methods against the game's own Shop, ShopItem and Pets code.</summary>
    private static void RuntimeChecks(string dll)
    {
        const int price = 1000;
        var folder = Path.GetDirectoryName(dll)!;
        var clean = File.ReadAllBytes(dll);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        (Func<bool> Tick, Func<bool, bool> Schedules, Action<string, object> Shop, Action<string, object> Pets) Load(ClaimOptions options)
        {
            var context = new AssemblyLoadContext("patched", isCollectible: true);
            context.Resolving += (c, name) => Path.Combine(folder, name.Name + ".dll") is var path && File.Exists(path) ? c.LoadFromStream(new MemoryStream(File.ReadAllBytes(path))) : null;
            var game = context.LoadFromStream(new MemoryStream(AutoClaimPatch.Apply(clean, options, [folder])));
            Type T(string name) => game.GetType("BongoCat." + name, true)!;
            var (shopType, itemType, petsType) = (T("Shop"), T("ShopItem"), T("Pets"));
            object shop = RuntimeHelpers.GetUninitializedObject(shopType), item = RuntimeHelpers.GetUninitializedObject(itemType), pets = RuntimeHelpers.GetUninitializedObject(petsType);
            void Set(Type type, object? target, string name, object value) => (type.GetField(name, any) ?? throw new MissingFieldException(name)).SetValue(target, value);
            Set(petsType, null, "Instance", pets);
            Set(petsType, pets, "_init", true);
            Set(itemType, item, "Price", price);
            Set(shopType, shop, "_shopItem", item);
            // Buy() reserves the price first and only then reaches Steam and Unity, which are absent here.
            bool Tick()
            {
                Set(petsType, pets, "Reserved", 0);
                try { shopType.GetMethod("AutoClaimTick", any)!.Invoke(shop, null); }
                catch (TargetInvocationException) { }
                return (int)petsType.GetField("Reserved", any)!.GetValue(pets)! == price;
            }
            // Reaching InvokeRepeating fails outside Unity, which shows that a schedule was requested.
            bool Schedules(bool emote)
            {
                Set(shopType, shop, "_isEmoteShop", emote);
                try { shopType.GetMethod("AutoClaimStart", any)!.Invoke(shop, null); return false; }
                catch (TargetInvocationException) { return true; }
            }
            return (Tick, Schedules, (name, value) => Set(shopType, shop, name, value), (name, value) => Set(petsType, pets, name, value));
        }

        var plain = Load(ClaimOptions.Defaults);
        plain.Pets("_currentGained", price);
        Check(!plain.Tick(), "Runtime: nothing is bought before a chest is ready");
        plain.Shop("ChestIsReady", true);
        Check(plain.Tick(), "Runtime: a ready, affordable chest is bought");
        plain.Shop("_openingChest", true);
        Check(!plain.Tick(), "Runtime: nothing is bought while a chest is opening");
        plain.Shop("_openingChest", false);
        plain.Pets("_currentGained", price - 1);
        Check(!plain.Tick(), "Runtime: an unaffordable chest is skipped");
        Check(plain.Schedules(false) && plain.Schedules(true), "Runtime: both chests are scheduled by default");

        var reserve = Load(ClaimOptions.Defaults with { Reserve = 500, Emote = false });
        reserve.Shop("ChestIsReady", true);
        reserve.Pets("_currentGained", price + 499);
        Check(!reserve.Tick(), "Runtime: the reserve is never spent");
        reserve.Pets("_currentGained", price + 500);
        Check(reserve.Tick(), "Runtime: a chest is bought once the reserve is covered");
        Check(reserve.Schedules(false) && !reserve.Schedules(true), "Runtime: emote chests can be turned off");
        var emoteOnly = Load(ClaimOptions.Defaults with { Normal = false });
        Check(!emoteOnly.Schedules(false) && emoteOnly.Schedules(true), "Runtime: normal chests can be turned off");
    }

    private static void WindowChecks(string settings, string dll, string? previews)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("pack://application:,,,/BongoCatPatchStudio;component/Theme.xaml")
        });
        Exception? failure = null;
        // A modal dialog left open by a failure would otherwise block forever.
        using var watchdog = new Timer(_ => { Console.Error.WriteLine("GUI checks timed out."); Environment.Exit(1); }, null, 45_000, Timeout.Infinite);
        app.Dispatcher.InvokeAsync(async () =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow(settings) { WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -16000, Top = -16000, ShowInTaskbar = false, ShowActivated = false };
                window.Show();
                T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
                string Title() => Find<TextBlock>("HeroTitle").Text;
                Task Idle() => Until(() => Find<ProgressBar>("BusyLine").Visibility != Visibility.Visible);
                async Task Preview(string filename)
                {
                    if (previews is null) return;
                    await Task.Delay(250); // Let the switch animation finish.
                    Directory.CreateDirectory(previews);
                    window.UpdateLayout();
                    var visual = (FrameworkElement)window.Content;
                    var bitmap = new RenderTargetBitmap((int)(visual.ActualWidth * 1.5), (int)(visual.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(previews, filename));
                    png.Save(file);
                }
                // Runs once the modal dialog is open. An IsCancel button only reacts to real input, so declining closes the dialog.
                void Answer(string? button) => _ = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = app.Windows.OfType<ConfirmDialog>().Single();
                    if (button is null) dialog.Close();
                    else Click(Descendants(dialog).OfType<Button>().Single(b => Equals(b.Content, button)));
                }, DispatcherPriority.Background);
                Button Tool(string key) => Descendants(Find<ItemsControl>("ToolRows")).OfType<Button>().Single(b => Equals(b.Tag, key));

                await Idle();
                var apply = Find<Button>("ApplyButton");
                Check(apply.IsEnabled && Title() == "Ready to patch", "GUI found a compatible installation");
                var interval = Find<TextBox>("IntervalBox");
                Check(interval.Text == "6", "GUI kept the timings saved by 1.0.0");
                await Preview("ready.png");
                interval.Text = "NaN";
                Find<TextBox>("ReserveBox").Text = "lots";
                Check(!apply.IsEnabled && Field.GetInvalid(interval), "GUI blocks invalid settings");
                await Preview("invalid.png");
                interval.Text = "9.5";
                Find<TextBox>("ReserveBox").Text = "25 000";
                Find<CheckBox>("EmoteSwitch").IsChecked = false;
                Find<CheckBox>("NormalSwitch").IsChecked = false;
                Check(!apply.IsEnabled, "GUI requires at least one kind of chest");
                Find<CheckBox>("NormalSwitch").IsChecked = true;
                var expected = ClaimOptions.Defaults with { Interval = 9.5f, Emote = false, Reserve = 25_000 };
                var old = dll + ".pre-autoclaim.000000000000.bak";
                File.WriteAllText(old, "backup from another build");
                Click(apply);
                await Idle();
                Check(Title() == "Auto-claim is on" && !apply.IsEnabled && PatchEngine.Inspect(dll).Options == expected, "GUI applied and verified the patch");
                await Preview("notice.png");
                Click(Find<Button>("DismissNotice"));
                // This image is the README screenshot, so it shows a typical installation in place of the test folder.
                var (folderText, buildText) = (Find<TextBlock>("FolderPath").Text, Find<TextBlock>("BuildText").Text);
                (Find<TextBlock>("FolderPath").Text, Find<TextBlock>("BuildText").Text) = (@"C:\Program Files (x86)\Steam\steamapps\common\BongoCat", "Steam build 27626659");
                await Preview("patched.png");
                (Find<TextBlock>("FolderPath").Text, Find<TextBlock>("BuildText").Text) = (folderText, buildText);

                Find<RadioButton>("ToolsNav").IsChecked = true;
                window.UpdateLayout();
                await Preview("tools.png");
                Answer(null);
                Click(Tool("cleanup"));
                await Idle();
                Check(File.Exists(old), "Declining the cleanup keeps old backups");
                Answer("Restore");
                Click(Tool("restore"));
                await Idle();
                Check(Title() == "Ready to patch" && !PatchEngine.Inspect(dll).Patched, "GUI restored the original through its confirmation dialog");
                Find<RadioButton>("ActivityNav").IsChecked = true;
                Check(Find<ItemsControl>("LogRows").Items.Count >= 3, "Activity recorded the patch and restore");
                await Preview("activity.png");

                Find<RadioButton>("PatcherNav").IsChecked = true;
                (window.Width, window.Height) = (680, 560);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Check(Grid.GetRow(Find<Border>("InstallCard")) == 1 && apply.IsVisible, "Compact layout stacks cards and keeps the primary action visible");
                await Preview("compact.png");
                var recovery = File.ReadAllBytes(dll);
                File.WriteAllText(dll, "unreadable game file");
                await Until(() => Title() == "Can't read this build");
                Check(!apply.IsEnabled, "A replaced game DLL is noticed and an incompatible one disables patching");
                File.WriteAllBytes(dll, recovery);
                Click(Find<Button>("RefreshButton"));
                await Idle();
                Check(apply.IsEnabled, "Refresh recovers after replacing an incompatible file");
                Find<CheckBox>("LaunchSwitch").IsChecked = true;

                // A clean DLL from a build other than the one patched last means that Steam updated the game.
                var updated = settings + ".updated";
                new Preferences { GameFolder = GameInstall.FromFolder(Path.GetDirectoryName(dll))!.Root, PatchedBuild = Guid.NewGuid() }.Save(updated);
                var second = new MainWindow(updated) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -16000, ShowInTaskbar = false, ShowActivated = false };
                second.Show();
                await Until(() => ((TextBlock)second.FindName("HeroTitle")).Text == "Bongo Cat was updated");
                second.Close();
                Check(true, "GUI explains when a game update removed the patch");
            }
            catch (Exception ex) { failure = ex; }
            finally { window?.Close(); app.Shutdown(); }
        });
        app.Run();
        if (failure is not null) throw new Exception("GUI workflow failed.", failure);
        var saved = Preferences.Load(settings);
        Check(saved.LaunchAfter && saved.Options is { Interval: 9.5f, Reserve: 25_000, Emote: false } && saved.PatchedBuild is null, "GUI preferences survive closing");
    }

    /// <summary>Every instruction of Shop, for comparing rewritten assemblies.</summary>
    private static string Listing(byte[] image)
    {
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(image));
        return string.Join("\n", module.GetType("BongoCat.Shop").Methods.Select(m => m.FullName + ":" +
            (m.HasBody ? string.Join(";", m.Body.Instructions.Select(i => i.ToString())) : "")));
    }

    private static byte[] RenameReference(byte[] image, string from, string to)
    {
        using var resolver = new Mono.Cecil.DefaultAssemblyResolver();
        using var steamworks = Mono.Cecil.AssemblyDefinition.ReadAssembly(to + ".dll", new Mono.Cecil.ReaderParameters { InMemory = true });
        resolver.ResolveFailure += (_, _) => steamworks;
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(new MemoryStream(image), new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver });
        module.AssemblyReferences.Single(r => r.Name == from).Name = to;
        var output = new MemoryStream();
        module.Write(output);
        return output.ToArray();
    }

    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException) { return; }
        throw new Exception("Operation unexpectedly succeeded.");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static void Click(Button button)
    {
        if (!button.IsEnabled) throw new Exception("Button is disabled: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Until(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("Timed out waiting for the UI.");
            await Task.Delay(50);
        }
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
        Console.WriteLine("PASS  " + message);
    }
}
