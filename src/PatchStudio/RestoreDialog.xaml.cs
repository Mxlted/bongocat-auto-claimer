using System.Windows;

namespace PatchStudio;

public partial class RestoreDialog : Window
{
    internal RestoreDialog(string path)
    {
        InitializeComponent();
        BackupPath.Text = path;
    }

    private void RestoreClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
