using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RemoteDesktop.Shared.Models;
using RemoteDesktop.Shared.Net;
using RemoteDesktop.Shared.Protocol;
using RemoteDesktop.Shared.Security;

namespace RemoteDesktop.Client.Services;

public enum ConnectionState { Idle, Connecting, Authenticating, Connected, Failed, Disconnected }

/// <summary>How the user chose to prove who they are for this connection.</summary>
public abstract record Credential;
public sealed record PasswordCredential(string Password) : Credential;
public sealed record GoogleCredential(string IdToken) : Credential;

/// <summary>
/// The client end of the protocol: establishes a pinned TLS connection, authenticates, then
/// exposes a stream of high-level events (video config, frames, stats, clipboard, displays) and
/// methods to send input/settings back to the host. All heavy work (decode, render) happens in the
/// consumer via the raised events; this class is just plumbing.
/// </summary>
public sealed class RemoteConnection : IAsyncDisposable
{
    private readonly PinStore _pins;
    private MessageChannel? _channel;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public ConnectionState State { get; private set; } = ConnectionState.Idle;

    /// <summary>File transfer for this session (null until authenticated).</summary>
    public Shared.Files.ViewerFileClient? Files { get; private set; }

    // --- events (raised on the message-loop task; marshal to UI as needed) ---
    public event Action<ConnectionState, string>? StateChanged;
    public event Action<VideoConfig>? VideoConfigured;
    public event Action<uint, FrameFlags, IReadOnlyList<Tile>, ReadOnlyMemory<byte>>? FrameReceived;
    public event Action<SessionStat>? StatReceived;
    public event Action<IReadOnlyList<DisplayInfo>>? DisplaysReceived;
    public event Action<ClipboardData>? ClipboardReceived;

    /// <summary>
    /// Called on first-ever connection to an endpoint. Return true to trust and pin the fingerprint.
    /// This is the user's out-of-band verification step (they compare it to the host's tray dialog).
    /// </summary>
    /// <summary>(endpoint, prettyFingerprint, certificateChanged) → trust? Called on first use and when
    /// a previously-pinned certificate changed.</summary>
    public Func<string, string, bool, bool>? ConfirmFingerprint;

    /// <summary>Called (off the UI thread) when the host requires a two-step verification code; return
    /// the 6-digit code, or null to cancel.</summary>
    public Func<string?>? RequestOtp;

    private AudioPlayer? _audio;

    public RemoteConnection(PinStore pins) => _pins = pins;

