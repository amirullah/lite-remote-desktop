using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Files;

public enum TransferDirection { Outgoing, Incoming }
public enum TransferState { Waiting, Running, Completed, Failed, Cancelled }

/// <summary>Snapshot of one transfer for progress UI.</summary>
public sealed record TransferStatus(uint Id, TransferDirection Direction, string Name, long Total, long Done,
    TransferState State, string Message, string? LocalPath)
{
    public bool IsFinished => State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;
    public double Fraction => Total <= 0 ? (State == TransferState.Completed ? 1 : 0) : Math.Clamp((double)Done / Total, 0, 1);
}

/// <summary>Where an incoming file may be written, or why it is refused.</summary>
public sealed record IncomingDecision(string? Directory, string? RejectReason)
{
    public static IncomingDecision Accept(string dir) => new(dir, null);
    public static IncomingDecision Reject(string reason) => new(null, reason);
}

/// <summary>
/// Symmetric, transport-agnostic file-transfer engine used by the host and every viewer. One instance per
/// authenticated session. Feed it inbound 50..59 messages via <see cref="HandleAsync"/>; it sends through
/// the supplied delegate. Sending is windowed (≤ <see cref="FileTransferProtocol.WindowBytes"/> un-acked)
/// and chunks travel on the channel's low-priority bulk lane, so input/keepalive and video are never
/// starved. Receiving writes to a <c>.part</c> file and renames only after the SHA-256 matches.
/// </summary>
public sealed class FileTransferManager : IDisposable
{
    private readonly Func<Message, ValueTask> _send;
    private readonly ConcurrentDictionary<uint, Outgoing> _out = new();
    private readonly ConcurrentDictionary<uint, Incoming> _in = new();
    private readonly ConcurrentDictionary<uint, string> _expected = new();   // viewer-requested downloads → dir
    private volatile bool _disposed;

    /// <summary>Decides unsolicited offers (host: uploads). Null = refuse every unsolicited offer.</summary>
    public Func<FileOffer, IncomingDecision>? ResolveIncoming { get; set; }

    /// <summary>Raised (on a worker thread) whenever a transfer's progress or state changes.</summary>
    public event Action<TransferStatus>? StatusChanged;

    public TimeSpan AnswerTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public FileTransferManager(Func<Message, ValueTask> send) => _send = send;

    public static bool IsFileMessage(MessageType t) => (byte)t >= 50 && (byte)t <= 59;

    /// <summary>Accept the host's offer for <paramref name="id"/> (a download we asked for) into <paramref name="directory"/>.</summary>
    public void ExpectIncoming(uint id, string directory) => _expected[id] = directory;

    private int _nextId = Random.Shared.Next(1, 1 << 20);
    public uint NextId() => (uint)Interlocked.Increment(ref _nextId);

    // =====================================================================================
    // sending
    // =====================================================================================

    private sealed class Outgoing
    {
        public required string Name;
        public required long Size;
        public readonly TaskCompletionSource<FileAnswer> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<FileResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SemaphoreSlim AckSignal = new(0, int.MaxValue);
        public readonly CancellationTokenSource Cts = new();
        public long Acked;
        public string? PeerCancelReason;
    }

