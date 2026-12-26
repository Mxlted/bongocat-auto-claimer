using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace PatchStudio;

public partial class MainWindow : Window
{
    private readonly string settingsFile;
    private readonly string? startupProblem;
    private readonly Preferences preferences;
    private readonly ObservableCollection<ActivityEntry> activity = [];
    private readonly DispatcherTimer watchTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private GameInstall? game;
    private Inspection? inspection;
    private IReadOnlyList<BackupFile> backups = [];
    private (string Build, bool UpdatePending)? steam;
    private (DateTime, long)? stamp, pendingStamp;
    private bool ready, busy, fillingFields, closeWhenDone, running;
    private string phase = "";

    private sealed record ActivityEntry(string Time, string Title, string Detail, Geometry Icon, Brush Color);
    private sealed record Tool(string Key, string Title, string Detail, string Label, Geometry Icon, bool Enabled, Thickness Divider);

    private string? Backup => backups.FirstOrDefault(file => file.MatchesInstalled)?.Path;
    private BackupFile[] OldBackups => backups.Where(file => !file.MatchesInstalled).ToArray();
    private bool UpdatedBySteam => inspection is { State: PatchState.Clean } && preferences.PatchedBuild is { } build && build != inspection.BuildId;

    internal MainWindow(string settingsFile, string? startupProblem = null)
    {
        this.settingsFile = settingsFile;
        this.startupProblem = startupProblem;
        preferences = Preferences.Load(settingsFile);
        InitializeComponent();
        SourceInitialized += (_, _) => TintCaption(this);
        var workArea = SystemParameters.WorkArea;
        Height = Math.Clamp(workArea.Height, MinHeight, Height);
        Width = Math.Clamp(workArea.Width, MinWidth, Width);
        LogRows.ItemsSource = activity;
        PatcherNav.IsChecked = true;
        FillOptions(preferences.Options);
        LaunchSwitch.IsChecked = preferences.LaunchAfter;
        watchTimer.Tick += WatchTick;
        noticeTimer.Tick += (_, _) => HideNotice();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    private static void TintCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        int dark = 1, caption = 0x2E290F; // Canvas, as BGR
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        ready = true;
        LayoutCards();
        await RunAsync("Checking installation", async () =>
        {
            game = await Task.Run(() => GameInstall.Detect(preferences.GameFolder));
            await InspectGameAsync(adoptOptions: true);
        }, quiet: true);
        if (startupProblem is not null)
        {
            AddEntry("Could not start the game from the shortcut", startupProblem, "Error");
            ShowNotice(startupProblem, "Error");
        }
        watchTimer.Start();
    }

    private async Task InspectGameAsync(bool adoptOptions, bool log = true)
    {
        inspection = null;
        backups = [];
        steam = null;
        stamp = null;
        if (game is not { } target)
        {
            if (log) AddEntry("Bongo Cat was not found", "Choose its folder on the Patcher page.", "Info");
            return;
        }
        stamp = Stamp(target.Dll);
        steam = target.SteamBuild();
        running = target.IsRunning;
        (inspection, backups) = await Task.Run(() =>
        {
            var found = PatchEngine.Inspect(target.Dll);
            return (found, PatchEngine.ListBackups(target.Dll, found.BuildId));
        });
        if (adoptOptions && inspection.Options is { } installed) FillOptions(installed);
        if (log) AddEntry(UpdatedBySteam ? "Bongo Cat was updated" : "Installation checked", Cli.Describe(inspection) + Environment.NewLine + target.Dll, "Check");
    }

    private static (DateTime, long)? Stamp(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
    }