    /// <param name="bindAddress">
    /// When set, the socket is bound to this local address before connecting. Passing the VPN
    /// tunnel's address here is what makes the connection travel through the VPN while the rest of
    /// the machine keeps using the direct internet — per-app VPN without a kernel driver.
    /// </param>
    public async Task<bool> ConnectAsync(string host, int port, Credential credential, SessionSettings initial,
        System.Net.IPAddress? bindAddress = null, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var endpoint = $"{host}:{port}";
        SetState(ConnectionState.Connecting, $"Connecting to {endpoint}…");

        TcpClient? tcp = null;
        try
        {
            tcp = bindAddress is null
                ? new TcpClient { NoDelay = true }
                : new TcpClient(new System.Net.IPEndPoint(bindAddress, 0)) { NoDelay = true };
            await tcp.ConnectAsync(host, port, _cts.Token).ConfigureAwait(false);
            return await RunSessionAsync(tcp.GetStream(), endpoint, host, credential, initial, _cts.Token)
                .ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            if (_channel is null) tcp?.Dispose(); // no channel owns the socket yet — don't leave it to the GC
            SetState(ConnectionState.Failed, $"TLS/certificate error: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            if (_channel is null) tcp?.Dispose();
            SetState(ConnectionState.Failed, $"Connection failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Connect by 9-digit ID through the relay (TeamViewer-style). We open a "connect" request to
    /// the relay; once it splices us to the host, the very same socket carries the end-to-end TLS
    /// session — so pinning and auth are identical to a direct connection, keyed by the host ID.
    /// </summary>
    public async Task<bool> ConnectViaRelayAsync(string relayAddress, string hostId, Credential credential,
        SessionSettings initial, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var id = Shared.Relay.RelayProtocol.NormalizeId(hostId);
        SetState(ConnectionState.Connecting, $"Reaching ID {Shared.Relay.RelayProtocol.FormatId(id)}…");

        TcpClient? tcp = null;
        try
        {
            var parts = relayAddress.Split(':', 2);
            string rhost = parts[0].Trim();
            int rport = parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : Shared.Relay.RelayProtocol.DefaultPort;

            tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(rhost, rport, _cts.Token).ConfigureAwait(false);
            var raw = tcp.GetStream();

            await Shared.Relay.RelayProtocol.SendAsync(raw, new Shared.Relay.RelayMsg { Op = "connect", Id = id }, _cts.Token)
                .ConfigureAwait(false);
            var reply = await Shared.Relay.RelayProtocol.ReadAsync(raw, _cts.Token).ConfigureAwait(false);
            if (reply is not { Ok: true })
            {
                tcp.Dispose(); // release the relay slot instead of leaving a half-spliced socket open
                SetState(ConnectionState.Failed, reply?.Error ?? "Relay could not reach that ID.");
                return false;
            }

            // Pin/auth are keyed by the stable ID, not a transient relay address.
            return await RunSessionAsync(raw, $"id:{id}", id, credential, initial, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_channel is null) tcp?.Dispose();
            SetState(ConnectionState.Failed, $"Relay connection failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> RunSessionAsync(Stream transport, string pinKey, string targetHost,
        Credential credential, SessionSettings initial, CancellationToken ct)
    {
        var ssl = new SslStream(transport, leaveInnerStreamOpen: false,
            (_, cert, _, _) => ValidateCertificate(pinKey, cert));

        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            ssl.Dispose(); // also closes the transport (leaveInnerStreamOpen: false)
            throw;
        }

        _channel = new MessageChannel(ssl);

        SetState(ConnectionState.Authenticating, "Authenticating…");
        if (!await AuthenticateAsync(credential, ct).ConfigureAwait(false))
        {
            // Keep the host's specific reason (e.g. throttle wait) if AuthenticateAsync already set one.
            if (State != ConnectionState.Failed)
                SetState(ConnectionState.Failed, "Authentication rejected by host.");
            return false;
        }

        var ch = _channel;
        Files = new Shared.Files.ViewerFileClient(m => ch.SendAsync(m), ch.PeerFeatures);
        await _channel.SendAsync(PayloadCodec.Settings(initial), ct).ConfigureAwait(false);
        Diag.Log($"[proto] authenticated; SettingsUpdate sent (codec={initial.PreferredCodec}, fps={initial.FrameRateMode}) — host should start capture");
        SetState(ConnectionState.Connected, "Connected.");
        // PC sound (standard behaviour: on). Played locally with NAudio; host streams only on request.
        if ((ch.PeerFeatures & ProtocolInfo.FeatureAudio) != 0)
        {
            try { _audio = new AudioPlayer(); await ch.SendAsync(new Message(MessageType.AudioControl, new byte[] { 1 }), ct).ConfigureAwait(false); }
            catch (Exception ex) { Diag.Log("[audio] unavailable: " + ex.Message); _audio?.Dispose(); _audio = null; }
        }
        _loopTask = Task.Run(() => MessageLoopAsync(_cts!.Token));
        return true;
    }

    private bool ValidateCertificate(string endpoint, X509Certificate? cert)
    {
        if (cert is null) return false;
        using var cert2 = new X509Certificate2(cert);
        var fingerprint = CertificateManager.PublicKeyFingerprint(cert2);

        return _pins.Check(endpoint, fingerprint) switch
        {
            PinCheck.Match => true,
            // A changed cert is usually benign (host reinstalled, or the IP now belongs to a different
            // machine via DHCP) — but it can be a MITM, so we don't silently accept it: ask the user,
            // with a clear "certificate changed" warning, and re-pin only if they confirm.
            PinCheck.Mismatch => ConfirmAndPin(endpoint, fingerprint, changed: true),
            PinCheck.FirstUse => ConfirmAndPin(endpoint, fingerprint, changed: false),
            _ => false,
        };
    }

    private bool ConfirmAndPin(string endpoint, string fingerprint, bool changed)
    {
        var pretty = CertificateManager.FormatFingerprint(fingerprint);
        bool trust = ConfirmFingerprint?.Invoke(endpoint, pretty, changed) ?? false;
        if (trust) _pins.Pin(endpoint, fingerprint); // overwrites the stale pin on re-trust
        return trust;
    }

    private async Task<bool> AuthenticateAsync(Credential credential, CancellationToken ct)
    {
        int authRequests = 0;
        await foreach (var msg in _channel!.Inbound.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (msg.Type == MessageType.AuthRequest)
            {
                var req = AuthProtocol.ReadRequest(msg.Span);
                _channel.PeerFeatures = req.Features;
                var response = credential switch
                {
                    PasswordCredential p when req.Methods.HasFlag(AuthMethod.Password)
                        => new AuthResponseData(AuthMethod.Password, p.Password) { Features = ProtocolInfo.LocalFeatures },
                    GoogleCredential g when req.Methods.HasFlag(AuthMethod.Google)
                        => new AuthResponseData(AuthMethod.Google, g.IdToken) { Features = ProtocolInfo.LocalFeatures },
                    _ => null,
                };
                if (response is null)
                {
                    SetState(ConnectionState.Failed, "Host does not accept the chosen login method.");
                    return false;
                }
                // 2FA is two-phase: password first; a correct password brings a second AuthRequest, and
                // only then is the user asked for the authenticator code.
                if ((req.Features & ProtocolInfo.FeatureOtpRequired) != 0 && ++authRequests >= 2)
                {
                    string? code = RequestOtp?.Invoke();
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        SetState(ConnectionState.Failed, "Kode verifikasi dua langkah tidak diisi.");
                        return false;
                    }
                    response = response with { Otp = code.Trim() };
                }
                await _channel.SendAsync(AuthProtocol.Response(response), ct).ConfigureAwait(false);
            }
            else if (msg.Type == MessageType.AuthResult)
            {
                var result = AuthProtocol.ReadResult(msg.Span);
                if (!result.Ok) SetState(ConnectionState.Failed, result.Reason);
                return result.Ok;
            }
        }
        return false;
    }

    private async Task MessageLoopAsync(CancellationToken ct)
    {
        // Lightweight diagnostics so a "connected but no picture" stall (e.g. over a VPN) is traceable:
        // log the first message of each type + the first video frame, and any loop-ending error.
        var seen = new HashSet<MessageType>();
        int frames = 0;
        Diag.Log("[proto] message loop started — awaiting VideoConfig/frames");
        try
        {
            await foreach (var msg in _channel!.Inbound.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (seen.Add(msg.Type)) Diag.Log($"[proto] first {msg.Type} ({msg.Length} B)");
                if (Files != null && Shared.Files.FileTransferManager.IsFileMessage(msg.Type))
                {
                    await Files.HandleAsync(msg).ConfigureAwait(false);
                    continue;
                }
                switch (msg.Type)
                {
                    case MessageType.VideoConfig:
                        var vc = PayloadCodec.ReadVideoConfig(msg.Span);
                        Diag.Log($"[proto] VideoConfig {vc.Width}x{vc.Height} codec={vc.Codec} tile={vc.TileSize}");
                        VideoConfigured?.Invoke(vc);
                        break;
                    case MessageType.VideoFrame:
                        if (frames == 0) Diag.Log($"[proto] first VideoFrame ({msg.Length} B)");
                        if (++frames % 120 == 0) Diag.Log($"[proto] frames received: {frames}");
                        var mem = new ReadOnlyMemory<byte>(msg.Payload, 0, msg.Length);
                        var (id, flags, tiles) = VideoFrameCodec.Decode(mem);
                        FrameReceived?.Invoke(id, flags, tiles, mem);
                        break;
                    case MessageType.DisplayList:
                        DisplaysReceived?.Invoke(PayloadCodec.ReadDisplayList(msg.Span));
                        break;
                    case MessageType.Stat:
                        StatReceived?.Invoke(PayloadCodec.ReadStat(msg.Span));
                        break;
                    case MessageType.ClipboardUpdate:
                        ClipboardReceived?.Invoke(ClipboardCodec.Decode(msg.Span));
                        break;
                    case MessageType.Pong:
                        break;
                    case MessageType.AudioFrame:
                        _audio?.Submit(msg.Span);
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Diag.Log("[proto] loop error: " + ex); SetState(ConnectionState.Disconnected, ex.Message); }
        finally
        {
            Diag.Log($"[proto] message loop ended — frames received: {frames}");
            if (State == ConnectionState.Connected)
                SetState(ConnectionState.Disconnected, "Connection closed.");
        }
    }

    // --- outbound helpers ---

    public void SendMouseMove(in MouseMoveEvent e) => _channel?.TrySend(PayloadCodec.MouseMove(e));
    public void SendMouseButton(in MouseButtonEvent e) => _channel?.TrySend(PayloadCodec.MouseButtonMsg(e));
    public void SendMouseWheel(in MouseWheelEvent e) => _channel?.TrySend(PayloadCodec.MouseWheelMsg(e));
    public void SendKey(in KeyEventData e) => _channel?.TrySend(PayloadCodec.KeyMsg(e));
    public void SendClipboard(ClipboardData data) => _channel?.TrySend(ClipboardCodec.Encode(data));
    public void RequestKeyFrame() => _channel?.TrySend(Message.Empty(MessageType.KeyFrameRequest));

    public async Task SendSettingsAsync(SessionSettings settings)
    {
        if (_channel != null) await _channel.SendAsync(PayloadCodec.Settings(settings)).ConfigureAwait(false);
    }

    private void SetState(ConnectionState state, string message)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    public async ValueTask DisposeAsync()
    {
        try { _channel?.TrySend(Message.Empty(MessageType.Bye)); } catch { }
        _cts?.Cancel();
        try { Files?.Dispose(); } catch { }
        try { _audio?.Dispose(); } catch { }
        _audio = null;
        if (_channel != null) await _channel.DisposeAsync().ConfigureAwait(false);
        // Let the loop finish its in-flight frame so the caller can then release the decoder safely.
        // Bounded, so a DisposeAsync reached from the loop itself can't deadlock on its own task.
        if (_loopTask is { } loop)
        {
            try { await Task.WhenAny(loop, Task.Delay(2000)).ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
