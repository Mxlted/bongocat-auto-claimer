using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace PatchStudio;

public partial class MainWindow : Window
{
    private readonly string settingsFile;
    private readonly Preferences preferences;
    private readonly ObservableCollection<ActivityEntry> activity = [];
    private PatchEngine? engine;
    private GameInstall? game;
    private Inspection? inspection;
    private string? backup;
    private bool ready, busy, fillingFields, closeWhenDone, preferencesChanged;
    private string phase = "";
    private PatchEngine Engine => engine ??= new PatchEngine();

    private sealed record ActivityEntry(string Time, string Title, string Detail, Geometry Icon, Brush Color);
    private sealed record FileTool(string Key, string Title, string Detail, string Label, Geometry Icon, bool Enabled, Thickness Divider);

    public MainWindow() : this(Preferences.FilePath) { }

    internal MainWindow(string settingsFile)
    {
        this.settingsFile = settingsFile;
        preferences = Preferences.Load(settingsFile);
        InitializeComponent();
        SourceInitialized += (_, _) => TintCaption(this);
        var workArea = SystemParameters.WorkArea;
        Height = Math.Clamp(workArea.Height, MinHeight, Height);
        Width = Math.Clamp(workArea.Width, MinWidth, Width);
        LogRows.ItemsSource = activity;
        PatcherNav.IsChecked = true;
        FillTiming(preferences.Timing);
        LaunchSwitch.IsChecked = preferences.LaunchAfter;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    private static void TintCaption(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        int dark = 1, caption = 0x231E14;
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
            await InspectSelectionAsync(true);
        }, showProgress: false);
    }

    private async Task InspectSelectionAsync(bool adoptTiming, bool log = true)
    {
        inspection = null;
        backup = null;
        if (game is null)
        {
            if (log) AddEntry("Choose a game folder", "Steam detection could not find Bongo Cat. Browse to its installation folder.", "Info");
            return;
        }
        var dll = game.Dll;
        var found = await Engine.InspectAsync(dll);
        inspection = found;
        backup = await Task.Run(() => PatchEngine.FindBackup(dll, found.BuildId));
        if (adoptTiming && found.Timing?.IsValid == true) FillTiming(found.Timing);
        if (log)
        {
            string state = found.Verified ? "Verified auto-claim patch" : found.Patched ? "Recognized patch available to update" : "Compatible original DLL";
            AddEntry(state, dll, "Check");
        }
    }

    private async Task RunAsync(string title, Func<Task> work, bool showProgress = true)
    {
        if (busy) return;
        busy = true;
        phase = title;
        if (showProgress) ShowNotice(title + "…", "Info");
        UpdateControls();
        try { await work(); }
        catch (Exception ex)
        {
            string message = ex is UnauthorizedAccessException
                ? "Windows denied access to the selected file. Check the folder permissions or reopen Patch Studio as administrator."
                : ex.Message;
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
        var stacked = ActualWidth < 808;
        Grid.SetColumnSpan(InstallCard, stacked ? 3 : 1);
        Grid.SetRow(TimingCard, stacked ? 1 : 0);
        Grid.SetColumn(TimingCard, stacked ? 0 : 2);
        Grid.SetColumnSpan(TimingCard, stacked ? 3 : 1);
        TimingCard.Margin = stacked ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        HeroTitle.FontSize = stacked ? 34 : 43;
    }

    private void FillTiming(ClaimTiming values)
    {
        fillingFields = true;
        IntervalBox.Text = values.Interval.ToString("G", CultureInfo.CurrentCulture);
        NormalBox.Text = values.Normal.ToString("G", CultureInfo.CurrentCulture);
        EmoteBox.Text = values.Emote.ToString("G", CultureInfo.CurrentCulture);
        fillingFields = false;
    }

    private ClaimTiming? ReadTiming()
    {
        bool valid = true;
        float Read(TextBox box)
        {
            try { var value = ClaimTiming.ReadSeconds(box.Text); box.Tag = null; return value; }
            catch (FormatException) { valid = false; box.Tag = "invalid"; return 0; }
        }
        var timing = new ClaimTiming(Read(IntervalBox), Read(NormalBox), Read(EmoteBox));
        return valid ? timing : null;
    }

    private void TimingChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || fillingFields) return;
        preferencesChanged = true;
        UpdateControls();
    }

    private void LaunchChanged(object sender, RoutedEventArgs e)
    {
        preferences.LaunchAfter = LaunchSwitch.IsChecked == true;
        if (ready)
        {
            preferencesChanged = true;
            UpdateControls();
        }
    }

    private void ResetClick(object sender, RoutedEventArgs e)
    {
        preferencesChanged = true;
        FillTiming(ClaimTiming.Defaults);
        UpdateControls();
    }

    private void UpdateControls()
    {
        var timing = ReadTiming();
        var upToDate = inspection?.Verified == true && inspection.Timing == timing;
        var state = busy ? phase : game is null ? "Setup needed" : inspection is null ? "Check installation" :
            inspection.Verified ? "Patch installed" : inspection.Patched ? "Update available" : "Ready to patch";
        var attention = !busy && (game is null || inspection is null || inspection is { Patched: true, Verified: false });
        var accent = BrushFor(attention ? "Amber" : "Mint");
        BadgeText.Text = state;
        BadgeText.Foreground = BadgeDot.Fill = accent;
        Badge.Background = new SolidColorBrush(attention ? Color.FromRgb(62, 55, 42) : Color.FromRgb(35, 62, 57));
        FolderLabel.Text = game is null ? "Select Bongo Cat" : "Game folder";
        FolderPath.Text = game?.Root ?? "Choose the BongoCat folder in your Steam library.";
        FolderPath.ToolTip = game?.Dll;
        BrowseLabel.Text = game is null ? "Choose folder" : "Change folder";
        BackupText.Text = backup is not null ? "Original backup available for this build" :
            inspection?.Patched == true ? "No matching original backup found" :
            inspection is null ? "Backups are kept beside the game DLL." : "Original DLL will be backed up on apply.";
        BackupText.ToolTip = backup;
        TimingHint.Text = timing is null ? "Enter a finite number above zero in each field." : "Delays apply to the first check for each chest.";
        TimingHint.Foreground = BrushFor(timing is null ? "Error" : "Muted");
        ApplyLabel.Text = busy ? "Working…" : game is null ? "Choose folder" : upToDate ? "Up to date" :
            inspection?.Patched == true ? "Update patch" : "Apply patch";
        AutomationProperties.SetName(ApplyButton, ApplyLabel.Text);
        ApplyButton.IsEnabled = !busy && (game is null || (inspection is not null && timing is not null && !upToDate));
        ApplyButton.ToolTip = upToDate ? "The installed patch already uses these timings." : null;
        RefreshButton.IsEnabled = BrowseButton.IsEnabled = LaunchSwitch.IsEnabled = !busy;
        IntervalBox.IsEnabled = NormalBox.IsEnabled = EmoteBox.IsEnabled = !busy;
        ResetButton.IsEnabled = !busy && timing != ClaimTiming.Defaults;
        BusyLine.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LoadToolRows(timing is not null);
    }

    private Brush BrushFor(string key) => (Brush)FindResource(key);
    private Geometry IconFor(string key) => (Geometry)FindResource("I." + key);

    private void LoadToolRows(bool validTiming)
    {
        var compatible = inspection is not null;
        FileTool Row(string key, string title, string detail, string label, string icon, bool enabled, bool last = false)
            => new(key, title, detail, label, IconFor(icon), !busy && enabled, new Thickness(0, 0, 0, last ? 0 : 1));
        ToolRows.ItemsSource = new[] {
            Row("check", "Check a DLL", "Inspect compatibility and read any installed claim timings.", "Check file", "Shield", true),
            Row("build", "Build a patched copy", validTiming ? "Choose a source DLL and use the timings set in Patcher." :
                "Fix the timing fields in Patcher to build a copy.", "Build copy", "Build", validTiming),
            Row("export", "Export installed DLL", "Save a copy of the DLL from the selected game folder.", "Export", "Export", game is not null),
            Row("install", "Install patched DLL", preferences.LaunchAfter ? "Install a verified patch from this build, then launch the game." :
                "Install a verified patch from the same game build.", "Install file", "Install", compatible),
            Row("restore", "Restore original DLL", backup is null ? "Requires an original backup from this game build." :
                Path.GetFileName(backup), "Restore", "Restore", inspection?.Patched == true && backup is not null),
            Row("launch", "Relaunch Bongo Cat", "Start the selected game, restarting it if it is already open.", "Relaunch", "Play", game is not null, true)
        };
    }

    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        await RunAsync("Refreshing installation", async () =>
        {
            game = game is null ? await Task.Run(() => GameInstall.Detect(preferences.GameFolder)) : GameInstall.FromFolder(game.Root);
            await InspectSelectionAsync(false);
            ShowNotice(game is null ? "Choose a game folder to continue." : "Installation checked.", game is null ? "Info" : "Check");
        });
    }

    private async void BrowseClick(object sender, RoutedEventArgs e) => await BrowseAsync();

    private async Task BrowseAsync()
    {
        var picker = new OpenFolderDialog { Title = "Choose the Bongo Cat game folder", InitialDirectory = game?.Root ?? "", Multiselect = false };
        if (picker.ShowDialog(this) != true) return;
        var selected = GameInstall.FromFolder(picker.FolderName);
        if (selected is null)
        {
            const string message = "Choose the folder containing BongoCat.exe and BongoCat_Data, or its Managed folder.";
            ShowNotice(message, "Error");
            AddEntry("Game folder could not be selected", picker.FolderName + Environment.NewLine + message, "Error");
            return;
        }
        await RunAsync("Checking game folder", async () =>
        {
            game = selected;
            preferences.GameFolder = game.Root;
            preferencesChanged = true;
            await InspectSelectionAsync(true);
            ShowNotice("Game folder selected.", "Check");
        });
    }

    private async void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (game is null) { await BrowseAsync(); return; }
        if (ReadTiming() is not { } timing || inspection is null) return;
        var target = game;
        await RunAsync("Applying patch", async () =>
        {
            var result = await Task.Run(() => Engine.PatchAsync(target.Dll, target.Dll, timing, target.CloseForWriteAsync));
            AddEntry("Auto-claim patch applied", $"Checks every {timing.Interval} s. Normal delay {timing.Normal} s, emote delay {timing.Emote} s.", "Check");
            if (result.Backup is not null) AddEntry("Original DLL backed up", result.Backup, "Check");
            await RefreshAfterWriteAsync("Patch applied and verified.");
            if (preferences.LaunchAfter) LaunchGame(target);
        });
    }

    private async Task RefreshAfterWriteAsync(string success)
    {
        try { await InspectSelectionAsync(true, false); ShowNotice(success, "Check"); }
        catch (Exception ex)
        {
            AddEntry("Post-installation check failed", ex.Message, "Error");
            ShowNotice(success + " The installation could not be rechecked. See Activity.", "Error");
        }
    }

    private void LaunchGame(GameInstall target)
    {
        try { target.Launch(); AddEntry("Game launch requested", target.Exe, "Check"); }
        catch (Exception ex)
        {
            AddEntry("Game launch failed", ex.Message, "Error");
            ShowNotice("The file operation finished. Bongo Cat could not launch. " + ex.Message, "Error");
        }
    }

    private async void ToolClick(object sender, RoutedEventArgs e)
    {
        var key = (string)((Button)sender).Tag;
        var target = game;
        if (key == "check")
        {
            var source = PickDll("Check a game DLL");
            if (source is null) return;
            await RunAsync("Checking DLL", async () =>
            {
                var report = await Engine.InspectAsync(source);
                var state = report.Verified ? "Verified auto-claim patch" : report.Patched ? "Recognized patch available to update" : "Compatible original DLL";
                var summary = report.Timing is { } t ? $"{state}. Checks every {t.Interval} s, with normal and emote delays of {t.Normal} s and {t.Emote} s." : state + ".";
                AddEntry(state, source + Environment.NewLine + summary, "Check");
                ShowNotice(summary, "Check");
            });
            return;
        }
        if (key == "build")
        {
            if (ReadTiming() is not { } timing) return;
            var source = PickDll("Choose a source game DLL");
            if (source is null) return;
            var output = SaveDll("Save the patched DLL", "Assembly-CSharp.patched.dll");
            if (output is null) return;
            await RunAsync("Building patched copy", async () =>
            {
                PatchEngine.CheckExportDestination(output);
                var result = await Task.Run(() => Engine.PatchAsync(source, output, timing));
                if (result.Backup is not null) AddEntry("Original DLL backed up", result.Backup, "Check");
                Complete("Patched DLL saved and verified", output);
            });
            return;
        }
        if (target is null) return;
        switch (key)
        {
            case "export":
                var output = SaveDll("Export the installed DLL", "Assembly-CSharp.dll");
                if (output is null) return;
                await RunAsync("Exporting installed DLL", async () =>
                {
                    PatchEngine.CheckExportDestination(output);
                    await Task.Run(() => PatchEngine.ExportAsync(target.Dll, output));
                    Complete("Installed DLL exported", output);
                });
                break;
            case "install":
            case "restore":
                var restore = key == "restore";
                var source = restore ? backup : PickDll("Choose a verified patched DLL");
                if (source is null) return;
                if (restore && !ConfirmRestore(source)) return;
                await RunAsync(restore ? "Restoring original DLL" : "Installing patched DLL", async () =>
                {
                    var result = await Task.Run(() => Engine.InstallAsync(source, target.Dll, restore, target.CloseForWriteAsync));
                    if (result.Backup is not null) AddEntry("Original DLL backed up", result.Backup, "Check");
                    var title = restore ? "Original DLL restored" : "Patched DLL installed";
                    AddEntry(title, source, "Check");
                    await RefreshAfterWriteAsync(title + ".");
                    if (!restore && preferences.LaunchAfter) LaunchGame(target);
                });
                break;
            case "launch":
                await RunAsync("Relaunching Bongo Cat", async () =>
                {
                    await target.CloseForWriteAsync();
                    target.Launch();
                    Complete("Game launch requested", target.Exe);
                });
                break;
        }
    }

    private string? PickDll(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = "Game assemblies (*.dll)|*.dll", CheckFileExists = true,
            InitialDirectory = game is null ? "" : Path.GetDirectoryName(game.Dll)! };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? SaveDll(string title, string filename)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = "Game assemblies (*.dll)|*.dll", DefaultExt = ".dll",
            FileName = filename, OverwritePrompt = true, InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool ConfirmRestore(string source)
    {
        var dialog = new RestoreDialog(source) { Owner = this };
        dialog.SourceInitialized += (_, _) => TintCaption(dialog);
        return dialog.ShowDialog() == true;
    }

    private void Complete(string title, string detail) { AddEntry(title, detail, "Check"); ShowNotice(title + ".", "Check"); }

    private void AddEntry(string title, string detail, string kind)
    {
        activity.Insert(0, new(DateTime.Now.ToString("T", CultureInfo.CurrentCulture), title, detail,
            IconFor(kind == "Check" ? "Check" : "Info"), BrushFor(kind == "Error" ? "Error" : kind == "Check" ? "Mint" : "Quiet")));
        EmptyActivity.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string message, string kind)
    {
        NoticeIcon.Data = IconFor(kind == "Check" ? "Check" : "Info");
        NoticeIcon.Stroke = BrushFor(kind == "Error" ? "Error" : "Mint");
        Notice.Background = new SolidColorBrush(kind == "Error" ? Color.FromRgb(59, 41, 39) : Color.FromRgb(27, 50, 47));
        NoticeText.Text = message;
        NoticeText.ToolTip = message;
        Notice.Visibility = Visibility.Visible;
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;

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

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            closeWhenDone = true;
            ShowNotice("Finishing the current operation before closing.", "Info");
            return;
        }
        if (!preferencesChanged) return;
        preferences.Timing = ReadTiming() ?? preferences.Timing;
        try { preferences.Save(settingsFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "Windows could not save your preferences. " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void WindowClosed(object? sender, EventArgs e) => engine?.Dispose();
}