    /// <summary>
    /// Offer and stream <paramref name="source"/> to the peer. Returns the final status. Never throws for
    /// transfer errors (they are reported as Failed/Cancelled); disposes <paramref name="source"/>.
    /// </summary>
    public async Task<TransferStatus> SendAsync(uint id, string name, Stream source, long size, CancellationToken ct = default)
    {
        name = FileNameSanitizer.Sanitize(name);
        var o = new Outgoing { Name = name, Size = size };
        if (size < 0 || size > FileTransferProtocol.MaxFileSize)
        {
            source.Dispose();
            return Report(Fail(id, TransferDirection.Outgoing, name, size, 0, TransferState.Failed, "File terlalu besar (maks 4 GB)."));
        }
        if (!_out.TryAdd(id, o))
        {
            source.Dispose();
            return Report(Fail(id, TransferDirection.Outgoing, name, size, 0, TransferState.Failed, "ID transfer sudah dipakai."));
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, o.Cts.Token);
        var token = linked.Token;
        long sent = 0;
        try
        {
            Report(new TransferStatus(id, TransferDirection.Outgoing, name, size, 0, TransferState.Waiting, "Menunggu penerima…", null));
            await _send(FileTransferCodec.Offer(new FileOffer(id, size, name))).ConfigureAwait(false);

            var answer = await o.Answer.Task.WaitAsync(AnswerTimeout, token).ConfigureAwait(false);
            if (!answer.Accept)
                return Report(Fail(id, TransferDirection.Outgoing, name, size, 0, TransferState.Failed,
                    string.IsNullOrEmpty(answer.Reason) ? "Ditolak penerima." : answer.Reason));

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[FileTransferProtocol.ChunkSize];
            long lastReport = 0;
            while (sent < size)
            {
                // Backpressure: wait for acks while the window is full.
                while (sent - Interlocked.Read(ref o.Acked) >= FileTransferProtocol.WindowBytes)
                    await o.AckSignal.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);

                int want = (int)Math.Min(buf.Length, size - sent);
                int n = await source.ReadAsync(buf.AsMemory(0, want), token).ConfigureAwait(false);
                if (n <= 0) throw new IOException("File berubah/terpotong saat dibaca.");
                sha.AppendData(buf, 0, n);
                await _send(FileTransferCodec.Chunk(id, sent, buf.AsSpan(0, n))).ConfigureAwait(false);
                sent += n;
                if (sent - lastReport >= 256 * 1024 || sent == size)
                {
                    lastReport = sent;
                    Report(new TransferStatus(id, TransferDirection.Outgoing, name, size, sent, TransferState.Running, "", null));
                }
            }

            await _send(FileTransferCodec.Done(new FileDone(id, sha.GetHashAndReset()))).ConfigureAwait(false);
            // The receiver verifies + renames; give big files time to drain through the window.
            var result = await o.Result.Task.WaitAsync(TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
            return Report(new TransferStatus(id, TransferDirection.Outgoing, name, size, size,
                result.Ok ? TransferState.Completed : TransferState.Failed,
                result.Ok ? "Selesai" : (result.Message.Length > 0 ? result.Message : "Gagal di penerima."), null));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            if (o.PeerCancelReason is { } why)
                return Report(Fail(id, TransferDirection.Outgoing, name, size, sent, TransferState.Failed, why));
            await TrySendAsync(FileTransferCodec.Cancel(new FileCancel(id, "Dibatalkan pengirim."))).ConfigureAwait(false);
            return Report(Fail(id, TransferDirection.Outgoing, name, size, sent,
                ex is TimeoutException ? TransferState.Failed : TransferState.Cancelled,
                ex is TimeoutException ? "Penerima tidak merespons." : "Dibatalkan."));
        }
        catch (Exception ex)
        {
            await TrySendAsync(FileTransferCodec.Cancel(new FileCancel(id, "Pengirim gagal membaca file."))).ConfigureAwait(false);
            return Report(Fail(id, TransferDirection.Outgoing, name, size, sent, TransferState.Failed, ex.Message));
        }
        finally
        {
            _out.TryRemove(id, out _);
            source.Dispose();
            o.Cts.Dispose();
        }
    }

    /// <summary>Cancel a transfer in either direction (local user action).</summary>
    public void Cancel(uint id)
    {
        if (_out.TryGetValue(id, out var o)) { try { o.Cts.Cancel(); } catch { } }
        if (_in.TryRemove(id, out var i))
        {
            i.Abort();
            _ = TrySendAsync(FileTransferCodec.Cancel(new FileCancel(id, "Dibatalkan penerima.")));
            Report(Fail(id, TransferDirection.Incoming, i.Name, i.Size, i.Received, TransferState.Cancelled, "Dibatalkan."));
        }
        _expected.TryRemove(id, out _);
    }

    // =====================================================================================
    // receiving
    // =====================================================================================

    private sealed class Incoming
    {
        public required string Name;
        public required long Size;
        public required string Directory;
        public required string PartPath;
        public required FileStream Stream;
        public readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Received;
        public long LastAck;
        public long LastReport;

        public void Abort()
        {
            try { Stream.Dispose(); } catch { }
            try { File.Delete(PartPath); } catch { }
            Hash.Dispose();
        }
    }

