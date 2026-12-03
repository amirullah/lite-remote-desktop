using System.Security.Cryptography;
using System.Threading.Channels;
using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Tests;

public class FileNameSanitizerTests
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData(@"..\..\Windows\System32\evil.exe", "evil.exe")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"C:\Users\x\Desktop\a.txt", "a.txt")]
    [InlineData("..", "file")]
    [InlineData(".", "file")]
    [InlineData("", "file")]
    [InlineData(null, "file")]
    [InlineData("CON", "_CON")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("LPT1.log", "_LPT1.log")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("name. . .", "name")]
    [InlineData("tab\there.txt", "tab_here.txt")]
    [InlineData("C:", "C_")]
    [InlineData("file.txt:secret", "file.txt_secret")]
    public void Sanitize_ProducesSafeLeafName(string? input, string expected)
        => Assert.Equal(expected, FileNameSanitizer.Sanitize(input));

    [Fact]
    public void Sanitize_CapsLengthAndKeepsExtension()
    {
        var s = FileNameSanitizer.Sanitize(new string('a', 400) + ".docx");
        Assert.True(s.Length <= FileNameSanitizer.MaxLength);
        Assert.EndsWith(".docx", s);
    }

    [Fact]
    public void UniquePath_AppendsCounter()
    {
        var dir = Directory.CreateTempSubdirectory("lr-uniq").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
            File.WriteAllText(Path.Combine(dir, "a (1).txt"), "x");
            Assert.Equal(Path.Combine(dir, "a (2).txt"), FileNameSanitizer.UniquePath(dir, "a.txt"));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class FileTransferCodecTests
{
    [Fact]
    public void Offer_RoundTrips()
    {
        var m = FileTransferCodec.Offer(new FileOffer(7, 123456789012, "foto liburan.jpg"));
        Assert.Equal(MessageType.FileOffer, m.Type);
        Assert.Equal(new FileOffer(7, 123456789012, "foto liburan.jpg"), FileTransferCodec.ReadOffer(m.Span));
    }

    [Fact]
    public void ListResponse_RoundTrips()
    {
        var entries = new[] { new FileListEntry("Docs", @"C:\Users\u\Docs", true, 0, 0), new FileListEntry("a.txt", @"C:\Users\u\a.txt", false, 42, 1700000000) };
        var m = FileTransferCodec.ListResponse(new FileListResponse(3, true, "", @"C:\Users\u", "", entries));
        var back = FileTransferCodec.ReadListResponse(m.Span);
        Assert.Equal(3u, back.RequestId);
        Assert.Equal(entries, back.Entries);
    }

    [Fact]
    public void TruncatedPayload_IsInvalidData()
    {
        var m = FileTransferCodec.Offer(new FileOffer(1, 10, "x.bin"));
        Assert.Throws<InvalidDataException>(() => FileTransferCodec.ReadOffer(m.Span[..6]));
        Assert.Throws<InvalidDataException>(() => FileTransferCodec.ReadChunk(new byte[5]));
    }
}

public class FileTransferManagerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lr-ft").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Two managers connected by in-memory pipes; <paramref name="tamper"/> may rewrite messages A→B.</summary>
    private static (FileTransferManager A, FileTransferManager B, Task Pumps, CancellationTokenSource Cts) Pair(Func<Message, Message>? tamper = null)
    {
        var ab = Channel.CreateUnbounded<Message>();
        var ba = Channel.CreateUnbounded<Message>();
        var a = new FileTransferManager(m => { ab.Writer.TryWrite(tamper?.Invoke(m) ?? m); return ValueTask.CompletedTask; });
        var b = new FileTransferManager(m => { ba.Writer.TryWrite(m); return ValueTask.CompletedTask; });
        var cts = new CancellationTokenSource();
        async Task Pump(Channel<Message> ch, FileTransferManager target)
        {
            try { await foreach (var m in ch.Reader.ReadAllAsync(cts.Token)) await target.HandleAsync(m); }
            catch (OperationCanceledException) { }
        }
        return (a, b, Task.WhenAll(Pump(ab, b), Pump(ba, a)), cts);
    }

    [Fact]
    public async Task LargeFile_ReassemblesExactly_ThroughAckWindow()
    {
        var data = RandomNumberGenerator.GetBytes(10 * 1024 * 1024 + 12345);   // > WindowBytes: exercises backpressure
        var (a, b, pumps, cts) = Pair();
        var recvDir = Path.Combine(_dir, "in");
        b.ResolveIncoming = _ => IncomingDecision.Accept(recvDir);
        TransferStatus? recvFinal = null;
        b.StatusChanged += s => { if (s.IsFinished) recvFinal = s; };

        var result = await a.SendAsync(1, "big.bin", new MemoryStream(data), data.Length).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(TransferState.Completed, result.State);
        Assert.NotNull(recvFinal);
        Assert.Equal(TransferState.Completed, recvFinal!.State);
        Assert.Equal(Path.Combine(recvDir, "big.bin"), recvFinal.LocalPath);
        Assert.Equal(data, await File.ReadAllBytesAsync(recvFinal.LocalPath!));
        Assert.Empty(Directory.GetFiles(recvDir, "*.part"));
        cts.Cancel(); await pumps;
    }

    [Fact]
    public async Task HostileName_IsSanitized_AndExistingFileNotOverwritten()
    {
        var (a, b, pumps, cts) = Pair();
        b.ResolveIncoming = _ => IncomingDecision.Accept(_dir);
        File.WriteAllText(Path.Combine(_dir, "evil.txt"), "original");

        var r = await a.SendAsync(2, @"..\..\evil.txt", new MemoryStream(new byte[] { 1, 2, 3 }), 3);

        Assert.Equal(TransferState.Completed, r.State);
        Assert.Equal("original", File.ReadAllText(Path.Combine(_dir, "evil.txt")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(_dir, "evil (1).txt")));
        cts.Cancel(); await pumps;
    }

    [Fact]
    public async Task CorruptedChunk_FailsHashCheck_AndLeavesNoFile()
    {
        // Flip one byte of the first chunk's data in transit.
        var (a, b, pumps, cts) = Pair(m =>
        {
            if (m.Type != MessageType.FileChunk) return m;
            var copy = m.Payload.ToArray();
            copy[12] ^= 0xFF;
            return new Message(m.Type, copy);
        });
        b.ResolveIncoming = _ => IncomingDecision.Accept(_dir);

        var r = await a.SendAsync(3, "x.bin", new MemoryStream(new byte[1000]), 1000).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TransferState.Failed, r.State);
        Assert.Empty(Directory.GetFiles(_dir));
        cts.Cancel(); await pumps;
    }

    [Fact]
    public async Task UnsolicitedOffer_RejectedWhenNoPolicy()
    {
        var (a, b, pumps, cts) = Pair();   // b.ResolveIncoming == null (viewer behaviour)
        var r = await a.SendAsync(4, "x.bin", new MemoryStream(new byte[10]), 10).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TransferState.Failed, r.State);
        Assert.Empty(Directory.GetFiles(_dir));
        cts.Cancel(); await pumps;
    }

    [Fact]
    public async Task ExpectedDownload_IsAccepted_WithoutPolicy()
    {
        var (a, b, pumps, cts) = Pair();
        b.ExpectIncoming(9, _dir);
        var r = await a.SendAsync(9, "dl.txt", new MemoryStream(new byte[] { 65 }), 1).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TransferState.Completed, r.State);
        Assert.True(File.Exists(Path.Combine(_dir, "dl.txt")));
        cts.Cancel(); await pumps;
    }

    [Fact]
    public async Task OversizedOffer_AndUnknownChunk_AreRejectedOrIgnored()
    {
        var sent = new List<Message>();
        var m = new FileTransferManager(x => { sent.Add(x); return ValueTask.CompletedTask; })
        { ResolveIncoming = _ => IncomingDecision.Accept(_dir) };

        await m.HandleAsync(FileTransferCodec.Offer(new FileOffer(5, FileTransferProtocol.MaxFileSize + 1, "huge.iso")));
        var answer = FileTransferCodec.ReadAnswer(sent.Single(s => s.Type == MessageType.FileAnswer).Span);
        Assert.False(answer.Accept);

        sent.Clear();
        await m.HandleAsync(FileTransferCodec.Chunk(777, 0, new byte[10]));   // unknown id
        await m.HandleAsync(new Message(MessageType.FileChunk, new byte[3])); // malformed
        Assert.Empty(sent);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task OutOfOrderChunk_FailsTransfer()
    {
        var sent = new List<Message>();
        var m = new FileTransferManager(x => { sent.Add(x); return ValueTask.CompletedTask; })
        { ResolveIncoming = _ => IncomingDecision.Accept(_dir) };
        await m.HandleAsync(FileTransferCodec.Offer(new FileOffer(6, 100, "a.bin")));
        await m.HandleAsync(FileTransferCodec.Chunk(6, 50, new byte[10]));   // gap: expected offset 0
        Assert.Contains(sent, s => s.Type == MessageType.FileCancel);
        Assert.Empty(Directory.GetFiles(_dir));
    }
}
