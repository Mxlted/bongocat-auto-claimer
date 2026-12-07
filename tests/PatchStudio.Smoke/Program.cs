using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PatchStudio;

// Supply a compatible clean game DLL. All writes go to a disposable installation.
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: PatchStudio.Smoke <clean DLL> [patched DLL from another build] [preview folder]");
            return 2;
        }
        var scratch = Directory.CreateTempSubdirectory("PatchStudioTest-");
        try
        {
            var root = scratch.CreateSubdirectory(Path.Combine("Steam library [test] & files", "steamapps", "common", "BongoCat"));
            var managed = root.CreateSubdirectory(Path.Combine("BongoCat_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(root.FullName, "BongoCat.exe"), []);
            var dll = Path.Combine(managed.FullName, "Assembly-CSharp.dll");
            File.Copy(args[0], dll);
            var original = Hash(dll);
            Check(GameInstall.FromFolder(managed.FullName)?.Dll == dll, "Root and Managed folder detection");
            var steamApps = scratch.CreateSubdirectory(Path.Combine("Steam", "steamapps"));
            var otherApps = root.Parent!.Parent!;
            File.WriteAllText(Path.Combine(steamApps.FullName, "libraryfolders.vdf"),
                "\"path\"\t\"" + otherApps.Parent!.FullName.Replace(@"\", @"\\") + "\"");
            File.WriteAllText(Path.Combine(otherApps.FullName, "appmanifest_3419430.acf"), "\"installdir\"\t\"BongoCat\"");
            Check(GameInstall.FromSteamRoots([steamApps.Parent!.FullName])?.Dll == dll, "Secondary Steam library and game manifest detection");
            Task.Run(() => EngineChecks(scratch.FullName, dll, args.ElementAtOrDefault(1))).GetAwaiter().GetResult();
            Check(Hash(dll) == original, "Engine restored the exact original bytes");
            var settings = Path.Combine(scratch.FullName, "settings.json");
            new Preferences { GameFolder = root.FullName }.Save(settings);
            RunWindowChecks(settings, dll, args.ElementAtOrDefault(2));
            Check(Hash(dll) == original, "GUI restored the exact original bytes");
            Check(!Directory.EnumerateFiles(managed.FullName).Any(f => f.EndsWith(".tmp") || f.EndsWith(".lock")), "Staging and lock files cleaned up");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { scratch.Delete(recursive: true); }
    }

    private static async Task EngineChecks(string scratch, string dll, string? otherBuild)
    {
        using var engine = new PatchEngine();
        var clean = await engine.InspectAsync(dll);
        Check(!clean.Patched, "Clean input passed compatibility checks");
        var hash = Hash(dll);
        var copy = Path.Combine(scratch, "patched copy (é).dll");
        var timing = new ClaimTiming(7.5f, 0.25f, 3);
        await engine.PatchAsync(dll, copy, timing);
        var patched = await engine.InspectAsync(copy);
        Check(patched.Verified && patched.Timing == timing && Hash(dll) == hash, "Standalone patch preserved the original and encoded fractional timings");
        var exported = Path.Combine(scratch, "exported.dll");
        await PatchEngine.ExportAsync(dll, exported);
        Check(Hash(exported) == hash, "Export matches the installed DLL");
        File.SetAttributes(exported, FileAttributes.ReadOnly);
        try { await engine.PatchAsync(exported, copy, timing); }
        finally { File.SetAttributes(exported, FileAttributes.Normal); }
        Check(Hash(exported) == hash, "Read-only source can produce a writable patched copy");
        static Task Closed() => Task.CompletedTask;
        await Reject(() => engine.InstallAsync(exported, dll, false, Closed));
        Check(Hash(dll) == hash, "Rejected an unpatched import before replacing the game DLL");
        if (otherBuild is not null)
        {
            await Reject(() => engine.InstallAsync(otherBuild, dll, false, Closed));
            Check(Hash(dll) == hash, "Rejected a patch from a different game build");
        }
        // Simulate a legacy backup left behind by a Steam update.
        File.WriteAllText(dll + ".pre-autoclaim.bak", "unrelated older backup");
        var result = await engine.InstallAsync(copy, dll, false, Closed);
        var backup = PatchEngine.FindBackup(dll, clean.BuildId);
        Check(backup is not null && backup == result.Backup && Hash(backup) == hash &&
            File.ReadAllText(dll + ".pre-autoclaim.bak") == "unrelated older backup", "Versioned backup preserves the previous backup");
        await engine.PatchAsync(dll, dll, ClaimTiming.Defaults);
        Check((await engine.InspectAsync(dll)).Timing == ClaimTiming.Defaults && Hash(backup!) == hash, "Repatching updates timing and retains the original");
        await engine.InstallAsync(backup!, dll, true, Closed);
        var damaged = Path.Combine(scratch, "invalid.dll");
        File.WriteAllText(damaged, "invalid input");
        await Reject(() => engine.PatchAsync(damaged, dll, ClaimTiming.Defaults));
        Check(Hash(dll) == hash, "Failed patch leaves the destination intact");
        await Reject(() => engine.PatchAsync(dll, dll, timing, () => throw new IOException("Game still running")));
        Check(Hash(dll) == hash, "Failed game shutdown leaves the destination intact");
        var concurrent = Path.Combine(scratch, "updated during patch.dll");
        File.Copy(dll, concurrent);
        await Reject(() => engine.PatchAsync(concurrent, concurrent, timing, () =>
        {
            File.WriteAllText(concurrent, "external update");
            return Task.CompletedTask;
        }));
        Check(File.ReadAllText(concurrent) == "external update", "Concurrent update survives a pending patch");
    }

    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
        throw new Exception("Operation unexpectedly succeeded.");
    }

    private static void RunWindowChecks(string settings, string dll, string? previews)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("pack://application:,,,/BongoCatPatchStudio;component/Theme.xaml")
        });
        Exception? failure = null;
        app.Dispatcher.InvokeAsync(async () =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow(settings) { WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -16000, Top = -16000, ShowInTaskbar = false, ShowActivated = false };
                window.Show();
                T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
                Task Idle() => Until(() => Find<ProgressBar>("BusyLine").Visibility != Visibility.Visible);
                await Idle();
                Check(Find<Button>("ApplyButton").IsEnabled && Find<TextBlock>("BadgeText").Text == "Ready to patch", "GUI found a compatible installation");
                void Preview(string filename)
                {
                    if (previews is null) return;
                    Directory.CreateDirectory(previews);
                    window.UpdateLayout();
                    var visual = (FrameworkElement)window.Content;
                    var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(previews, filename));
                    png.Save(file);
                }
                Preview("patcher.png");
                var interval = Find<TextBox>("IntervalBox");
                interval.Text = "NaN";
                Check(!Find<Button>("ApplyButton").IsEnabled, "GUI blocks invalid timing");
                interval.Text = "9.5";
                Click(Find<Button>("ApplyButton"));
                await Idle();
                Check(Find<TextBlock>("BadgeText").Text == "Patch installed" && !Find<Button>("ApplyButton").IsEnabled, "GUI applied and verified the patch");
                Check(File.Exists(PatchEngine.FindBackup(dll, (await ReadInspection(dll)).BuildId)), "GUI offers the correct recovery copy");
                Find<RadioButton>("ToolsNav").IsChecked = true;
                window.UpdateLayout();
                Preview("tools.png");
                var restore = Descendants(Find<ItemsControl>("ToolRows")).OfType<Button>().Single(b => Equals(b.Tag, "restore"));
                _ = window.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = app.Windows.OfType<RestoreDialog>().Single();
                    Click(Descendants(dialog).OfType<Button>().Single(b => Equals(b.Content, "Restore original")));
                }, DispatcherPriority.Background);
                Click(restore);
                await Idle();
                Check(Find<TextBlock>("BadgeText").Text == "Ready to patch", "GUI restored the original through its confirmation dialog");
                Find<RadioButton>("ActivityNav").IsChecked = true;
                Check(Find<ItemsControl>("LogRows").Items.Count >= 3, "Activity recorded the patch and restore");
                Preview("activity.png");
                Find<RadioButton>("PatcherNav").IsChecked = true;
                window.Width = 680;
                window.Height = 560;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Check(Grid.GetRow(Find<Border>("TimingCard")) == 1 && Find<Button>("ApplyButton").IsVisible, "Compact layout stacks cards and keeps the primary action visible");
                Preview("compact.png");
                var recovery = Path.Combine(Path.GetDirectoryName(settings)!, "recovery.dll");
                File.Copy(dll, recovery);
                File.WriteAllText(dll, "unreadable game file");
                Click(Find<Button>("RefreshButton"));
                await Idle();
                Check(!Find<Button>("ApplyButton").IsEnabled && Find<TextBlock>("BadgeText").Text == "Check installation",
                    "Incompatible game file disables installation");
                File.Copy(recovery, dll, true);
                Click(Find<Button>("RefreshButton"));
                await Idle();
                Check(Find<Button>("ApplyButton").IsEnabled, "Refresh recovers after replacing an incompatible file");
                Find<CheckBox>("LaunchSwitch").IsChecked = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { window?.Close(); app.Shutdown(); }
        });
        app.Run();
        if (failure is not null) throw new Exception("GUI workflow failed.", failure);
        var saved = Preferences.Load(settings);
        Check(saved.LaunchAfter && saved.Timing.Interval == 9.5, "GUI preferences survive closing");
    }

    private static async Task<Inspection> ReadInspection(string dll)
    {
        using var engine = new PatchEngine();
        return await engine.InspectAsync(dll);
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
        var end = DateTime.UtcNow.AddSeconds(35);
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