    /// <summary>Process one inbound file-transfer message. Unknown ids are ignored; malformed input fails only that transfer.</summary>
    public async Task HandleAsync(Message msg)
    {
        if (_disposed) return;
        try
        {
            switch (msg.Type)
            {
                case MessageType.FileOffer: await OnOfferAsync(FileTransferCodec.ReadOffer(msg.Span)).ConfigureAwait(false); break;
                case MessageType.FileChunk: await OnChunkAsync(new ReadOnlyMemory<byte>(msg.Payload, 0, msg.Length)).ConfigureAwait(false); break;
                case MessageType.FileDone: await OnDoneAsync(FileTransferCodec.ReadDone(msg.Span)).ConfigureAwait(false); break;
                case MessageType.FileAnswer:
                {
                    var a = FileTransferCodec.ReadAnswer(msg.Span);
                    if (_out.TryGetValue(a.Id, out var o)) o.Answer.TrySetResult(a);
                    break;
                }
                case MessageType.FileAck:
                {
                    var a = FileTransferCodec.ReadAck(msg.Span);
                    if (_out.TryGetValue(a.Id, out var o) && a.Received >= 0 && a.Received <= o.Size)
                    {
                        long prev = Interlocked.Read(ref o.Acked);
                        if (a.Received > prev) Interlocked.Exchange(ref o.Acked, a.Received);
                        o.AckSignal.Release();
                    }
                    break;
                }
                case MessageType.FileResult:
                {
                    var r = FileTransferCodec.ReadResult(msg.Span);
                    if (_out.TryGetValue(r.Id, out var o)) o.Result.TrySetResult(r);
                    break;
                }
                case MessageType.FileCancel:
                {
                    var c = FileTransferCodec.ReadCancel(msg.Span);
                    if (_out.TryGetValue(c.Id, out var o))
                    {
                        o.PeerCancelReason = string.IsNullOrEmpty(c.Reason) ? "Dibatalkan oleh pihak lain." : c.Reason;
                        try { o.Cts.Cancel(); } catch { }
                    }
                    if (_in.TryRemove(c.Id, out var i))
                    {
                        i.Abort();
                        Report(Fail(c.Id, TransferDirection.Incoming, i.Name, i.Size, i.Received, TransferState.Cancelled,
                            string.IsNullOrEmpty(c.Reason) ? "Dibatalkan oleh pihak lain." : c.Reason));
                    }
                    else if (_expected.TryRemove(c.Id, out _))
                    {
                        // A download we requested was refused before it started (bad path, no access…).
                        Report(Fail(c.Id, TransferDirection.Incoming, "", 0, 0, TransferState.Failed,
                            string.IsNullOrEmpty(c.Reason) ? "Ditolak." : c.Reason));
                    }
                    break;
                }
            }
        }
        catch (InvalidDataException) { /* malformed peer message: ignore */ }
        // A transfer cancelled/disposed on another thread while its chunk was in flight: that transfer
        // is already gone — never let it tear down the whole session (video/input share this loop).
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }

    private async Task OnOfferAsync(FileOffer offer)
    {
        string name = FileNameSanitizer.Sanitize(offer.Name);

        async Task Refuse(string reason)
        {
            await TrySendAsync(FileTransferCodec.Answer(new FileAnswer(offer.Id, false, reason))).ConfigureAwait(false);
            Report(Fail(offer.Id, TransferDirection.Incoming, name, offer.Size, 0, TransferState.Failed, reason));
        }

        if (_in.ContainsKey(offer.Id)) { await TrySendAsync(FileTransferCodec.Answer(new FileAnswer(offer.Id, false, "ID transfer sudah dipakai."))).ConfigureAwait(false); return; }
        if (offer.Size < 0 || offer.Size > FileTransferProtocol.MaxFileSize) { await Refuse("File terlalu besar (maks 4 GB).").ConfigureAwait(false); return; }
        IncomingDecision decision;
        // Downloads we asked for are always taken (the user chose them; the count is bounded by their
        // own requests). The concurrency cap only guards unsolicited offers.
        if (_expected.TryRemove(offer.Id, out var dir)) decision = IncomingDecision.Accept(dir);
        else if (_in.Count >= FileTransferProtocol.MaxConcurrentIncoming) { await Refuse("Terlalu banyak transfer berjalan.").ConfigureAwait(false); return; }
        else if (ResolveIncoming is { } resolve)
        {
            try { decision = resolve(offer with { Name = name }); }
            catch (Exception ex) { decision = IncomingDecision.Reject(ex.Message); }
        }
        else decision = IncomingDecision.Reject("Penerima tidak menerima file.");

        if (decision.Directory is null) { await Refuse(decision.RejectReason ?? "Ditolak.").ConfigureAwait(false); return; }

        Incoming inc;
        try
        {
            Directory.CreateDirectory(decision.Directory);
            string part = Path.Combine(decision.Directory, $"{name}.{offer.Id:x8}.part");
            var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            inc = new Incoming { Name = name, Size = offer.Size, Directory = decision.Directory, PartPath = part, Stream = fs };
        }
        catch (Exception ex) { await Refuse("Tidak bisa menulis file: " + ex.Message).ConfigureAwait(false); return; }

        _in[offer.Id] = inc;
        await TrySendAsync(FileTransferCodec.Answer(new FileAnswer(offer.Id, true, ""))).ConfigureAwait(false);
        Report(new TransferStatus(offer.Id, TransferDirection.Incoming, name, offer.Size, 0, TransferState.Running, "", null));
    }

