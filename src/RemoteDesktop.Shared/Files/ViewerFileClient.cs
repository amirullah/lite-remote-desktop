using System.Collections.Concurrent;
using System.IO;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Files;

/// <summary>
/// Viewer-side file features on top of <see cref="FileTransferManager"/>: upload local files to the host,
/// browse host folders, and download host files. Shared by the Windows client and the MAUI app. The
/// viewer refuses every unsolicited offer — it only accepts files it asked for.
/// </summary>
public sealed class ViewerFileClient : IDisposable
{
    private readonly Func<Message, ValueTask> _send;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<FileListResponse>> _lists = new();
    private int _nextReq;

    public FileTransferManager Transfers { get; }

    /// <summary>True when the host advertised <see cref="ProtocolInfo.FeatureFileTransfer"/>.</summary>
    public bool HostSupported { get; }

    public ViewerFileClient(Func<Message, ValueTask> send, int hostFeatures)
    {
        _send = send;
        HostSupported = (hostFeatures & ProtocolInfo.FeatureFileTransfer) != 0;
        Transfers = new FileTransferManager(send);   // ResolveIncoming stays null: no unsolicited files
    }

    public event Action<TransferStatus>? StatusChanged
    {
        add => Transfers.StatusChanged += value;
        remove => Transfers.StatusChanged -= value;
    }

    /// <summary>Route an inbound message; returns false if it isn't a file-transfer message.</summary>
    public async Task<bool> HandleAsync(Message msg)
    {
        if (!FileTransferManager.IsFileMessage(msg.Type)) return false;
        if (msg.Type == MessageType.FileListResponse)
        {
            try
            {
                var r = FileTransferCodec.ReadListResponse(msg.Span);
                if (_lists.TryRemove(r.RequestId, out var tcs)) tcs.TrySetResult(r);
            }
            catch (InvalidDataException) { }
            return true;
        }
        await Transfers.HandleAsync(msg).ConfigureAwait(false);
        return true;
    }

    /// <summary>Upload a local file. Returns the final status (never throws for transfer errors).</summary>
    public Task<TransferStatus> UploadFileAsync(string localPath, CancellationToken ct = default)
    {
        var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        return Transfers.SendAsync(Transfers.NextId(), Path.GetFileName(localPath), fs, fs.Length, ct);
    }

    /// <summary>Upload from any stream (e.g. an Android content URI).</summary>
    public Task<TransferStatus> UploadStreamAsync(string name, Stream source, long size, CancellationToken ct = default)
        => Transfers.SendAsync(Transfers.NextId(), name, source, size, ct);

    /// <summary>List a host folder. <paramref name="path"/> "" = the host's start locations.</summary>
    public async Task<FileListResponse> ListAsync(string path, CancellationToken ct = default)
    {
        uint id = (uint)Interlocked.Increment(ref _nextReq);
        var tcs = new TaskCompletionSource<FileListResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lists[id] = tcs;
        try
        {
            await _send(FileTransferCodec.ListRequest(new FileListRequest(id, path ?? ""))).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new FileListResponse(id, false, "Host tidak merespons.", path ?? "", "", Array.Empty<FileListEntry>());
        }
        finally { _lists.TryRemove(id, out _); }
    }

    /// <summary>Ask the host to send <paramref name="remotePath"/>; it is saved into <paramref name="saveDirectory"/>.
    /// Progress arrives through <see cref="StatusChanged"/> with the returned id.</summary>
    public async Task<uint> DownloadAsync(string remotePath, string saveDirectory)
    {
        uint id = Transfers.NextId();
        Transfers.ExpectIncoming(id, saveDirectory);
        await _send(FileTransferCodec.DownloadRequest(new FileDownloadRequest(id, remotePath))).ConfigureAwait(false);
        return id;
    }

    public void Cancel(uint id) => Transfers.Cancel(id);

    public void Dispose()
    {
        Transfers.Dispose();
        foreach (var t in _lists.Values) t.TrySetCanceled();
    }
}
