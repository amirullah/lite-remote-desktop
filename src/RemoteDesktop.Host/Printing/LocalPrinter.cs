using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Host.Printing;

/// <summary>A print job as executed on this PC.</summary>
/// <param name="OutputFile">Local CLI tests only (never set from the network): spool to this file instead of the device.</param>
public sealed record PrintOptions(string File, string Printer, int Copies, bool Color, bool Duplex, string Paper, string? OutputFile = null);

/// <summary>
/// Printing in the CURRENT process' user context (printers and drivers are per-user, so this must run as
/// the signed-in user — the tray host does; the SYSTEM agent delegates to <c>--print-job</c>, see
/// <see cref="PrintHelperCli"/>). No third-party software:
/// <list type="bullet">
///   <item>PDF → <c>Windows.Data.Pdf</c> renders each page to a bitmap (≤300 dpi) on demand, printed with
///   <see cref="PrintDocument"/> (copies / colour / duplex / paper via <see cref="PrinterSettings"/>).</item>
///   <item>JPG/PNG/BMP/GIF/TIFF → fitted to the page, orientation from the image (EXIF rotation honoured).</item>
///   <item>Anything else → the shell verb <c>printto</c> (with the printer name), fallback <c>print</c>
///   (default printer); an error when no installed application registered a print handler.</item>
/// </list>
/// </summary>
public static class LocalPrinter
{
    private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" };

    /// <summary>Installed printers of the current user, default first.</summary>
    public static List<PrinterEntry> ListPrinters()
    {
        string def = "";
        try { def = new PrinterSettings().PrinterName ?? ""; } catch { }
        var list = new List<PrinterEntry>();
        foreach (string name in PrinterSettings.InstalledPrinters)
        {
            if (list.Count >= PrintProtocol.MaxPrinters) break;
            bool color = false, duplex = false;
            try
            {
                var ps = new PrinterSettings { PrinterName = name };
                if (ps.IsValid) { color = ps.SupportsColor; duplex = ps.CanDuplex; }
            }
            catch { /* offline network printer: report without capabilities */ }
            list.Add(new PrinterEntry(name, string.Equals(name, def, StringComparison.OrdinalIgnoreCase), color, duplex));
        }
        return list.OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Print <paramref name="o"/>. Returns (ok, Indonesian message). Never throws.</summary>
    public static (bool Ok, string Message) Print(PrintOptions o)
    {
        try
        {
            if (!File.Exists(o.File)) return (false, "File cetak tidak ditemukan.");
            if (!ListPrinters().Any(p => string.Equals(p.Name, o.Printer, StringComparison.Ordinal)))
                return (false, $"Printer \"{o.Printer}\" tidak ditemukan di PC.");
            if (o.Copies < PrintProtocol.MinCopies || o.Copies > PrintProtocol.MaxCopies)
                return (false, "Jumlah salinan tidak valid.");

            string ext = Path.GetExtension(o.File);
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PrintPdf(o);
            if (ImageExt.Contains(ext)) return PrintImage(o);
            return PrintViaShell(o);
        }
        catch (Exception ex)
        {
            return (false, "Gagal mencetak: " + ex.Message);
        }
    }

    // ---------------- PDF ----------------

    private static (bool, string) PrintPdf(PrintOptions o)
    {
        global::Windows.Data.Pdf.PdfDocument pdf;
        try
        {
            var file = global::Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(o.File)).AsTask().GetAwaiter().GetResult();
            pdf = global::Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return (false, "PDF tidak bisa dibuka (rusak atau berpassword): " + ex.Message);
        }
        if (pdf.IsPasswordProtected) return (false, "PDF dilindungi password — tidak bisa dicetak.");
        int pages = (int)pdf.PageCount;
        if (pages <= 0) return (false, "PDF tidak memiliki halaman.");

        return RunDocument(o, Path.GetFileName(o.File), pages,
            isLandscape: i => { using var p = pdf.GetPage((uint)i); return p.Size.Width > p.Size.Height; },
            render: (i, dpi) =>
            {
                using var page = pdf.GetPage((uint)i);
                // page.Size is in DIPs (1/96 inch).
                double scale = dpi / 96.0;
                uint w = (uint)Math.Max(1, Math.Min(page.Size.Width * scale, 7000));
                uint h = (uint)Math.Max(1, Math.Min(page.Size.Height * scale, 7000));
                using var ras = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
                var opts = new global::Windows.Data.Pdf.PdfPageRenderOptions
                {
                    DestinationWidth = w,
                    DestinationHeight = h,
                    BackgroundColor = global::Windows.UI.Color.FromArgb(255, 255, 255, 255),
                };
                page.RenderToStreamAsync(ras, opts).AsTask().GetAwaiter().GetResult();
                using var s = ras.AsStream();
                using var tmp = new Bitmap(s);
                return new Bitmap(tmp);   // detach from the stream
            });
    }

    // ---------------- images ----------------

    private static (bool, string) PrintImage(PrintOptions o)
    {
        Bitmap bmp;
        try
        {
            using var img = Image.FromFile(o.File);
            ApplyExifRotation(img);
            bmp = new Bitmap(img);
        }
        catch (Exception ex) { return (false, "Gambar tidak bisa dibuka: " + ex.Message); }
        using (bmp)
        {
                bool landscape = bmp.Width > bmp.Height;
            return RunDocument(o, Path.GetFileName(o.File), 1, _ => landscape, (_, _) => new Bitmap(bmp));
        }
    }

    private static void ApplyExifRotation(Image img)
    {
        const int OrientationId = 0x0112;
        if (!img.PropertyIdList.Contains(OrientationId)) return;
        var prop = img.GetPropertyItem(OrientationId);
        if (prop?.Value is not { Length: >= 1 } v) return;
        var flip = v[0] switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.Rotate180FlipX,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone,
        };
        if (flip != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(flip);
    }

