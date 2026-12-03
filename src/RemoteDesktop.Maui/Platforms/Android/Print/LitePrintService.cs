using System.Collections.Concurrent;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Print;
using Android.PrintServices;
using PrintJob = Android.PrintServices.PrintJob;
using RemoteDesktop.Maui.Services;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Maui.Printing;

/// <summary>
/// Android print service: every app's Print dialog lists the PC's printers as "&lt;printer&gt; (LiteRemote)".
/// Discovery and jobs go through <see cref="PrintBridge"/> (the open session, or a short background
/// connection to the most recently used reachable saved PC). Android hands us the final PDF (page range,
/// layout already applied); we upload it and ask the host to print it with copies / colour / duplex /
/// paper. The user enables the service once in Settings ▸ Printing.
/// </summary>
[Service(Name = "com.literemote.viewer.LitePrintService", Exported = true, Label = "LiteRemote",
    Permission = "android.permission.BIND_PRINT_SERVICE")]
[IntentFilter(new[] { "android.printservice.PrintService" })]
[MetaData("android.printservice", Resource = "@xml/printservice")]
public sealed class LitePrintService : PrintService
{
    internal static readonly Handler Main = new(Looper.MainLooper!);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _jobs = new();

    /// <summary>Last printer list (shared by discovery sessions; refreshed on every discovery).</summary>
    internal static List<PrinterEntry> Cached = new();
    internal static string CachedHost = "";

    protected override PrinterDiscoverySession? OnCreatePrinterDiscoverySession() => new Discovery(this);

    protected override void OnRequestCancelPrintJob(PrintJob? printJob)
    {
        if (printJob is null) return;
        var key = printJob.Id?.ToString() ?? "";
        if (_jobs.TryRemove(key, out var cts)) cts.Cancel();
        if (!printJob.IsCancelled && !printJob.IsCompleted && !printJob.IsFailed) printJob.Cancel();
    }

    protected override void OnPrintJobQueued(PrintJob? job)
    {
        if (job is null) return;
        if (!job.Start()) return;

        var info = job.Info;
        var attrs = info?.Attributes;
        string printer = info?.PrinterId?.LocalId ?? "";
        int copies = Math.Clamp(info?.Copies ?? 1, PrintProtocol.MinCopies, PrintProtocol.MaxCopies);
        bool color = attrs?.ColorMode == PrintColorMode.Color;
        bool duplex = OperatingSystem.IsAndroidVersionAtLeast(23) && attrs is not null && attrs.DuplexMode != DuplexMode.None;
        string paper = MapPaper(attrs?.GetMediaSize()?.Id);
        string name = job.Document?.Info?.Name ?? "dokumen";
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) name += ".pdf";

        // Copy the spooled PDF now: the descriptor is only valid while the job is being processed.
        string tmp = Path.Combine(CacheDir!.AbsolutePath, "print-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            using var pfd = job.Document?.Data ?? throw new IOException("Dokumen kosong.");
            using var input = new Java.IO.FileInputStream(pfd.FileDescriptor);
            using var output = File.Create(tmp);
            var buf = new byte[64 * 1024];
            int n;
            while ((n = input.Read(buf)) > 0) output.Write(buf, 0, n);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            job.Fail("Gagal membaca dokumen: " + ex.Message);
            return;
        }

