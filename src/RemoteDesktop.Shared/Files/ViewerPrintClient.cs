using System.Collections.Concurrent;
using System.IO;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Files;

/// <summary>Outcome of a print job as seen by the viewer.</summary>
public sealed record PrintOutcome(bool Ok, string Message);

/// <summary>
/// Viewer side of "print on the PC" (messages 60..63). Lists the host's printers and runs a job:
/// PrintRequest → wait for Ready → upload the document through <see cref="ViewerFileClient"/> with the
/// same id → wait for the Final verdict. Shared by the MAUI app (sheet + Android PrintService).
/// </summary>
public sealed class ViewerPrintClient : IDisposable
{
    private readonly Func<Message, ValueTask> _send;
    private readonly ViewerFileClient _files;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<PrinterListResponse>> _lists = new();
    private readonly ConcurrentDictionary<uint, Job> _jobs = new();
    private int _nextReq;

    private sealed class Job
    {
        public readonly TaskCompletionSource<PrintJobResult> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<PrintJobResult> Final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>True when the host advertised <see cref="ProtocolInfo.FeaturePrint"/> (and file transfer).</summary>
    public bool HostSupported { get; }

    public ViewerPrintClient(Func<Message, ValueTask> send, int hostFeatures, ViewerFileClient files)
    {
        _send = send;
        _files = files;
        HostSupported = (hostFeatures & ProtocolInfo.FeaturePrint) != 0 && files.HostSupported;
    }

    public const string NotSupportedMessage = "PC ini belum mendukung cetak — perbarui LiteRemote Host di PC tersebut.";

    /// <summary>Route an inbound message; returns false if it isn't a print message.</summary>
    public bool Handle(Message msg)
    {
        if (!PrintProtocol.IsPrintMessage(msg.Type)) return false;
        try
        {
            switch (msg.Type)
            {
                case MessageType.PrinterListResponse:
                {
                    var r = PrintCodec.ReadListResponse(msg.Span);
                    if (_lists.TryRemove(r.RequestId, out var tcs)) tcs.TrySetResult(r);
                    break;
                }
                case MessageType.PrintResult:
                {
                    var r = PrintCodec.ReadResult(msg.Span);
                    if (!_jobs.TryGetValue(r.JobId, out var job)) break;
                    if (r.Stage == PrintStage.Ready) job.Ready.TrySetResult(r);
                    else { job.Ready.TrySetResult(r); job.Final.TrySetResult(r); }
                    break;
                }
            }
        }
        catch (InvalidDataException) { }
        return true;
    }

    /// <summary>The host's printers, default first.</summary>
    public async Task<PrinterListResponse> ListPrintersAsync(CancellationToken ct = default)
    {
        uint id = (uint)Interlocked.Increment(ref _nextReq);
        if (!HostSupported) return new PrinterListResponse(id, false, NotSupportedMessage, Array.Empty<PrinterEntry>());
        var tcs = new TaskCompletionSource<PrinterListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lists[id] = tcs;
        try
        {
            await _send(PrintCodec.ListRequest(new PrinterListRequest(id))).ConfigureAwait(false);
            var r = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            var sorted = r.Printers.OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            return r with { Printers = sorted };
        }
        catch (TimeoutException)
        {
            return new PrinterListResponse(id, false, "Host tidak merespons.", Array.Empty<PrinterEntry>());
        }
        finally { _lists.TryRemove(id, out _); }
    }

    /// <summary>
    /// Upload <paramref name="source"/> and print it. Upload progress arrives through
    /// <paramref name="progress"/> (0..1). Never throws for print/transfer errors; disposes the stream.
    /// </summary>
    public async Task<PrintOutcome> PrintAsync(Stream source, long size, string fileName, string printer, int copies,
        bool color, bool duplex, string paper, Action<double>? progress = null, CancellationToken ct = default)
    {
        if (!HostSupported) { source.Dispose(); return new PrintOutcome(false, NotSupportedMessage); }
        if (size > PrintProtocol.MaxPrintFileSize) { source.Dispose(); return new PrintOutcome(false, "File terlalu besar untuk dicetak (maks 512 MB)."); }

        uint id = _files.Transfers.NextId();
        var job = new Job();
        _jobs[id] = job;
        void OnStatus(TransferStatus s) { if (s.Id == id && s.Direction == TransferDirection.Outgoing) progress?.Invoke(s.Fraction); }
        try
        {
            await _send(PrintCodec.Request(new PrintJobRequest(id, printer, copies, color, duplex, paper ?? "",
                FileNameSanitizer.Sanitize(fileName)))).ConfigureAwait(false);
            var ready = await job.Ready.Task.WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (ready.Stage == PrintStage.Final || !ready.Ok)
            {
                source.Dispose();
                return new PrintOutcome(false, ready.Message.Length > 0 ? ready.Message : "Ditolak host.");
            }

            _files.StatusChanged += OnStatus;
            var st = await _files.Transfers.SendAsync(id, fileName, source, size, ct).ConfigureAwait(false);
            if (st.State != TransferState.Completed)
            {
                // The host may already have reported a precise reason.
                if (job.Final.Task.IsCompleted) return ToOutcome(job.Final.Task.Result);
                return new PrintOutcome(false, "Gagal mengirim file: " + st.Message);
            }
            // Rendering + spooling a long PDF can take a while.
            var final = await job.Final.Task.WaitAsync(TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
            return ToOutcome(final);
        }
        catch (TimeoutException) { source.Dispose(); return new PrintOutcome(false, "Host tidak merespons."); }
        catch (OperationCanceledException) { source.Dispose(); return new PrintOutcome(false, "Dibatalkan."); }
        catch (Exception ex) { source.Dispose(); return new PrintOutcome(false, ex.Message); }
        finally
        {
            _files.StatusChanged -= OnStatus;
            _jobs.TryRemove(id, out _);
        }
    }

    private static PrintOutcome ToOutcome(PrintJobResult r) =>
        new(r.Ok, r.Message.Length > 0 ? r.Message : (r.Ok ? "Terkirim ke printer." : "Gagal mencetak."));

    public void Dispose()
    {
        foreach (var t in _lists.Values) t.TrySetCanceled();
        foreach (var j in _jobs.Values) { j.Ready.TrySetCanceled(); j.Final.TrySetCanceled(); }
    }
}
