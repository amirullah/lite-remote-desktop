using System.Windows;
using System.Windows.Controls;

namespace RemoteDesktop.Client.Views;

/// <summary>Small modal asking for the host's 6-digit two-step verification code.</summary>
internal static class OtpDialog
{
    public static string? Ask(Window owner)
    {
        var box = new TextBox { FontSize = 22, MaxLength = 7, Margin = new Thickness(0, 10, 0, 14), HorizontalContentAlignment = HorizontalAlignment.Center };
        var ok = new Button { Content = "Masuk", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "Batal", IsCancel = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } };
        var panel = new StackPanel { Margin = new Thickness(20), Children =
        {
            new TextBlock { Text = "PC ini memakai verifikasi dua langkah.\nMasukkan kode 6 digit dari aplikasi authenticator.", TextWrapping = TextWrapping.Wrap },
            box, buttons,
        }};
        var w = new Window
        {
            Title = "Verifikasi dua langkah", Content = panel, Width = 380, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        if (owner.IsVisible) w.Owner = owner;
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => box.Focus();
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
