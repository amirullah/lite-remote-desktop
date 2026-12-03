using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Net;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Client;

/// <summary>
/// A headless viewer session for background work (e.g. the Android print service): it never sends
/// <c>SettingsUpdate</c>, so the host does not start capturing/encoding video, and only routes file-transfer
/// and print messages. Owns (and disposes) the channel.
/// </summary>
public sealed class ViewerAuxSession : IAsyncDisposable
{
    private readonly MessageChannel _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;

    public ViewerFileClient Files { get; }
    public ViewerPrintClient Print { get; }

    /// <summary>False once the connection has closed.</summary>
    public bool IsAlive => !_pump.IsCompleted;

    public ViewerAuxSession(MessageChannel channel)
    {
        _channel = channel;
        Files = new ViewerFileClient(m => _channel.SendAsync(m), channel.PeerFeatures);
        Print = new ViewerPrintClient(m => _channel.SendAsync(m), channel.PeerFeatures, Files);
        _pump = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var msg in _channel.Inbound.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                if (FileTransferManager.IsFileMessage(msg.Type)) { await Files.HandleAsync(msg).ConfigureAwait(false); continue; }
                Print.Handle(msg);
                // Ping/DisplayList/etc. are irrelevant here.
            }
        }
        catch { /* connection closed */ }
        finally
        {
            Files.Dispose();
            Print.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { await _channel.SendAsync(Message.Empty(MessageType.Bye)).ConfigureAwait(false); } catch { }
        await _channel.DisposeAsync().ConfigureAwait(false);
        try { await _pump.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