    private async Task OnChunkAsync(ReadOnlyMemory<byte> payload)
    {
        var (id, offset, data) = FileTransferCodec.ReadChunk(payload);
        if (!_in.TryGetValue(id, out var inc)) return;   // unknown / already cancelled: ignore
        if (offset != inc.Received || data.Length > FileTransferProtocol.ChunkSize || inc.Received + data.Length > inc.Size)
        {
            await FailIncomingAsync(id, inc, "Data transfer tidak valid.").ConfigureAwait(false);
            return;
        }
        try
        {
            await inc.Stream.WriteAsync(data).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await FailIncomingAsync(id, inc, "Gagal menulis: " + ex.Message).ConfigureAwait(false);
            return;
        }
        inc.Hash.AppendData(data.Span);
        inc.Received += data.Length;
        if (inc.Received - inc.LastAck >= FileTransferProtocol.AckEvery || inc.Received == inc.Size)
        {
            inc.LastAck = inc.Received;
            await TrySendAsync(FileTransferCodec.Ack(new FileAck(id, inc.Received))).ConfigureAwait(false);
        }
        if (inc.Received - inc.LastReport >= 256 * 1024 || inc.Received == inc.Size)
        {
            inc.LastReport = inc.Received;
            Report(new TransferStatus(id, TransferDirection.Incoming, inc.Name, inc.Size, inc.Received, TransferState.Running, "", null));
        }
    }

    private async Task OnDoneAsync(FileDone done)
    {
        if (!_in.TryGetValue(done.Id, out var inc)) return;
        if (inc.Received != inc.Size) { await FailIncomingAsync(done.Id, inc, "File tidak lengkap.").ConfigureAwait(false); return; }

        byte[] hash = inc.Hash.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(hash, done.Sha256))
        {
            await FailIncomingAsync(done.Id, inc, "Checksum SHA-256 tidak cocok.").ConfigureAwait(false);
            return;
        }

        string final;
        try
        {
            await inc.Stream.FlushAsync().ConfigureAwait(false);
            inc.Stream.Dispose();
            final = FileNameSanitizer.UniquePath(inc.Directory, inc.Name);
            File.Move(inc.PartPath, final);
        }
        catch (Exception ex)
        {
            await FailIncomingAsync(done.Id, inc, "Gagal menyimpan: " + ex.Message).ConfigureAwait(false);
            return;
        }
        _in.TryRemove(done.Id, out _);
        inc.Hash.Dispose();
        await TrySendAsync(FileTransferCodec.Result(new FileResult(done.Id, true, Path.GetFileName(final)))).ConfigureAwait(false);
        Report(new TransferStatus(done.Id, TransferDirection.Incoming, Path.GetFileName(final), inc.Size, inc.Size,
            TransferState.Completed, "Selesai", final));
    }

    private async Task FailIncomingAsync(uint id, Incoming inc, string reason)
    {
        _in.TryRemove(id, out _);
        inc.Abort();
        await TrySendAsync(FileTransferCodec.Result(new FileResult(id, false, reason))).ConfigureAwait(false);
        await TrySendAsync(FileTransferCodec.Cancel(new FileCancel(id, reason))).ConfigureAwait(false);
        Report(Fail(id, TransferDirection.Incoming, inc.Name, inc.Size, inc.Received, TransferState.Failed, reason));
    }

    // =====================================================================================

    private static TransferStatus Fail(uint id, TransferDirection dir, string name, long total, long done, TransferState state, string msg)
        => new(id, dir, name, total, done, state, msg, null);

    private TransferStatus Report(TransferStatus s)
    {
        try { StatusChanged?.Invoke(s); } catch { }
        return s;
    }

    private async ValueTask TrySendAsync(Message m)
    {
        try { await _send(m).ConfigureAwait(false); } catch { }
    }

    /// <summary>Session over: stop senders, delete every unfinished .part file.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var o in _out.Values) { try { o.Cts.Cancel(); } catch { } }
        foreach (var kv in _in)
            if (_in.TryRemove(kv.Key, out var i)) i.Abort();
        _expected.Clear();
    }
}
