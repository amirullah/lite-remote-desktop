using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Maui;

/// <summary>
/// File transfer on the phone: 📁 opens a sheet with "Kirim file ke PC" (system file picker, multi-select)
/// and "Ambil file dari PC" (browse the host's allowed folders, tap a file to download). Downloads land in
/// the app cache first, then are copied to the public Downloads/LiteRemote folder via MediaStore (Android
/// 10+); a "Buka" button opens the file with the matching app.
/// </summary>
public partial class SessionPage
{
    private ViewerFileClient? _filesHooked;
    private readonly Dictionary<(uint, TransferDirection), TransferView> _transferViews = new();
    private string _browseCurrent = "", _browseParent = "";
    private bool _browseLoading;

    public sealed record BrowseItem(FileListEntry Entry)
    {
        public string Icon => Entry.IsDirectory ? "📁" : "📄";
        public string Name => Entry.Name;
        public string SizeText => Entry.IsDirectory ? "" : FormatSize(Entry.Size);
    }

    private sealed class TransferView
    {
        public required Border Root;
        public required Label Name;
        public required ProgressBar Bar;
        public required Label Status;
        public required Button Action;
        public TransferStatus? Last;
        public string? OpenPath;   // local copy that "Buka" opens
    }

    private ViewerFileClient? CurrentFiles(bool explain)
    {
        var files = _session?.Files;
        if (files is null)
        {
            if (explain) _ = DisplayAlert("Transfer file", "Belum terhubung ke PC.", "OK");
            return null;
        }
        if (!files.HostSupported)
        {
            if (explain) _ = DisplayAlert("Transfer file", "PC ini belum mendukung transfer file — perbarui LiteRemote Host di PC tersebut.", "OK");
            return null;
        }
        if (!ReferenceEquals(_filesHooked, files))
        {
            _filesHooked = files;
            files.StatusChanged += s => MainThread.BeginInvokeOnMainThread(() => OnTransferStatus(s));
        }
        return files;
    }

    // ---------------- sheet ----------------

    private void Files_Clicked(object? sender, EventArgs e)
    {
        if (CurrentFiles(explain: true) is null) return;
        FilesSheet.IsVisible = true;
    }

    private void FilesClose_Clicked(object? sender, EventArgs e) => FilesSheet.IsVisible = false;
    private void FilesSheetBackdrop_Tapped(object? sender, TappedEventArgs e) => FilesSheet.IsVisible = false;

    // ---------------- upload ----------------

    private async void SendFiles_Clicked(object? sender, EventArgs e)
    {
        var files = CurrentFiles(explain: true);
        if (files is null) return;
        IEnumerable<Microsoft.Maui.Storage.FileResult?>? picks;
        try { picks = await FilePicker.Default.PickMultipleAsync(new PickOptions { PickerTitle = "Kirim file ke PC" }); }
        catch (Exception ex) { await DisplayAlert("Transfer file", ex.Message, "OK"); return; }
        if (picks is null) return;

        foreach (var pick in picks.OfType<Microsoft.Maui.Storage.FileResult>())
        {
            var name = pick.FileName;
            _ = Task.Run(async () =>
            {
                // Content-URI streams don't know their length and can't seek — stage a local copy first.
                string tmp = Path.Combine(FileSystem.CacheDirectory, "upload", Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
                    await using (var src = await pick.OpenReadAsync())
                    await using (var dst = File.Create(tmp))
                        await src.CopyToAsync(dst);
                    var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                    await files.UploadStreamAsync(name, fs, fs.Length);
                }
                catch (Exception ex)
                {
                    MainThread.BeginInvokeOnMainThread(() => OnTransferStatus(new TransferStatus(0, TransferDirection.Outgoing, name, 0, 0,
                        TransferState.Failed, ex.Message, null)));
                    try { File.Delete(tmp); } catch { }
                }
            });
        }
    }

    // ---------------- browse + download ----------------

    private async void BrowsePc_Clicked(object? sender, EventArgs e)
    {
        if (CurrentFiles(explain: true) is null) return;
        BrowsePanel.IsVisible = true;
        await LoadFolderAsync(_browseCurrent);
    }

    private async void BrowseHome_Clicked(object? sender, EventArgs e) => await LoadFolderAsync("");
    private async void BrowseUp_Clicked(object? sender, EventArgs e) => await LoadFolderAsync(_browseParent);

    private async Task LoadFolderAsync(string path)
    {
        var files = CurrentFiles(explain: false);
        if (files is null || _browseLoading) return;
        _browseLoading = true;
        BrowseEmpty.Text = "Memuat…";
        BrowseList.ItemsSource = null;
        try
        {
            var resp = await files.ListAsync(path);
            if (!resp.Ok) { BrowseEmpty.Text = "Gagal: " + resp.Error; return; }
            _browseCurrent = resp.Path;
            _browseParent = resp.Parent;
            BrowsePath.Text = resp.Path.Length == 0 ? "Lokasi awal" : resp.Path;
            BrowseUpBtn.IsEnabled = resp.Path.Length > 0;
            BrowseEmpty.Text = "(folder kosong)";
            BrowseList.ItemsSource = resp.Entries.Select(x => new BrowseItem(x)).ToList();
        }
        catch (Exception ex) { BrowseEmpty.Text = "Gagal: " + ex.Message; }
        finally { _browseLoading = false; }
    }

