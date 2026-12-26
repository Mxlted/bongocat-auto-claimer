using System.Windows;

namespace PatchStudio;

public partial class ConfirmDialog : Window
{
    internal ConfirmDialog(string heading, string message, string? detail, string confirm)
    {
        InitializeComponent();
        Title = Heading.Text = heading;
        Message.Text = message;
        Detail.Text = detail;
        DetailBox.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmButton.Content = confirm;
    }

    private void Confirmed(object sender, RoutedEventArgs e) => DialogResult = true;
}
