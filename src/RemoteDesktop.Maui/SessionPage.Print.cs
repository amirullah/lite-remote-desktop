using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Maui;

/// <summary>
/// "🖨 Cetak di PC" in the 📁 sheet: pick a document (PDF, JPG/PNG, or anything the PC has a print app for),
/// choose one of the PC's printers (default first), copies and colour, then upload + print. Progress and
/// the verdict ("Terkirim ke printer …" or the host's error) appear in the transfer list.
/// </summary>
public partial class SessionPage
{
    private bool _printBusy;

    private async void PrintOnPc_Clicked(object? sender, EventArgs e)
    {
        var print = _session?.Print;
        if (print is null) { await DisplayAlert("Cetak di PC", "Belum terhubung ke PC.", "OK"); return; }
        if (!print.HostSupported) { await DisplayAlert("Cetak di PC", ViewerPrintClient.NotSupportedMessage, "OK"); return; }
        if (_printBusy) return;
        _printBusy = true;
        try
        {
            Microsoft.Maui.Storage.FileResult? pick;
            try { pick = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Pilih dokumen untuk dicetak" }); }
            catch (Exception ex) { await DisplayAlert("Cetak di PC", ex.Message, "OK"); return; }
            if (pick is null) return;

            var list = await print.ListPrintersAsync();
            if (!list.Ok) { await DisplayAlert("Cetak di PC", "Gagal mengambil daftar printer: " + list.Error, "OK"); return; }
            if (list.Printers.Count == 0) { await DisplayAlert("Cetak di PC", "Tidak ada printer terpasang di PC.", "OK"); return; }

            string Label(PrinterEntry p) => p.IsDefault ? $"⭐ {p.Name} (default)" : p.Name;
            var labels = list.Printers.Select(Label).ToArray();
            var chosen = await DisplayActionSheet("Pilih printer di PC", "Batal", null, labels);
            var printer = list.Printers.FirstOrDefault(p => Label(p) == chosen);
            if (printer is null) return;

            var copiesText = await DisplayPromptAsync("Jumlah salinan", $"Cetak \"{pick.FileName}\" di {printer.Name}",
                "Cetak", "Batal", "1", maxLength: 2, keyboard: Keyboard.Numeric, initialValue: "1");
            if (copiesText is null) return;
            if (!int.TryParse(copiesText.Trim(), out int copies) || copies < PrintProtocol.MinCopies || copies > PrintProtocol.MaxCopies)
            {
                await DisplayAlert("Cetak di PC", $"Jumlah salinan harus {PrintProtocol.MinCopies}–{PrintProtocol.MaxCopies}.", "OK");
                return;
            }

            bool color = false;
            if (printer.SupportsColor)
            {
                var mode = await DisplayActionSheet("Mode warna", "Batal", null, "Berwarna", "Hitam-putih");
                if (mode is null || mode == "Batal") return;
                color = mode == "Berwarna";
            }
            bool duplex = false;
            if (printer.SupportsDuplex)
                duplex = await DisplayAlert("Bolak-balik", "Cetak di kedua sisi kertas?", "Ya", "Tidak");

            _ = RunPrintAsync(print, pick, printer.Name, copies, color, duplex);
        }
        finally { _printBusy = false; }
    }

    private async Task RunPrintAsync(ViewerPrintClient print, Microsoft.Maui.Storage.FileResult pick, string printer, int copies, bool color, bool duplex)
    {
        var name = pick.FileName;
        var v = CreateTransferView();
        v.Name.Text = "🖨 " + name;
        v.Status.TextColor = Color.FromArgb("#9FB0CC");
        v.Status.Text = $"Menyiapkan… → {printer}";
        v.Action.IsVisible = false;
        TransferStack.Children.Insert(0, v.Root);
        FilesSheet.IsVisible = true;

        string tmp = Path.Combine(FileSystem.CacheDirectory, "upload", Guid.NewGuid().ToString("N"));
        PrintOutcome result;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            await using (var src = await pick.OpenReadAsync())
            await using (var dst = File.Create(tmp))
                await src.CopyToAsync(dst);
            var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            result = await Task.Run(() => print.PrintAsync(fs, fs.Length, name, printer, copies, color, duplex, "", p =>
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    v.Bar.Progress = p;
                    v.Status.Text = p < 1 ? $"Mengunggah {(int)(p * 100)}% → {printer}" : $"Mencetak di {printer}…";
                })));
        }
        catch (Exception ex) { result = new PrintOutcome(false, ex.Message); }
        finally { try { File.Delete(tmp); } catch { } }

        v.Bar.Progress = result.Ok ? 1 : v.Bar.Progress;
        v.Status.TextColor = result.Ok ? Color.FromArgb("#7FD18B") : Color.FromArgb("#E5534B");
        v.Status.Text = result.Ok ? $"Terkirim ke printer {printer}" : result.Message;
        v.Action.IsVisible = true;
        v.Action.Text = "Tutup";
        v.Action.Clicked += (_, _) => TransferStack.Children.Remove(v.Root);
        if (!result.Ok) await DisplayAlert("Cetak di PC", result.Message, "OK");
    }
}
