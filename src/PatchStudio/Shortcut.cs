using System.Runtime.InteropServices;

namespace PatchStudio;

internal static class Shortcut
{
    public static string CreateOnDesktop() =>
        Create(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Bongo Cat (auto-claim).lnk"));

    /// <summary>Creates a shortcut that patches the game if needed and then starts it.</summary>
    internal static string Create(string path)
    {
        var target = Environment.ProcessPath ?? throw new IOException("The location of Patch Studio is unknown.");
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows Script Host is unavailable, so the shortcut could not be created.");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = target;
            link.Arguments = "play";
            link.WorkingDirectory = Path.GetDirectoryName(target);
            link.Description = "Patch Bongo Cat if an update removed the auto-claimer, then play";
            link.Save();
            Marshal.FinalReleaseComObject(link);
        }
        finally { Marshal.FinalReleaseComObject(shell); }
        return path;
    }
}
