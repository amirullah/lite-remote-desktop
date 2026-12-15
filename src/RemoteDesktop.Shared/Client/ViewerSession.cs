using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Models;
using RemoteDesktop.Shared.Net;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Shared.Client;

/// <summary>
/// Portable viewer-side session driver. Over an already-authenticated <see cref="MessageChannel"/> it
/// sends the initial <see cref="SessionSettings"/> (which starts the host capture), then pumps the
/// inbound stream — forwarding <see cref="MessageType.VideoConfig"/>/<see cref="MessageType.VideoFrame"/>
/// to an <see cref="IVideoDecoder"/> and surfacing telemetry via events. Input helpers live here too so
/// every client (Windows/Android/Mac) shares one session loop. Fully portable (net8.0) and covered by
/// the loopback VideoStreamIntegrationTests.
/// </summary>
public sealed class ViewerSession
{
    private readonly MessageChannel _channel;
    private readonly IVideoDecoder _decoder;

    /// <summary>Raised when the host announces the stream geometry (width, height).</summary>
    public event Action<int, int>? VideoConfigured;

    /// <summary>Raised for each telemetry update (fps / bandwidth / latency).</summary>
    public event Action<SessionStat>? StatReceived;

    /// <summary>Raised when the host announces its monitors (at connect and when they change).</summary>
    public event Action<IReadOnlyList<DisplayInfo>>? DisplaysReceived;

    /// <summary>Raised when the host's clipboard changes (text only is useful on mobile).</summary>
    public event Action<ClipboardData>? ClipboardReceived;

    public ViewerSession(MessageChannel channel, IVideoDecoder decoder)
    {
        _channel = channel;
        _decoder = decoder;
        Files = new ViewerFileClient(m => _channel.SendAsync(m), channel.PeerFeatures);
        Print = new ViewerPrintClient(m => _channel.SendAsync(m), channel.PeerFeatures, Files);
    }

    /// <summary>Print on the host's printers (check <see cref="ViewerPrintClient.HostSupported"/>).</summary>
    public ViewerPrintClient Print { get; }

    /// <summary>File transfer to/from the host (check <see cref="ViewerFileClient.HostSupported"/>).</summary>
    public ViewerFileClient Files { get; }

    /// <summary>
    /// Send the initial settings, then process inbound messages until the connection closes or
    /// <paramref name="ct"/> fires.
    /// </summary>
    public async Task RunAsync(SessionSettings settings, CancellationToken ct = default)
    {
        await _channel.SendAsync(PayloadCodec.Settings(settings), ct).ConfigureAwait(false);

        try { await PumpAsync(ct).ConfigureAwait(false); }
        finally { Files.Dispose(); Print.Dispose(); }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        await foreach (var msg in _channel.Inbound.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (FileTransferManager.IsFileMessage(msg.Type)) { await Files.HandleAsync(msg).ConfigureAwait(false); continue; }
            if (Print.Handle(msg)) continue;
            switch (msg.Type)
            {
                case MessageType.VideoConfig:
                    var cfg = PayloadCodec.ReadVideoConfig(msg.Span);
                    _decoder.Configure(cfg.Width, cfg.Height, cfg.Codec);
                    VideoConfigured?.Invoke(cfg.Width, cfg.Height);
                    break;

                case MessageType.VideoFrame:
                    var (id, flags, tiles) = VideoFrameCodec.Decode(
                        new ReadOnlyMemory<byte>(msg.Payload, 0, msg.Length));
                    _decoder.SubmitFrame(id, flags, tiles);
                    break;

                case MessageType.Stat:
                    StatReceived?.Invoke(PayloadCodec.ReadStat(msg.Span));
                    break;

                case MessageType.DisplayList:
                    DisplaysReceived?.Invoke(PayloadCodec.ReadDisplayList(msg.Span));
                    break;

                case MessageType.ClipboardUpdate:
                    ClipboardReceived?.Invoke(ClipboardCodec.Decode(msg.Span));
                    break;
            }
        }
    }

    /// <summary>Put text on the host's clipboard.</summary>
    public ValueTask SendClipboardTextAsync(string text, CancellationToken ct = default)
        => _channel.SendAsync(ClipboardCodec.Encode(ClipboardData.FromText(text)), ct);

    /// <summary>Change session settings mid-session (e.g. switch to another host monitor).</summary>
    public ValueTask UpdateSettingsAsync(SessionSettings settings, CancellationToken ct = default)
        => _channel.SendAsync(PayloadCodec.Settings(settings), ct);

    /// <summary>Ask the host to resend a full keyframe (e.g. after a decoder reset or packet loss).</summary>
    public ValueTask RequestKeyFrameAsync(CancellationToken ct = default)
        => _channel.SendAsync(Message.Empty(MessageType.KeyFrameRequest), ct);

    // --- input (touch mapped to mouse); coordinates are normalized 0..65535 so DPI/resolution never desync ---

    public ValueTask SendPointerMoveAsync(ushort nx, ushort ny, CancellationToken ct = default)
        => _channel.SendAsync(PayloadCodec.MouseMove(new MouseMoveEvent(nx, ny)), ct);

    public ValueTask SendPointerButtonAsync(MouseButton button, bool down, ushort nx, ushort ny, CancellationToken ct = default)
        => _channel.SendAsync(PayloadCodec.MouseButtonMsg(new MouseButtonEvent(button, down, nx, ny)), ct);

    public ValueTask SendWheelAsync(short deltaX, short deltaY, ushort nx, ushort ny, CancellationToken ct = default)
        => _channel.SendAsync(PayloadCodec.MouseWheelMsg(new MouseWheelEvent(deltaX, deltaY, nx, ny)), ct);

    /// <summary>Send a Windows virtual-key press/release. ScanCode 0 → the host injects by VK.</summary>
    public ValueTask SendKeyAsync(ushort virtualKey, bool down, bool extended = false, CancellationToken ct = default)
        => _channel.SendAsync(PayloadCodec.KeyMsg(new KeyEventData(virtualKey, 0, down, extended)), ct);
}