    /// <summary>Notices when the game starts or stops, and when Steam replaces the DLL.</summary>
    private async void WatchTick(object? sender, EventArgs e)
    {
        if (busy || game is not { } target) return;
        var (isRunning, now) = await Task.Run(() => (target.IsRunning, Stamp(target.Dll)));
        if (busy || game != target) return;
        if (isRunning != running)
        {
            running = isRunning;
            UpdateControls();
        }
        // Wait until the file is unchanged for a whole tick, so a download in progress is not read.
        var settled = now is not null && now != stamp && now == pendingStamp;
        pendingStamp = now;
        if (!settled) return;
        await RunAsync("Checking updated game files", async () =>
        {
            stamp = now;
            await InspectGameAsync(adoptOptions: false);
            ShowNotice(UpdatedBySteam ? "Steam updated Bongo Cat. Apply the patch again to keep auto-claim." : "The game DLL changed and was checked again.", "Info");
        }, quiet: true);
    }

    private async Task RunAsync(string title, Func<Task> work, bool quiet = false)
    {
        if (busy) return;
        busy = true;
        phase = title;
        if (!quiet) HideNotice();
        UpdateControls();
        try { await work(); }
        catch (Exception ex)
        {
            var message = Cli.Explain(ex);
            AddEntry(title + " failed", message, "Error");
            ShowNotice(message, "Error");
        }
        finally
        {
            busy = false;
            UpdateControls();
            if (closeWhenDone) Close();
        }
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string page } || PatcherPage is null) return;
        PatcherPage.Visibility = page == "patcher" ? Visibility.Visible : Visibility.Collapsed;
        ToolsPage.Visibility = page == "tools" ? Visibility.Visible : Visibility.Collapsed;
        ActivityPage.Visibility = page == "activity" ? Visibility.Visible : Visibility.Collapsed;
        ActionBar.Visibility = PatcherPage.Visibility;
        PageScroll.ScrollToTop();
    }

    private void WindowResized(object sender, SizeChangedEventArgs e) => LayoutCards();

    private void LayoutCards()
    {
        if (Cards is null) return;
        var stacked = ActualWidth < 860;
        Grid.SetColumnSpan(ClaimCard, stacked ? 3 : 1);
        Grid.SetRow(InstallCard, stacked ? 1 : 0);
        Grid.SetColumn(InstallCard, stacked ? 0 : 2);
        Grid.SetColumnSpan(InstallCard, stacked ? 3 : 1);
        InstallCard.Margin = new Thickness(0, stacked ? 14 : 0, 0, 0);
        HeroTitle.FontSize = stacked ? 31 : 40;
    }

    private void FillOptions(ClaimOptions options)
    {
        fillingFields = true;
        static string Number(float value) => value.ToString("G", CultureInfo.CurrentCulture);
        NormalSwitch.IsChecked = options.Normal;
        EmoteSwitch.IsChecked = options.Emote;
        IntervalBox.Text = Number(options.Interval);
        NormalBox.Text = Number(options.NormalDelay);
        EmoteBox.Text = Number(options.EmoteDelay);
        ReserveBox.Text = options.Reserve.ToString("#,0", CultureInfo.CurrentCulture);
        fillingFields = false;
    }

    /// <summary>Returns the entered options, or null and the reason they cannot be used.</summary>
    private (ClaimOptions? Options, string? Problem) ReadOptions()
    {
        var problems = new List<string>();
        T Read<T>(TextBox box, Func<string, T?> parse, string problem) where T : struct
        {
            var value = parse(box.Text);
            Field.SetInvalid(box, value is null);
            if (value is null && !problems.Contains(problem)) problems.Add(problem);
            return value ?? default;
        }
        const string delay = "First checks must be between 0 and 3600 seconds.";
        var options = new ClaimOptions(
            Read(IntervalBox, text => ClaimOptions.ParseSeconds(text, ClaimOptions.MinInterval), $"Check every {ClaimOptions.MinInterval} to {ClaimOptions.MaxSeconds} seconds."),
            NormalSwitch.IsChecked == true, Read(NormalBox, text => ClaimOptions.ParseSeconds(text, 0), delay),
            EmoteSwitch.IsChecked == true, Read(EmoteBox, text => ClaimOptions.ParseSeconds(text, 0), delay),
            Read(ReserveBox, ClaimOptions.ParsePets, "The reserve must be a whole number, up to 1 billion pets."));
        if (!options.Normal && !options.Emote) problems.Add("Turn on at least one kind of chest. To stop claiming entirely, use Restore on the Tools page.");
        return problems.Count == 0 ? (options, null) : (null, string.Join(" ", problems));
    }

    private void OptionChanged(object sender, RoutedEventArgs e)
    {
        if (ready && !fillingFields) UpdateControls();
    }

    private void LaunchChanged(object sender, RoutedEventArgs e) => preferences.LaunchAfter = LaunchSwitch.IsChecked == true;

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        FillOptions(ClaimOptions.Defaults);
        UpdateControls();
    }

    private void UpdateControls()
    {
        var (options, problem) = ReadOptions();
        var upToDate = inspection?.State == PatchState.Current && inspection.Options == options;

        (HeroTitle.Text, HeroDetail.Text) =
            busy ? (phase, "This usually takes a moment.") :
            game is null ? ("Find Bongo Cat", "It was not in your Steam libraries. Choose the folder that contains BongoCat.exe.") :
            inspection is null ? ("Can't read this build", "The game files are damaged or this version isn't supported. See Activity for the reason.") :
            inspection.State == PatchState.Current ? ("Auto-claim is on", inspection.Options!.Describe()) :
            inspection.State == PatchState.Outdated ? ("Patch update ready", "Auto-claim is installed from an older version of Patch Studio. Update it to use the new settings.") :
            UpdatedBySteam ? ("Bongo Cat was updated", "The update removed auto-claim. Apply the patch again to turn it back on.") :
            ("Ready to patch", "Claim chests automatically while Bongo Cat runs. Your original DLL is backed up first.");
        HeroTitle.Foreground = BrushFor(!busy && inspection?.State == PatchState.Current ? "Mint" : "Ink");

        LaunchButton.IsEnabled = !busy && game is not null;
        LaunchLabel.Text = running ? "Restart game" : "Launch game";
        RunningDot.Fill = BrushFor(running ? "Mint" : "Quiet");
        RunningText.Text = running ? "Running" : "Not running";
        RunningDot.Visibility = RunningText.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;

        FolderPath.Text = game?.Root ?? "Not selected";
        BuildText.Text = steam is { } build ? "Steam build " + build.Build + (build.UpdatePending ? ". An update is waiting in Steam, so patch after it installs." : "") : "Unknown";
        BuildText.Foreground = BrushFor(steam?.UpdatePending == true ? "Amber" : "Muted");
        BackupText.Text = inspection is null ? "Unknown" : Backup is not null ? "Backed up" :
            inspection.Patched ? "No backup, but the patch can still be removed" : "Will be backed up when you patch";
        BackupText.ToolTip = Backup;
        BrowseButton.Content = game is null ? "Choose folder" : "Change folder";

        OptionsHint.Text = problem;
        OptionsHint.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        ApplyLabel.Text = busy ? "Working…" : game is null ? "Choose folder" : upToDate ? "Up to date" :
            inspection?.Patched == true ? "Update patch" : "Apply patch";
        ApplyArrow.Visibility = busy || upToDate ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(ApplyButton, ApplyLabel.Text);
        ApplyButton.IsEnabled = !busy && (game is null || (inspection is not null && options is not null && !upToDate));

        ClaimCard.IsEnabled = RefreshButton.IsEnabled = BrowseButton.IsEnabled = LaunchSwitch.IsEnabled = !busy;
        OpenFolderButton.IsEnabled = game is not null;
        NormalBox.IsEnabled = NormalSwitch.IsChecked == true;
        EmoteBox.IsEnabled = EmoteSwitch.IsChecked == true;
        ResetButton.IsEnabled = options != ClaimOptions.Defaults;
        BusyLine.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LoadTools(options is not null);
    }

    private Brush BrushFor(string key) => (Brush)FindResource(key);
    private Geometry IconFor(string key) => (Geometry)FindResource("I." + key);

    private void LoadTools(bool validOptions)
    {
        var old = OldBackups;
        Tool Row(string key, string title, string detail, string label, string icon, bool enabled, bool last = false)
            => new(key, title, detail, label, IconFor(icon), !busy && enabled, new Thickness(0, 0, 0, last ? 0 : 1));
        ToolRows.ItemsSource = new[] {
            Row("shortcut", "Desktop shortcut", "Starts Bongo Cat and patches it first whenever an update has removed auto-claim. Keep Patch Studio in its current folder.",
                "Create", "Link", true),
            Row("restore", "Restore original", inspection?.Patched != true ? "The installed DLL is already the original." :
                Backup is null ? "Removes the injected code from the installed DLL." : "Puts back " + Path.GetFileName(Backup) + ".", "Restore", "Restore", inspection?.Patched == true),
            Row("cleanup", "Old backups", old.Length == 0 ? "No backups from earlier game builds." :
                $"{old.Length} from earlier game builds, {FileSize(old.Sum(file => file.Size))}. Moves them to the Recycle Bin.", "Clean up", "Archive", old.Length > 0),
            Row("verify", "Verify game files", "Asks Steam to download fresh game files. This also removes the patch.", "Open Steam", "Shield", game is not null),
            Row("check", "Check a DLL", "Shows whether any copy of Assembly-CSharp.dll is patched and with which settings.", "Choose file", "Info", true),
            Row("build", "Build a patched copy", validOptions ? "Patches a separate DLL with the settings from the Patcher page." :
                "Fix the settings on the Patcher page first.", "Choose file", "Build", validOptions, true)
        };
    }

    private static string FileSize(long bytes) => bytes < 1 << 20 ? $"{Math.Max(1, bytes / 1024)} KB" : $"{bytes / 1048576.0:0.0} MB";

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private Task RefreshAsync() => RunAsync("Checking installation", async () =>
    {
        game = game is null ? await Task.Run(() => GameInstall.Detect(preferences.GameFolder)) : GameInstall.FromFolder(game.Root);
        await InspectGameAsync(adoptOptions: false);
        if (game is not null) ShowNotice("Installation checked.", "Check");
    });

    private async void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5 || busy) return;
        e.Handled = true;
        await RefreshAsync();
    }

    private async void BrowseClick(object sender, RoutedEventArgs e) => await BrowseAsync();

    private async Task BrowseAsync()
    {
        var picker = new OpenFolderDialog { Title = "Choose the Bongo Cat folder", InitialDirectory = game?.Root ?? "", Multiselect = false };
        if (picker.ShowDialog(this) == true) await SelectFolderAsync(picker.FolderName);
    }

    private async Task SelectFolderAsync(string folder)
    {
        if (GameInstall.FromFolder(folder) is not { } selected)
        {
            const string message = "That folder does not contain Bongo Cat. Choose the one with BongoCat.exe in it.";
            AddEntry("Folder not used", folder + Environment.NewLine + message, "Error");
            ShowNotice(message, "Error");
            return;
        }
        await RunAsync("Checking game folder", async () =>
        {
            game = selected;
            preferences.GameFolder = game.Root;
            await InspectGameAsync(adoptOptions: true);
            ShowNotice("Game folder selected.", "Check");
        });
    }

    private void FileDragged(object sender, DragEventArgs e)
    {
        e.Effects = !busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileDropped(object sender, DragEventArgs e)
    {
        if (busy || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (Directory.Exists(files[0])) await SelectFolderAsync(files[0]);
        else await CheckDllAsync(files[0]);
    }

    private void OpenFolderClick(object sender, RoutedEventArgs e) => Try("Opening the folder", () => game?.OpenFolder());

    private async void LaunchClick(object sender, RoutedEventArgs e)
    {
        if (game is not { } target) return;
        await RunAsync(running ? "Restarting Bongo Cat" : "Starting Bongo Cat", async () =>
        {
            await Task.Run(() => target.CloseAsync(ConfirmForceAsync));
            target.Launch();
            AddEntry("Bongo Cat started", target.Exe, "Check");
        });
    }

    private async void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (game is null) { await BrowseAsync(); return; }
        if (ReadOptions().Options is not { } options || inspection is null) return;
        await ChangeGameAsync("Applying patch", async target =>
        {
            var backup = await PatchEngine.InstallAsync(target.Dll, options, () => target.CloseAsync(ConfirmForceAsync));
            return ("Auto-claim patch applied", options.Describe() + (backup is null ? "" : Environment.NewLine + "Original DLL backed up to " + backup));
        }, patched: true);
    }

    private Task RestoreAsync() => ChangeGameAsync("Restoring original", async target =>
    {
        var backup = await PatchEngine.RestoreAsync(target.Dll, () => target.CloseAsync(ConfirmForceAsync));
        return ("Original restored", backup ?? "The injected code was removed. No backup was available for this build.");
    }, patched: false);

    /// <summary>Runs a change to the installed DLL, then reopens the game if it was running or the user asked for it.</summary>
    private async Task ChangeGameAsync(string title, Func<GameInstall, Task<(string Title, string Detail)>> change, bool patched)
    {
        if (game is not { } target) return;
        await RunAsync(title, async () =>
        {
            var reopen = await Task.Run(() => target.IsRunning) || (patched && preferences.LaunchAfter);
            var result = await Task.Run(() => change(target));
            AddEntry(result.Title, result.Detail, "Check");
            await InspectGameAsync(adoptOptions: patched, log: false);
            preferences.PatchedBuild = patched ? inspection?.BuildId : null;
            SavePreferences();
            ShowNotice(result.Title + ".", "Check");
            if (reopen)
            {
                try { target.Launch(); }
                catch (Win32Exception ex) { ShowNotice(result.Title + ", but Bongo Cat could not start. " + ex.Message, "Error"); }
            }
        });
    }

    private async Task<bool> ConfirmForceAsync() => await Dispatcher.InvokeAsync(() => Confirm("Bongo Cat is still open",
        "It didn't close when asked. Ending it now can lose pets from up to the last minute.", null, "End game"));

    private async void ToolClick(object sender, RoutedEventArgs e)
    {
        switch ((string)((Button)sender).Tag)
        {
            case "shortcut":
                Try("Creating the shortcut", () => Complete("Desktop shortcut created", Shortcut.CreateOnDesktop()));
                break;
            case "restore":
                if (Confirm("Restore the original DLL?", "Auto-claim will be turned off. A running game closes first and reopens afterwards.",
                    Backup, "Restore")) await RestoreAsync();
                break;
            case "cleanup":
                await CleanUpAsync();
                break;
            case "verify":
                Try("Opening Steam", GameInstall.VerifyWithSteam);
                break;
            case "check":
                if (PickDll("Check a game DLL") is { } file) await CheckDllAsync(file);
                break;
            case "build":
                await BuildCopyAsync();
                break;
        }
    }

    private async Task CleanUpAsync()
    {
        var old = OldBackups;
        if (old.Length == 0 || !Confirm("Clean up old backups?", "These belong to earlier game builds or are unreadable, so they can't restore the installed one. They go to the Recycle Bin.",
            string.Join(Environment.NewLine, old.Select(file => Path.GetFileName(file.Path))), "Move to Recycle Bin")) return;
        await RunAsync("Cleaning up backups", async () =>
        {
            await Task.Run(() =>
            {
                foreach (var file in old) FileSystem.DeleteFile(file.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            });
            await InspectGameAsync(adoptOptions: false, log: false);
            Complete($"{old.Length} old backup{(old.Length == 1 ? "" : "s")} moved to the Recycle Bin", string.Join(Environment.NewLine, old.Select(file => file.Path)));
        });
    }

    private Task CheckDllAsync(string file) => RunAsync("Checking DLL", async () =>
    {
        var summary = Cli.Describe(await Task.Run(() => PatchEngine.Inspect(file)));
        AddEntry("DLL checked", summary + Environment.NewLine + file, "Check");
        ShowNotice(Path.GetFileName(file) + ": " + summary, "Check", stay: true);
    });

    private async Task BuildCopyAsync()
    {
        if (ReadOptions().Options is not { } options || PickDll("Choose a game DLL to patch") is not { } source) return;
        var dialog = new SaveFileDialog { Title = "Save the patched copy", Filter = "Game assemblies (*.dll)|*.dll", DefaultExt = ".dll",
            FileName = "Assembly-CSharp.patched.dll", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (dialog.ShowDialog(this) != true) return;
        var managed = game?.Managed;
        await RunAsync("Building patched copy", async () =>
        {
            await Task.Run(() => PatchEngine.BuildCopyAsync(source, dialog.FileName, options, managed));
            Complete("Patched copy saved", dialog.FileName);
        });
    }

    private string? PickDll(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "Game assemblies and backups (*.dll;*.bak)|*.dll;*.bak", CheckFileExists = true,
            InitialDirectory = game?.Managed ?? "" };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool Confirm(string heading, string message, string? detail, string confirm)
    {
        var dialog = new ConfirmDialog(heading, message, detail, confirm) { Owner = this };
        dialog.SourceInitialized += (_, _) => TintCaption(dialog);
        return dialog.ShowDialog() == true;
    }

    private void Try(string title, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            AddEntry(title + " failed", Cli.Explain(ex), "Error");
            ShowNotice(Cli.Explain(ex), "Error");
        }
    }

    private void Complete(string title, string detail) { AddEntry(title, detail, "Check"); ShowNotice(title + ".", "Check"); }

    private void AddEntry(string title, string detail, string kind)
    {
        activity.Insert(0, new(DateTime.Now.ToString("T", CultureInfo.CurrentCulture), title, detail,
            IconFor(kind == "Check" ? "Check" : "Info"), BrushFor(kind == "Error" ? "Error" : kind == "Check" ? "Mint" : "Quiet")));
        EmptyActivity.Visibility = Visibility.Collapsed;
    }

    /// <summary>Confirmations disappear on their own. Errors stay until dismissed.</summary>
    private void ShowNotice(string message, string kind, bool stay = false)
    {
        NoticeIcon.Data = IconFor(kind == "Check" ? "Check" : "Info");
        NoticeIcon.Stroke = BrushFor(kind == "Error" ? "Error" : "Mint");
        Notice.Background = new SolidColorBrush(kind == "Error" ? Color.FromRgb(92, 50, 43) : Color.FromRgb(31, 79, 76));
        NoticeText.Text = message;
        NoticeText.ToolTip = message;
        Notice.Visibility = Visibility.Visible;
        noticeTimer.Stop();
        if (kind == "Check" && !stay) noticeTimer.Start();
    }

    private void HideNotice()
    {
        noticeTimer.Stop();
        Notice.Visibility = Visibility.Collapsed;
    }

    private void DismissClick(object sender, RoutedEventArgs e) => HideNotice();

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (activity.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, activity.Reverse().Select(entry => $"{entry.Time}  {entry.Title}  {entry.Detail}")));
            ShowNotice("Activity log copied.", "Check");
        }
        catch (ExternalException) { ShowNotice("The clipboard is busy. Try copying again.", "Error"); }
    }

    private void SavePreferences()
    {
        preferences.Options = ReadOptions().Options ?? preferences.Options;
        try { preferences.Save(settingsFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddEntry("Preferences were not saved", ex.Message, "Error");
        }
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            closeWhenDone = true;
            ShowNotice("Finishing the current operation before closing.", "Info");
            return;
        }
        SavePreferences();
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        watchTimer.Stop();
        noticeTimer.Stop();
    }
}
