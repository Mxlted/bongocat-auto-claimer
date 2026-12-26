using System.Windows;

namespace PatchStudio;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 0) { Open(null); return; }

        // The desktop shortcut has no terminal, so its errors open the app instead.
        var playing = e.Args[0].Equals("play", StringComparison.OrdinalIgnoreCase);
        using var errors = new StringWriter();
        Cli.AttachToTerminal();
        var code = await Cli.RunAsync(e.Args, Preferences.FilePath, Console.Out, playing ? errors : Console.Error);
        if (playing && code != 0) Open(errors.ToString().Trim());
        else Shutdown(code);
    }

    private void Open(string? problem)
    {
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new MainWindow(Preferences.FilePath, problem);
        MainWindow.Show();
    }
}
