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

    /// <summary>Round-trip time to the host in ms, measured with Ping/Pong every 2 s.</summary>
    public event Action<int>? LatencyMeasured;
    private long _pingSentAt;   // Environment.TickCount64 of the outstanding ping, 0 = none

    /// <summary>One 20 ms Opus packet of PC sound (buffer valid only during the call).</summary>
    public event Action<ReadOnlyMemory<byte>>? AudioReceived;

    /// <summary>Host can stream its sound.</summary>
    public bool HostSupportsAudio => (_channel.PeerFeatures & ProtocolInfo.FeatureAudio) != 0;

    /// <summary>Ask the host to start/stop streaming its sound.</summary>
    public ValueTask SetAudioAsync(bool on, CancellationToken ct = default)
        => HostSupportsAudio ? _channel.SendAsync(new Message(MessageType.AudioControl, new[] { (byte)(on ? 1 : 0) }), ct) : ValueTask.CompletedTask;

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
        // The ping loop lives exactly as long as this run: the caller's token may outlive the link
        // (a page reconnecting), and a completed channel doesn't make SendAsync throw.
        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = PingLoopAsync(pingCts.Token);

        try { await PumpAsync(ct).ConfigureAwait(false); }
        finally { pingCts.Cancel(); Files.Dispose(); Print.Dispose(); }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                long now = Environment.TickCount64;
                long sent = Interlocked.Read(ref _pingSentAt);
                if (sent != 0 && now - sent < 5000) continue;   // one ping in flight at a time
                Interlocked.Exchange(ref _pingSentAt, now);
                // The send time rides in the ping and comes back in its Pong, so the host's own idle
                // heartbeat Pongs (empty) can't be mistaken for the answer.
                await _channel.SendAsync(new Message(MessageType.Ping, BitConverter.GetBytes(now)), ct).ConfigureAwait(false);
            }
        }
        catch { /* session ending */ }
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

                case MessageType.AudioFrame:
                    AudioReceived?.Invoke(new ReadOnlyMemory<byte>(msg.Payload, 0, msg.Length));
                    break;

                case MessageType.Pong:
                    if (msg.Length == 8)
                    {
                        long echoed = BitConverter.ToInt64(msg.Span);
                        if (Interlocked.CompareExchange(ref _pingSentAt, 0, echoed) == echoed)
                            LatencyMeasured?.Invoke((int)(Environment.TickCount64 - echoed));
                    }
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

    /// <summary>Put an image (PNG bytes) on the host's clipboard.</summary>
    public ValueTask SendClipboardImageAsync(byte[] png, CancellationToken ct = default)
        => _channel.SendAsync(ClipboardCodec.Encode(new ClipboardData(ClipboardFormat.Png, png)), ct);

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
