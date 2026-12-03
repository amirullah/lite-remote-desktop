using System.IO;
using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;
using Xunit;

namespace RemoteDesktop.Shared.Tests;

/// <summary>End-to-end print flow between a ViewerPrintClient and a minimal fake host (in memory).</summary>
public class PrintFlowTests
{
    private sealed class FakeHost
    {
        public readonly FileTransferManager Files;
        public Func<Message, ValueTask> ToViewer = _ => ValueTask.CompletedTask;
        public readonly string Dir = Path.Combine(Path.GetTempPath(), "lr-print-test-" + Guid.NewGuid().ToString("N"));
        public readonly PrinterEntry[] Printers = { new("Office", true, true, true) };
        private readonly HashSet<uint> _jobs = new();
        public string? PrintedPath;
        public byte[]? PrintedBytes;

        public FakeHost()
        {
            Files = new FileTransferManager(m => ToViewer(m))
            {
                ResolveIncoming = o => _jobs.Contains(o.Id) ? IncomingDecision.Accept(Dir) : IncomingDecision.Reject("no"),
            };
            Files.StatusChanged += s =>
            {
                if (s.State == TransferState.Completed && s.LocalPath != null)
                {
                    PrintedPath = s.LocalPath;
                    PrintedBytes = File.ReadAllBytes(s.LocalPath);
                    _ = ToViewer(PrintCodec.Result(new PrintJobResult(s.Id, PrintStage.Final, true, "Terkirim ke printer Office")));
                }
            };
        }

        public async ValueTask Receive(Message m)
        {
            if (FileTransferManager.IsFileMessage(m.Type)) { await Files.HandleAsync(m); return; }
            switch (m.Type)
            {
                case MessageType.PrinterListRequest:
                    var lr = PrintCodec.ReadListRequest(m.Span);
                    await ToViewer(PrintCodec.ListResponse(new PrinterListResponse(lr.RequestId, true, "", Printers)));
                    break;
                case MessageType.PrintRequest:
                    var req = PrintCodec.ReadRequest(m.Span);
                    var err = PrintProtocol.Validate(req, Printers);
                    if (err is null) _jobs.Add(req.JobId);
                    await ToViewer(PrintCodec.Result(err is null
                        ? new PrintJobResult(req.JobId, PrintStage.Ready, true, "")
                        : new PrintJobResult(req.JobId, PrintStage.Final, false, err)));
                    break;
            }
        }
    }

    private static Func<Message, ValueTask> Pipe(Func<Message, ValueTask> deliver)
    {
        var ch = System.Threading.Channels.Channel.CreateUnbounded<Message>();
        _ = Task.Run(async () => { await foreach (var m in ch.Reader.ReadAllAsync()) await deliver(m); });
        return m => { ch.Writer.TryWrite(m); return ValueTask.CompletedTask; };
    }

    private static (ViewerPrintClient print, FakeHost host) Wire(int features)
    {
        var host = new FakeHost();
        ViewerFileClient? files = null;
        ViewerPrintClient? print = null;
        // Deliver asynchronously but IN ORDER (like a real socket), avoiding re-entrancy.
        Func<Message, ValueTask> toHost = Pipe(m => host.Receive(m));
        files = new ViewerFileClient(toHost, features);
        print = new ViewerPrintClient(toHost, features, files);
        host.ToViewer = Pipe(async m => { if (!print.Handle(m)) await files.HandleAsync(m); });
        return (print, host);
    }

    [Fact]
    public async Task Lists_And_Prints()
    {
        var (print, host) = Wire(ProtocolInfo.FeatureFileTransfer | ProtocolInfo.FeaturePrint);
        try
        {
            var list = await print.ListPrintersAsync();
            Assert.True(list.Ok);
            Assert.Equal("Office", Assert.Single(list.Printers).Name);

            var data = new byte[300_000];
            new Random(1).NextBytes(data);
            double lastProgress = 0;
            var r = await print.PrintAsync(new MemoryStream(data), data.Length, "doc.pdf", "Office", 2, true, true, "A4", p => lastProgress = p);
            Assert.True(r.Ok, r.Message);
            Assert.Equal("Terkirim ke printer Office", r.Message);
            Assert.Equal(data, host.PrintedBytes);
            Assert.Equal(1.0, lastProgress, 3);
        }
        finally { try { Directory.Delete(host.Dir, true); } catch { } }
    }

    [Fact]
    public async Task Unknown_Printer_Is_Refused_Before_Upload()
    {
        var (print, host) = Wire(ProtocolInfo.FeatureFileTransfer | ProtocolInfo.FeaturePrint);
        var r = await print.PrintAsync(new MemoryStream(new byte[10]), 10, "doc.pdf", "Nope", 1, false, false, "", null);
        Assert.False(r.Ok);
        Assert.Contains("tidak ditemukan", r.Message);
        Assert.Null(host.PrintedPath);
    }

    [Fact]
    public async Task Old_Host_Without_Feature_Bit_Is_Reported()
    {
        var (print, _) = Wire(ProtocolInfo.FeatureFileTransfer);
        Assert.False(print.HostSupported);
        var r = await print.PrintAsync(new MemoryStream(new byte[10]), 10, "doc.pdf", "Office", 1, false, false, "", null);
        Assert.False(r.Ok);
        Assert.Equal(ViewerPrintClient.NotSupportedMessage, r.Message);
    }
}
