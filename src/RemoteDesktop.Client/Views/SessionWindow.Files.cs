using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RemoteDesktop.Client.Services;
using RemoteDesktop.Shared.Files;

namespace RemoteDesktop.Client.Views;

/// <summary>File transfer UI of the session window: toolbar menu, drag-and-drop upload, progress panel.</summary>
public partial class SessionWindow
{
    private readonly Dictionary<(uint, TransferDirection), TransferRow> _transferRows = new();
    private readonly SemaphoreSlim _uploadGate = new(2, 2);   // at most two uploads stream at once
    private ViewerFileClient? _filesHooked;

    private sealed class TransferRow
    {
        public required Border Root;
        public required TextBlock Name;
        public required ProgressBar Bar;
        public required TextBlock Status;
        public required Button Action;
        public TransferStatus? Last;
    }

    /// <summary>The live file client, or null (with a message shown) when unavailable.</summary>
    private ViewerFileClient? FilesOrExplain()
    {
        var files = _connection?.Files;
        if (files is null || !_inSession)
        {
            MessageBox.Show(this, Loc.T("Session.Files.NotConnected"), "LiteRemote", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        if (!files.HostSupported)
        {
            MessageBox.Show(this, Loc.T("Session.Files.Unsupported"), "LiteRemote", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        if (!ReferenceEquals(_filesHooked, files))
        {
            _filesHooked = files;
            files.StatusChanged += s => Dispatcher.BeginInvoke(new Action(() => OnTransferStatus(s)));
        }
        return files;
    }

    private void Files_Click(object sender, RoutedEventArgs e)
    {
        if (FilesButton.ContextMenu is { } menu)
        {
            menu.PlacementTarget = FilesButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void SendFiles_Click(object sender, RoutedEventArgs e)
    {
        if (FilesOrExplain() is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = Loc.T("Session.Files.Send") };
        if (dlg.ShowDialog(this) == true) UploadFiles(dlg.FileNames);
    }

    private void BrowseHost_Click(object sender, RoutedEventArgs e)
    {
        var files = FilesOrExplain();
        if (files is null) return;
        var win = new RemoteFilesWindow(files, LocalDownloadsFolder()) { Owner = this };
        win.Show();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _inSession ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        if (FilesOrExplain() is null) return;
        // Folders aren't transferred (files only) — keep the plain files.
        UploadFiles(paths.Where(File.Exists).ToArray());
    }

    private void UploadFiles(IEnumerable<string> paths)
    {
        var files = _connection?.Files;
        if (files is null) return;
        foreach (var p in paths)
        {
            _ = Task.Run(async () =>
            {
                await _uploadGate.WaitAsync();
                try { await files.UploadFileAsync(p); }
                catch (Exception ex)
                {
                    var name = Path.GetFileName(p);
                    Dispatcher.BeginInvoke(new Action(() => OnTransferStatus(new TransferStatus(0, TransferDirection.Outgoing, name, 0, 0,
                        TransferState.Failed, ex.Message, null))));
                }
                finally { _uploadGate.Release(); }
            });
        }
    }

    // ---------------- progress panel ----------------

    private void OnTransferStatus(TransferStatus s)
    {
        var key = (s.Id, s.Direction);
        if (!_transferRows.TryGetValue(key, out var row))
        {
            if (s.IsFinished && s.Id == 0 && string.IsNullOrEmpty(s.Name)) return;
            row = CreateRow();
            _transferRows[key] = row;
            TransferList.Children.Add(row.Root);
        }
        row.Last = s;
        string arrow = s.Direction == TransferDirection.Outgoing ? "⬆ " : "⬇ ";
        row.Name.Text = arrow + (string.IsNullOrEmpty(s.Name) ? "…" : s.Name);
        row.Bar.Value = s.Fraction * 100;
        row.Status.Text = s.State switch
        {
            TransferState.Waiting => Loc.T("Session.Files.Waiting"),
            TransferState.Running => $"{FormatSize(s.Done)} / {FormatSize(s.Total)}",
            TransferState.Completed => s.LocalPath != null ? Loc.F("Session.Files.SavedTo", s.LocalPath) : Loc.T("Session.Files.Done"),
            _ => s.Message,
        };
        row.Status.SetResourceReference(TextBlock.ForegroundProperty,
            s.State is TransferState.Failed or TransferState.Cancelled ? "Bad" : "Muted");
        row.Action.Content = s.IsFinished ? (s.LocalPath != null ? Loc.T("Session.Files.Show") : Loc.T("Session.Files.Close")) : Loc.T("Session.Files.Cancel");
        TransferPanel.Visibility = Visibility.Visible;
    }

    private TransferRow CreateRow()
    {
        var name = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.ForegroundProperty, "Fg");
        var bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 6, 0, 4) };
        bar.SetResourceReference(ForegroundProperty, "Accent");
        var status = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        var action = new Button { Padding = new Thickness(10, 3, 10, 3), FontSize = 11, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (TryFindResource("Ghost") is Style ghost) action.Style = ghost;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var stack = new StackPanel();
        stack.Children.Add(name); stack.Children.Add(bar); stack.Children.Add(status);
        grid.Children.Add(stack);
        Grid.SetColumn(action, 1);
        grid.Children.Add(action);

        var row = new TransferRow { Root = new Border { Child = grid, Margin = new Thickness(0, 4, 0, 4) }, Name = name, Bar = bar, Status = status, Action = action };
        action.Click += (_, _) =>
        {
            var s = row.Last;
            if (s is null) return;
            if (!s.IsFinished) { _connection?.Files?.Cancel(s.Id); return; }
            if (s.LocalPath != null)
                try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{s.LocalPath}\""); } catch { }
            TransferList.Children.Remove(row.Root);
            _transferRows.Remove((s.Id, s.Direction));
            if (TransferList.Children.Count == 0) TransferPanel.Visibility = Visibility.Collapsed;
        };
        return row;
    }

    internal static string FormatSize(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:F0} KB",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:F1} MB",
        _ => $"{b / 1073741824.0:F2} GB",
    };

    // ---------------- local Downloads ----------------

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    internal static string LocalDownloadsFolder()
    {
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p) == 0 && p != IntPtr.Zero)
            {
                try { var s = Marshal.PtrToStringUni(p); if (!string.IsNullOrEmpty(s)) return s; }
                finally { Marshal.FreeCoTaskMem(p); }
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