    // ---------------- shared PrintDocument driver ----------------

    private static (bool, string) RunDocument(PrintOptions o, string docName, int pageCount,
        Func<int, bool> isLandscape, Func<int, int, Bitmap> render)
    {
        var ps = new PrinterSettings { PrinterName = o.Printer };
        if (!ps.IsValid) return (false, $"Printer \"{o.Printer}\" tidak valid.");

        // Copies: let the driver do it when it can; otherwise spool the document N times.
        int driverCopies = o.Copies <= Math.Max((int)ps.MaximumCopies, 1) ? o.Copies : 1;
        int passes = driverCopies == o.Copies ? 1 : o.Copies;
        ps.Copies = (short)driverCopies;
        ps.Collate = true;
        if (!string.IsNullOrEmpty(o.OutputFile)) { ps.PrintToFile = true; ps.PrintFileName = o.OutputFile; }
        ps.Duplex = o.Duplex && ps.CanDuplex ? Duplex.Vertical : Duplex.Simplex;

        PaperSize? paper = FindPaper(ps, o.Paper);
        bool color = o.Color && ps.SupportsColor;
        int dpi = 300;
        try
        {
            var res = ps.DefaultPageSettings.PrinterResolution;
            if (res.Kind == PrinterResolutionKind.Custom && res.X > 0) dpi = Math.Clamp(res.X, 150, 300);
        }
        catch { }

        string? error = null;
        for (int pass = 0; pass < passes && error is null; pass++)
        {
            int page = 0;
            using var doc = new PrintDocument
            {
                PrinterSettings = ps,
                DocumentName = "LiteRemote — " + docName,
                PrintController = new StandardPrintController(),   // no "Printing…" dialog
                OriginAtMargins = false,
            };
            doc.DefaultPageSettings.Color = color;
            doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            if (paper != null) doc.DefaultPageSettings.PaperSize = paper;

            doc.QueryPageSettings += (_, e) =>
            {
                try { e.PageSettings.Landscape = isLandscape(page); } catch { }
                e.PageSettings.Color = color;
                if (paper != null) e.PageSettings.PaperSize = paper;
            };
            doc.PrintPage += (_, e) =>
            {
                try
                {
                    using var bmp = render(page, dpi);
                    var g = e.Graphics!;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    RectangleF area = g.VisibleClipBounds;   // printable area, page units (1/100")
                    float scale = Math.Min(area.Width / bmp.Width, area.Height / bmp.Height);
                    float w = bmp.Width * scale, h = bmp.Height * scale;
                    g.DrawImage(bmp, area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
                }
                catch (Exception ex)
                {
                    error = $"Gagal menyiapkan halaman {page + 1}: {ex.Message}";
                    e.Cancel = true;
                    return;
                }
                page++;
                e.HasMorePages = page < pageCount;
            };
            try { doc.Print(); }
            catch (Exception ex) { error ??= "Printer menolak pekerjaan: " + ex.Message; }
        }
        if (error != null) return (false, error);
        string extra = o.Duplex && !ps.CanDuplex ? " (printer tidak mendukung bolak-balik)" : "";
        return (true, $"Terkirim ke printer {o.Printer} — {pageCount} halaman × {o.Copies} salinan{extra}.");
    }

    private static PaperSize? FindPaper(PrinterSettings ps, string paper)
    {
        PaperKind? kind = paper switch
        {
            "A4" => PaperKind.A4, "Letter" => PaperKind.Letter, "Legal" => PaperKind.Legal,
            "A5" => PaperKind.A5, "A3" => PaperKind.A3, _ => null,
        };
        if (kind is null) return null;
        try
        {
            foreach (PaperSize s in ps.PaperSizes)
                if (s.Kind == kind) return s;
        }
        catch { }
        return null;
    }

    // ---------------- other types: shell verb ----------------

    private static (bool, string) PrintViaShell(PrintOptions o)
    {
        string[] verbs;
        try { verbs = new ProcessStartInfo(o.File).Verbs; } catch { verbs = Array.Empty<string>(); }
        bool printTo = verbs.Contains("printto", StringComparer.OrdinalIgnoreCase);
        bool print = verbs.Contains("print", StringComparer.OrdinalIgnoreCase);
        string ext = Path.GetExtension(o.File);
        if (!printTo && !print)
            return (false, $"Tidak ada aplikasi di PC yang bisa mencetak file {ext} — kirim sebagai PDF atau gambar.");

        string defaultPrinter = "";
        try { defaultPrinter = new PrinterSettings().PrinterName ?? ""; } catch { }
        int wait = 120_000;   // first copy: give the handler time to spool
        for (int i = 0; i < o.Copies; i++)
        {
            var psi = new ProcessStartInfo(o.File)
            {
                UseShellExecute = true,
                Verb = printTo ? "printto" : "print",
                Arguments = printTo ? $"\"{o.Printer}\"" : "",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(o.File) ?? "",
            };
            try
            {
                using var p = Process.Start(psi);
                // Give the handler time to spool before the file is deleted; long-lived apps are left running.
                // A handler that stays open (office suite/viewer) still printed: keep launching the
                // remaining copies, just stop waiting long for each one.
                if (p != null && !p.WaitForExit(wait)) wait = 15_000;
            }
            catch (Exception ex) { return (false, $"Aplikasi pencetak untuk {ext} gagal: {ex.Message}"); }
        }
        if (!printTo && !string.Equals(defaultPrinter, o.Printer, StringComparison.OrdinalIgnoreCase))
            return (true, $"Dikirim ke printer default {defaultPrinter} (aplikasi {ext} tidak bisa memilih printer).");
        return (true, $"Terkirim ke printer {o.Printer}.");
    }
}
