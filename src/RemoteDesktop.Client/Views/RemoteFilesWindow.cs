using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteDesktop.Client.Services;
using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Client.Views;

/// <summary>
/// Browse the host's allowed folders and download files to this PC's Downloads folder. Built in code (no
/// XAML) — a toolbar (Start / Up / Refresh + path), a list of folders+files, and a Download button.
/// Progress is shown by the owning <see cref="SessionWindow"/>'s transfer panel.
/// </summary>
public sealed class RemoteFilesWindow : Window
{
    private readonly ViewerFileClient _files;
    private readonly string _saveDir;
    private readonly ListView _list = new() { SelectionMode = SelectionMode.Extended, BorderThickness = new Thickness(0) };
    private readonly TextBlock _path = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _up, _download;
    private string _current = "", _parent = "";
    private bool _loading;

    private sealed record Row(FileListEntry Entry)
    {
        public string Icon => Entry.IsDirectory ? "📁" : "📄";
        public string Name => Entry.Name;
        public string Size => Entry.IsDirectory ? "" : SessionWindow.FormatSize(Entry.Size);
        public string Modified => Entry.ModifiedUnixSeconds <= 0 ? "" :
            DateTimeOffset.FromUnixTimeSeconds(Entry.ModifiedUnixSeconds).LocalDateTime.ToString("g");
    }

    public RemoteFilesWindow(ViewerFileClient files, string saveDir)
    {
        _files = files;
        _saveDir = saveDir;
        Title = Loc.T("Files.Title");
        Width = 720; Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Fg");
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable, Segoe UI");

        Button Btn(string key, RoutedEventHandler h)
        {
            var b = new Button { Content = Loc.T(key), Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
            if (TryFindResource("Ghost") is Style s) b.Style = s;
            b.Click += h;
            return b;
        }
        var home = Btn("Files.Home", (_, _) => _ = LoadAsync(""));
        _up = Btn("Files.Up", (_, _) => _ = LoadAsync(_parent));
        var refresh = Btn("Files.Refresh", (_, _) => _ = LoadAsync(_current));

        var top = new DockPanel { Margin = new Thickness(12, 10, 12, 8), LastChildFill = true };
        foreach (var b in new[] { home, _up, refresh }) { DockPanel.SetDock(b, Dock.Left); top.Children.Add(b); }
        top.Children.Add(_path);

        var grid = new GridView();
        grid.Columns.Add(Col("", nameof(Row.Icon), 34));
        grid.Columns.Add(Col(Loc.T("Files.ColName"), nameof(Row.Name), 380));
        grid.Columns.Add(Col(Loc.T("Files.ColSize"), nameof(Row.Size), 100));
        grid.Columns.Add(Col(Loc.T("Files.ColModified"), nameof(Row.Modified), 150));
        _list.View = grid;
        _list.SetResourceReference(BackgroundProperty, "Panel");
        _list.SetResourceReference(ForegroundProperty, "Fg");
        _list.MouseDoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) OpenSelected(); else if (e.Key == Key.Back) _ = LoadAsync(_parent); };
        _list.SelectionChanged += (_, _) => UpdateButtons();

        _download = new Button { Content = Loc.T("Files.Download"), Padding = new Thickness(16, 7, 16, 7), IsEnabled = false };
        _download.SetResourceReference(BackgroundProperty, "Accent");
        _download.Foreground = System.Windows.Media.Brushes.White;
        _download.Click += (_, _) => _ = DownloadSelectedAsync();

        var bottom = new DockPanel { Margin = new Thickness(12, 8, 12, 12) };
        DockPanel.SetDock(_download, Dock.Right);
        bottom.Children.Add(_download);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        bottom.Children.Add(_status);

        var root = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        root.Children.Add(_list);
        Content = root;

        Loaded += (_, _) => _ = LoadAsync("");
    }

    private static GridViewColumn Col(string header, string path, double width) =>
        new() { Header = header, Width = width, DisplayMemberBinding = new System.Windows.Data.Binding(path) };

    private void UpdateButtons()
    {
        _up.IsEnabled = !_loading && _current.Length > 0;
        _download.IsEnabled = !_loading && _list.SelectedItems.Cast<Row>().Any(r => !r.Entry.IsDirectory);
    }

    private void OpenSelected()
    {
        if (_list.SelectedItem is not Row r) return;
        if (r.Entry.IsDirectory) _ = LoadAsync(r.Entry.Path);
        else _ = DownloadSelectedAsync();
    }

    private async Task LoadAsync(string path)
    {
        if (_loading) return;
        _loading = true;
        UpdateButtons();
        _status.Text = Loc.T("Files.Loading");
        try
        {
            var resp = await _files.ListAsync(path);
            if (!resp.Ok)
            {
                _status.Text = Loc.F("Files.Error", resp.Error);
                return;
            }
            _current = resp.Path;
            _parent = resp.Parent;
            _path.Text = _current.Length == 0 ? Loc.T("Files.StartLabel") : _current;
            _list.ItemsSource = resp.Entries.Select(e => new Row(e)).ToList();
            _status.Text = resp.Entries.Count == 0 ? Loc.T("Files.Empty") : Loc.F("Files.SaveTo", _saveDir);
        }
        catch (Exception ex) { _status.Text = Loc.F("Files.Error", ex.Message); }
        finally { _loading = false; UpdateButtons(); }
    }

    private async Task DownloadSelectedAsync()
    {
        var picks = _list.SelectedItems.Cast<Row>().Where(r => !r.Entry.IsDirectory).ToList();
        if (picks.Count == 0) return;
        if (picks.Any(p => p.Entry.Size > FileTransferProtocol.MaxFileSize))
        {
            _status.Text = Loc.F("Files.Error", "> 4 GB");
            return;
        }
        try
        {
            System.IO.Directory.CreateDirectory(_saveDir);
            foreach (var p in picks) await _files.DownloadAsync(p.Entry.Path, _saveDir);
            _status.Text = Loc.F("Files.Started", picks.Count, _saveDir);
        }
        catch (Exception ex) { _status.Text = Loc.F("Files.Error", ex.Message); }
    }
}