    private async void BrowseList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not BrowseItem item) return;
        BrowseList.SelectedItem = null;
        if (item.Entry.IsDirectory) { await LoadFolderAsync(item.Entry.Path); return; }

        var files = CurrentFiles(explain: true);
        if (files is null) return;
        if (item.Entry.Size > FileTransferProtocol.MaxFileSize) { await DisplayAlert("Transfer file", "File terlalu besar (maks 4 GB).", "OK"); return; }
        try
        {
            string dir = Path.Combine(FileSystem.CacheDirectory, "download");
            Directory.CreateDirectory(dir);
            await files.DownloadAsync(item.Entry.Path, dir);
        }
        catch (Exception ex) { await DisplayAlert("Transfer file", ex.Message, "OK"); }
    }

    // ---------------- progress ----------------

    private void OnTransferStatus(TransferStatus s)
    {
        var key = (s.Id, s.Direction);
        if (!_transferViews.TryGetValue(key, out var v))
        {
            v = CreateTransferView();
            _transferViews[key] = v;
            TransferStack.Children.Insert(0, v.Root);
        }
        v.Last = s;
        v.Name.Text = (s.Direction == TransferDirection.Outgoing ? "⬆ " : "⬇ ") + (string.IsNullOrEmpty(s.Name) ? "…" : s.Name);
        v.Bar.Progress = s.Fraction;
        v.Status.TextColor = s.State is TransferState.Failed or TransferState.Cancelled ? Color.FromArgb("#E5534B") : Color.FromArgb("#9FB0CC");
        v.Status.Text = s.State switch
        {
            TransferState.Waiting => "Menunggu penerima…",
            TransferState.Running => $"{FormatSize(s.Done)} / {FormatSize(s.Total)}",
            TransferState.Completed => s.Direction == TransferDirection.Outgoing ? "Terkirim ke PC (Unduhan\\LiteRemote)" : "Selesai",
            _ => s.Message,
        };
        v.Action.Text = s.IsFinished ? "Tutup" : "Batal";

        if (s.State == TransferState.Completed && s.Direction == TransferDirection.Incoming && s.LocalPath is { } local)
        {
            v.OpenPath = local;
            v.Action.Text = "Buka";
            v.Status.Text = "Menyimpan ke Unduhan…";
            FilesSheet.IsVisible = true;
            string name = s.Name;
            // Copying up to 4 GB into MediaStore must not block the UI thread (ANR).
            _ = Task.Run(() =>
            {
                string? saved = null;
                try { saved = SaveToPublicDownloads(local, name); } catch { }
                MainThread.BeginInvokeOnMainThread(() =>
                    v.Status.Text = saved != null ? $"Tersimpan di {saved}" : "Tersimpan di aplikasi — tekan Buka");
            });
        }
    }

    private TransferView CreateTransferView()
    {
        var name = new Label { TextColor = Colors.White, FontSize = 13, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.MiddleTruncation };
        var bar = new ProgressBar { ProgressColor = Color.FromArgb("#2F7CF6"), Margin = new Thickness(0, 4) };
        var status = new Label { FontSize = 11, LineBreakMode = LineBreakMode.TailTruncation };
        var action = new Button { Style = (Style)Resources["Key"], VerticalOptions = LayoutOptions.Center };
        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }, ColumnSpacing = 8 };
        grid.Add(new VerticalStackLayout { Children = { name, bar, status } }, 0, 0);
        grid.Add(action, 1, 0);
        var v = new TransferView
        {
            Root = new Border { Content = grid, Padding = new Thickness(10, 8), BackgroundColor = Color.FromArgb("#1C2331"), StrokeThickness = 0 },
            Name = name, Bar = bar, Status = status, Action = action,
        };
        action.Clicked += async (_, _) =>
        {
            var s = v.Last;
            if (s is null) return;
            if (!s.IsFinished) { _session?.Files.Cancel(s.Id); return; }
            if (v.OpenPath != null && File.Exists(v.OpenPath))
            {
                try { await Launcher.Default.OpenAsync(new OpenFileRequest(s.Name, new ReadOnlyFile(v.OpenPath))); return; }
                catch (Exception ex) { await DisplayAlert("Buka file", ex.Message, "OK"); }
            }
            TransferStack.Children.Remove(v.Root);
            _transferViews.Remove((s.Id, s.Direction));
        };
        return v;
    }

    private static string FormatSize(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:F0} KB",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:F1} MB",
        _ => $"{b / 1073741824.0:F2} GB",
    };

    /// <summary>Copy a downloaded file into the public Downloads/LiteRemote folder. Returns a display location, or null.</summary>
    private static string? SaveToPublicDownloads(string localPath, string name)
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return null;   // pre-Android 10: keep in app storage (Buka/share)
        var ctx = global::Android.App.Application.Context;
        var resolver = ctx.ContentResolver;
        if (resolver is null) return null;
        string ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        string mime = global::Android.Webkit.MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext) ?? "application/octet-stream";
        var values = new global::Android.Content.ContentValues();
        values.Put(global::Android.Provider.MediaStore.IMediaColumns.DisplayName, name);
        values.Put(global::Android.Provider.MediaStore.IMediaColumns.MimeType, mime);
        values.Put(global::Android.Provider.MediaStore.IMediaColumns.RelativePath,
            global::Android.OS.Environment.DirectoryDownloads + "/LiteRemote");
        var uri = resolver.Insert(global::Android.Provider.MediaStore.Downloads.ExternalContentUri, values);
        if (uri is null) return null;
        using (var output = resolver.OpenOutputStream(uri))
        using (var input = File.OpenRead(localPath))
        {
            if (output is null) return null;
            input.CopyTo(output);
        }
        return "Unduhan/LiteRemote";
#else
        return null;
#endif
    }
}