        var key = job.Id?.ToString() ?? Guid.NewGuid().ToString();
        var cts = new CancellationTokenSource();
        _jobs[key] = cts;
        _ = Task.Run(async () =>
        {
            string? error = null;
            string host = "";
            PrintBridge.Lease? lease = null;
            try
            {
                var (l, err) = await PrintBridge.AcquireAsync(cts.Token);
                lease = l;
                if (l is null) error = err;
                else
                {
                    host = l.HostName;
                    var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
                    var r = await l.Client.PrintAsync(fs, fs.Length, name, printer, copies, color, duplex, paper, null, cts.Token);
                    if (!r.Ok) error = r.Message;
                }
            }
            catch (System.OperationCanceledException) { error = "Dibatalkan."; }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                if (lease != null) PrintBridge.Release(lease);
                try { File.Delete(tmp); } catch { }
                _jobs.TryRemove(key, out _);
            }

            Main.Post(() =>
            {
                try
                {
                    if (job.IsCancelled || job.IsCompleted || job.IsFailed) return;
                    if (cts.IsCancellationRequested) job.Cancel();
                    else if (error is null) job.Complete();
                    else job.Fail(error);
                }
                catch { }
            });
        });
    }

    private static string MapPaper(string? mediaId) => mediaId switch
    {
        "ISO_A4" => "A4",
        "NA_LETTER" => "Letter",
        "NA_LEGAL" => "Legal",
        "ISO_A5" => "A5",
        "ISO_A3" => "A3",
        _ => "",
    };

    internal static PrinterInfo BuildPrinter(PrintService service, PrinterEntry p)
    {
        var id = service.GeneratePrinterId(p.Name)!;
        var caps = new PrinterCapabilitiesInfo.Builder(id)
            .AddMediaSize(PrintAttributes.MediaSize.IsoA4!, true)!
            .AddMediaSize(PrintAttributes.MediaSize.NaLetter!, false)!
            .AddMediaSize(PrintAttributes.MediaSize.NaLegal!, false)!
            .AddMediaSize(PrintAttributes.MediaSize.IsoA5!, false)!
            .AddMediaSize(PrintAttributes.MediaSize.IsoA3!, false)!
            .AddResolution(new PrintAttributes.Resolution("r300", "300 dpi", 300, 300), true)!
            .SetMinMargins(PrintAttributes.Margins.NoMargins!)!
            .SetColorModes((int)(p.SupportsColor ? PrintColorMode.Color | PrintColorMode.Monochrome : PrintColorMode.Monochrome),
                (int)(p.SupportsColor ? PrintColorMode.Color : PrintColorMode.Monochrome))!;
        if (OperatingSystem.IsAndroidVersionAtLeast(23))
            caps.SetDuplexModes(p.SupportsDuplex ? DuplexMode.None | DuplexMode.LongEdge | DuplexMode.ShortEdge : DuplexMode.None, DuplexMode.None);
        var builder = new PrinterInfo.Builder(id, $"{p.Name} (LiteRemote)", PrinterStatus.Idle)
            .SetCapabilities(caps.Build())!;
        if (p.IsDefault) builder.SetDescription("Printer default PC" + (CachedHost.Length > 0 ? " · " + CachedHost : ""));
        else if (CachedHost.Length > 0) builder.SetDescription(CachedHost);
        return builder.Build()!;
    }

    private sealed class Discovery : PrinterDiscoverySession
    {
        private readonly LitePrintService _service;
        private CancellationTokenSource? _cts;
        private bool _destroyed;

        public Discovery(LitePrintService service) => _service = service;

        public override void OnStartPrinterDiscovery(IList<PrinterId> priorityList)
        {
            if (Cached.Count > 0) Publish(Cached);
            _cts?.Cancel();
            var cts = _cts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                var (lease, _) = await PrintBridge.AcquireAsync(cts.Token).ConfigureAwait(false);
                if (lease is null) return;
                try
                {
                    var r = await lease.Client.ListPrintersAsync(cts.Token).ConfigureAwait(false);
                    if (!r.Ok) return;
                    Cached = r.Printers.ToList();
                    CachedHost = lease.HostName;
                    Main.Post(() => { if (!_destroyed) Publish(Cached); });
                }
                catch { }
                finally { PrintBridge.Release(lease); }
            });
        }

        private void Publish(List<PrinterEntry> printers)
        {
            try
            {
                var infos = printers.Select(p => BuildPrinter(_service, p)).ToList();
                // Drop printers that vanished on the PC.
                var keep = new HashSet<string>(infos.Select(i => i.Id!.LocalId!));
                var stale = Printers.Where(p => p.Id?.LocalId is { } id && !keep.Contains(id)).Select(p => p.Id!).ToList();
                if (stale.Count > 0) RemovePrinters(stale);
                AddPrinters(infos);
            }
            catch { }
        }

        public override void OnStopPrinterDiscovery() => _cts?.Cancel();
        public override void OnValidatePrinters(IList<PrinterId> printerIds) { }
        public override void OnStartPrinterStateTracking(PrinterId printerId)
        {
            // Capabilities were supplied at discovery; re-publish so the spooler has them.
            var p = Cached.FirstOrDefault(x => x.Name == printerId.LocalId);
            if (p != null) AddPrinters(new List<PrinterInfo> { BuildPrinter(_service, p) });
        }
        public override void OnStopPrinterStateTracking(PrinterId printerId) { }
        public override void OnDestroy() { _destroyed = true; _cts?.Cancel(); }
    }
}

/// <summary>Opens Android's Settings ▸ Printing so the user can enable the LiteRemote print service.</summary>
public static class PrintSettings
{
    public static void Open()
    {
        var intent = new Intent(Android.Provider.Settings.ActionPrintSettings);
        intent.AddFlags(ActivityFlags.NewTask);
        Android.App.Application.Context.StartActivity(intent);
    }
}
