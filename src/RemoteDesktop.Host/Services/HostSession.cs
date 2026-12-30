using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteDesktop.Host.Capture;
using RemoteDesktop.Host.Input;
using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Models;
using RemoteDesktop.Shared.Net;
using RemoteDesktop.Shared.Protocol;
using RemoteDesktop.Shared.Security;
// WinForms projects inject a global `using System.Windows.Forms;`, whose Message type collides
// with our protocol Message — pin the alias to the protocol type.
using Message = RemoteDesktop.Shared.Protocol.Message;

namespace RemoteDesktop.Host.Services;

/// <summary>
/// Owns one authenticated client for its lifetime: runs the auth handshake, then pumps captured
/// frames out and input/clipboard/settings in. Capture+encode run on a dedicated thread so the
/// async message loop is never blocked by a slow frame.
/// </summary>
public sealed class HostSession
{
    // Auth/handshake payloads (JSON + Google id_token) are a few KB; 256 KiB is generous headroom to
    // cap an unauthenticated peer's per-frame allocation before we raise the limit. (audit M-A0: AUD-004)
    private const int HandshakeMaxInboundPayload = 256 * 1024;

    private readonly MessageChannel _channel;
    private readonly HostConfig _config;
    private readonly ILogger _log;
    private readonly GoogleIdTokenVerifier? _google;

    private volatile SessionSettings _settings = new();
    private volatile bool _keyFrameRequested = true;
    private volatile bool _running = true;
    private volatile bool _inputActivity;
    private volatile bool _forceGdi; // set when DXGI proves slower than GDI (virtual GPUs)
    private Thread? _captureThread;
    private Thread? _inputThread;
    private volatile IReadOnlyList<DisplayInfo> _displays = Array.Empty<DisplayInfo>();
    private int _gdiTargetW, _gdiTargetH; // last source-scale target pushed to the GDI capturer
    // Remote input queued for the capture thread to inject (agent mode only) — see RouteInput.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _inputQueue = new();

    private IScreenCapture? _capture;
    private InputInjector? _injector;
    private AdaptiveController? _adaptive;
    private ClipboardService? _clipboard;
    private HostPrivacyService? _privacy;
    private FileTransferManager? _files;
    private HostFileService? _fileHost;
    private Printing.HostPrintService? _print;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, PendingPrint> _printJobs = new();

    // send-rate accounting for the adaptive controller + status bar
    private long _bytesThisSecond;
    private int _framesThisSecond;
    private long _secondStartTicks;
    private double _measuredMbps;
    private int _measuredFps;

    // Invoked with the credential check's outcome before the result is sent, so the server can evict
    // the previous controller only on success and throttle (delay) failed guesses.
    private readonly Func<bool, CancellationToken, Task>? _onAuthResult;

    private readonly Action? _onFirstFactorOk;

    /// <summary>Set when the login failed only because a valid authenticator code was reused — not a guess,
    /// so the server should not count it toward the lockout.</summary>
    public bool FailureIsBenign { get; private set; }

    public HostSession(MessageChannel channel, HostConfig config, ILogger log,
        Func<bool, CancellationToken, Task>? onAuthResult = null, Action? onFirstFactorOk = null)
    {
        _onFirstFactorOk = onFirstFactorOk;
        _channel = channel;
        _config = config;
        _log = log;
        _onAuthResult = onAuthResult;
        if (config.AllowGoogle && !string.IsNullOrEmpty(config.GoogleClientId))
            _google = new GoogleIdTokenVerifier(config.GoogleClientId);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            // Keep inbound frames small until the peer proves who it is, so an unauthenticated
            // connection can't force large allocations; lift the cap after auth. (audit M-A0: AUD-004)
            _channel.MaxInboundPayloadSize = HandshakeMaxInboundPayload;
            if (!await AuthenticateAsync(ct).ConfigureAwait(false))
            {
                _log.LogWarning("Authentication failed; dropping client.");
                return;
            }
            _channel.MaxInboundPayloadSize = Framing.MaxPayloadSize;

            // Advertise monitors so the client can offer a display picker.
            var displays = EnumerateDisplays();
            await _channel.SendAsync(PayloadCodec.DisplayList(displays), ct).ConfigureAwait(false);

            _clipboard = new ClipboardService();
            _clipboard.ClipboardChanged += OnHostClipboardChanged;
            _privacy = new HostPrivacyService();

            _fileHost = new HostFileService(_log);
            _print = new Printing.HostPrintService(_log, _fileHost);
            _files = new FileTransferManager(m => _channel.SendAsync(m)) { ResolveIncoming = ResolveIncomingFile };
            _files.StatusChanged += OnFileStatus;

            await MessageLoopAsync(displays, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogError(ex, "Session terminated with error.");
        }
        finally
        {
            ReleaseHeldInput();
            _running = false;
            // The capture loop owns every capture object: disposing one here while a capture call
            // is still in flight on the pipeline thread crashes the whole process inside the
            // driver (observed with DXGI duplication). Wait for the loop to wind down instead —
            // it drains its in-flight capture and disposes everything on its way out.
            if (_captureThread != null)
            {
                if (!_captureThread.Join(3000))
                    _log.LogWarning("Capture thread did not exit in time; leaving cleanup to process teardown.");
            }
            else
            {
                _capture?.Dispose();
            }
            if (_clipboard != null) { _clipboard.ClipboardChanged -= OnHostClipboardChanged; _clipboard.Dispose(); }
            _privacy?.Dispose();
            _audio?.Dispose();
            if (_files != null) { _files.StatusChanged -= OnFileStatus; _files.Dispose(); }
            _printJobs.Clear();
        }
    }

    // ---------------- file transfer ----------------

    private void OnFileStatus(TransferStatus s)
    {
        if (!s.IsFinished) return;
        if (s.Direction == TransferDirection.Incoming && _printJobs.TryRemove(s.Id, out var job)) { OnPrintUploadFinished(job, s); return; }
        if (s.Direction == TransferDirection.Incoming && s.State == TransferState.Completed && s.LocalPath != null)
        {
            _log.LogInformation("File received: {Path}", s.LocalPath);
            HostFileService.RaiseReceived(s.Name, s.LocalPath);
        }
        else if (s.State != TransferState.Completed)
        {
            _log.LogInformation("File transfer {Id} ({Dir}) {State}: {Msg}", s.Id, s.Direction, s.State, s.Message);
        }
    }

    private async Task HandleFileMessageAsync(Message msg, CancellationToken ct)
    {
        var files = _files;
        var host = _fileHost;
        if (files is null || host is null) return;
        try
        {
            switch (msg.Type)
            {
                case MessageType.FileListRequest:
                {
                    var req = FileTransferCodec.ReadListRequest(msg.Span);
                    // Directory enumeration can be slow (network-backed OneDrive, big folders) — keep it off the loop.
                    _ = Task.Run(async () =>
                    {
                        var resp = host.List(req);
                        await _channel.SendAsync(FileTransferCodec.ListResponse(resp), ct).ConfigureAwait(false);
                    }, ct);
                    break;
                }
                case MessageType.FileDownloadRequest:
                {
                    var req = FileTransferCodec.ReadDownloadRequest(msg.Span);
                    var stream = host.OpenForDownload(req.Path, out var error);
                    if (stream is null)
                    {
                        await _channel.SendAsync(FileTransferCodec.Cancel(new FileCancel(req.Id, error)), ct).ConfigureAwait(false);
                        break;
                    }
                    _log.LogInformation("Viewer downloads {Path}", req.Path);
                    _ = Task.Run(() => files.SendAsync(req.Id, Path.GetFileName(req.Path), stream, stream.Length, ct), ct);
                    break;
                }
                default:
                    await files.HandleAsync(msg).ConfigureAwait(false);
                    break;
            }
        }
        catch (InvalidDataException) { /* malformed request: ignore */ }
    }

    // ---------------- printing (messages 60..63) ----------------

    private sealed record PendingPrint(PrintJobRequest Request, string Directory, long CreatedTicks, bool Uploading = false);
    private const int MaxPendingPrints = 4;

    /// <summary>Uploads whose id belongs to an accepted print job go to the private print folder; everything
    /// else follows the normal upload policy (Downloads\LiteRemote).</summary>
    private IncomingDecision ResolveIncomingFile(FileOffer offer)
    {
        if (_printJobs.TryGetValue(offer.Id, out var job))
        {
            if (offer.Size > PrintProtocol.MaxPrintFileSize) return IncomingDecision.Reject("File terlalu besar untuk dicetak (maks 512 MB).");
            _printJobs[offer.Id] = job with { Uploading = true };   // never swept while the upload runs
            return IncomingDecision.Accept(job.Directory);
        }
        return _fileHost!.ResolveUpload(offer);
    }

    private void OnPrintUploadFinished(PendingPrint job, TransferStatus s)
    {
        var r = job.Request;
        if (s.State != TransferState.Completed || s.LocalPath is null)
        {
            _ = SendPrintResultAsync(new PrintJobResult(r.JobId, PrintStage.Final, false, "Upload gagal: " + s.Message));
            return;
        }
        var print = _print!;
        _ = Task.Run(async () =>
        {
            _log.LogInformation("Printing {File} on {Printer} ×{Copies} (color={Color}, duplex={Duplex}, paper={Paper})",
                s.Name, r.Printer, r.Copies, r.Color, r.Duplex, r.Paper);
            var (ok, message) = await print.PrintAsync(new Printing.PrintOptions(s.LocalPath, r.Printer, r.Copies, r.Color, r.Duplex, r.Paper))
                .ConfigureAwait(false);
            _log.LogInformation("Print job {Id}: {Ok} {Message}", r.JobId, ok, message);
            await SendPrintResultAsync(new PrintJobResult(r.JobId, PrintStage.Final, ok, message)).ConfigureAwait(false);
        });
    }

    private async Task SendPrintResultAsync(PrintJobResult r)
    {
        try { await _channel.SendAsync(PrintCodec.Result(r)).ConfigureAwait(false); } catch { }
    }

    private async Task HandlePrintMessageAsync(Message msg, CancellationToken ct)
    {
        var print = _print;
        if (print is null) return;
        try
        {
            switch (msg.Type)
            {
                case MessageType.PrinterListRequest:
                {
                    var req = PrintCodec.ReadListRequest(msg.Span);
                    _ = Task.Run(async () =>
                    {
                        var (ok, error, printers) = await print.ListAsync().ConfigureAwait(false);
                        await _channel.SendAsync(PrintCodec.ListResponse(new PrinterListResponse(req.RequestId, ok, error, printers)), ct).ConfigureAwait(false);
                    }, ct);
                    break;
                }
                case MessageType.PrintRequest:
                {
                    var req = PrintCodec.ReadRequest(msg.Span);
                    _ = Task.Run(async () =>
                    {
                        string? error = null;
                        string? dir = null;
                        // Drop jobs whose upload never came.
                        foreach (var kv in _printJobs)
                            if (!kv.Value.Uploading && Environment.TickCount64 - kv.Value.CreatedTicks > 5 * 60_000) _printJobs.TryRemove(kv.Key, out _);

                        if (_printJobs.ContainsKey(req.JobId)) error = "ID cetak sudah dipakai.";
                        else if (_printJobs.Count >= MaxPendingPrints) error = "Terlalu banyak pekerjaan cetak berjalan.";
                        else
                        {
                            // Strict: the printer must be one this PC enumerates right now.
                            var (ok, listError, printers) = await print.ListAsync().ConfigureAwait(false);
                            error = !ok ? listError : PrintProtocol.Validate(req, printers);
                            if (error is null && (dir = print.PrintDirectory()) is null) error = Printing.HostPrintService.NoUserMessage;
                        }
                        if (error is null && !_printJobs.TryAdd(req.JobId, new PendingPrint(req, dir!, Environment.TickCount64)))
                            error = "ID cetak sudah dipakai.";
                        if (error != null) _log.LogInformation("Print request {Id} refused: {Error}", req.JobId, error);
                        await SendPrintResultAsync(error is null
                            ? new PrintJobResult(req.JobId, PrintStage.Ready, true, "")
                            : new PrintJobResult(req.JobId, PrintStage.Final, false, error)).ConfigureAwait(false);
                    }, ct);
                    break;
                }
            }
        }
        catch (InvalidDataException) { /* malformed request: ignore */ }
        await Task.CompletedTask;
    }

    // ---------------- authentication ----------------

    private async Task<bool> AuthenticateAsync(CancellationToken ct)
    {
        var methods = AuthMethod.None;
        if (_config.AllowPassword && _config.HasPassword) methods |= AuthMethod.Password;
        if (_config.AllowGoogle && _google != null) methods |= AuthMethod.Google;
        if (methods == AuthMethod.None)
        {
            _log.LogError("No auth method configured — refusing all clients. Set a password or Google login.");
            await _channel.SendAsync(AuthProtocol.Result(new AuthResultData(false, "Host has no auth configured", "")), ct);
            return false;
        }

        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await _channel.SendAsync(AuthProtocol.Request(new AuthRequestData(methods, nonce) { Features = ProtocolInfo.LocalFeatures | (_config.HasTotp ? ProtocolInfo.FeatureOtpRequired : 0) }), ct).ConfigureAwait(false);

        // Give the client a bounded window to respond.
        using var authCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Short for everyone; only a peer that has already proven the password gets the longer window
        // to type its authenticator code (see the second phase below).
        authCts.CancelAfter(TimeSpan.FromSeconds(30));
        bool firstFactorDone = false;
        string failReason = _config.HasTotp ? "Password atau kode verifikasi salah" : "Invalid credentials";

        await foreach (var msg in _channel.Inbound.ReadAllAsync(authCts.Token).ConfigureAwait(false))
        {
            if (msg.Type != MessageType.AuthResponse) continue;
            var resp = AuthProtocol.ReadResponse(msg.Span);

            // Reject a client whose wire protocol we no longer speak, with a clear reason instead of
            // mis-parsing later frames. (audit M-A0: AUD-010)
            if (!ProtocolInfo.IsCompatible(resp.ProtocolVersion))
            {
                _log.LogWarning("Client protocol v{Version} incompatible (host requires >= v{Min}).",
                    resp.ProtocolVersion, ProtocolInfo.MinSupported);
                await _channel.SendAsync(AuthProtocol.Result(new AuthResultData(false,
                    $"Incompatible client protocol v{resp.ProtocolVersion}", "")), ct).ConfigureAwait(false);
                return false;
            }

            bool ok;
            if (!firstFactorDone)
            {
                AuthDescription = resp.Method == AuthMethod.Google ? "login Google" : "password";
                ok = resp.Method switch
                {
                    AuthMethod.Password => _config.HasPassword && PasswordHasher.Verify(resp.Secret, _config.PasswordHash!),
                    AuthMethod.Google => await VerifyGoogleAsync(resp.Secret, ct).ConfigureAwait(false),
                    _ => false,
                };
                // Two-phase 2FA: a client that sent no code yet has proven the password; free its pre-auth
                // slot, ask for the code (a second AuthRequest) and give the user 2 minutes to type it.
                if (ok && _config.HasTotp && string.IsNullOrWhiteSpace(resp.Otp))
                {
                    firstFactorDone = true;
                    _onFirstFactorOk?.Invoke();
                    authCts.CancelAfter(TimeSpan.FromSeconds(120));
                    await _channel.SendAsync(AuthProtocol.Request(new AuthRequestData(methods, nonce)
                        { Features = ProtocolInfo.LocalFeatures | ProtocolInfo.FeatureOtpRequired }), ct).ConfigureAwait(false);
                    continue;
                }
            }
            else ok = true;   // second phase: the password was already verified on this connection

            // Second factor: checked only after the first one passed, so a wrong password and a wrong
            // code look the same to the peer (no hint which one was wrong).
            if (ok && _config.HasTotp)
            {
                TotpResult r;
                lock (OtpLock) r = Totp.Check(_config.TotpSecret!, resp.Otp, DateTimeOffset.UtcNow, ref _lastOtpStep);
                if (r == TotpResult.Reused)
                {
                    FailureIsBenign = true;
                    failReason = "Kode ini baru saja dipakai — tunggu kode berikutnya di aplikasi authenticator (maks. 30 detik), lalu coba lagi.";
                }
                if (r != TotpResult.Ok) AuthDescription += " + kode 2FA";
                ok = r == TotpResult.Ok;
            }
            IsAux = ok && (resp.Features & ProtocolInfo.FeatureAuxOnly) != 0;
            if (_onAuthResult != null) await _onAuthResult(ok, ct).ConfigureAwait(false);

            var token = ok ?Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) : "";
            await _channel.SendAsync(
                AuthProtocol.Result(new AuthResultData(ok, ok ? "ok" : failReason, token)), ct)
                .ConfigureAwait(false);
            return ok;
        }
        return false;
    }

    /// <summary>Background helper connection (print/files only): never evicts the controller, no screen/input.</summary>
    public bool IsAux { get; private set; }

    private HostAudioStreamer? _audio;

    // One accepted authenticator code can't be replayed by a second connection (process-wide).
    private static readonly object OtpLock = new();
    private static long _lastOtpStep;

    /// <summary>How the peer tried to sign in ("password" / "login Google <email>"), for the connection log.</summary>
    public string AuthDescription { get; private set; } = "password";

    private async Task<bool> VerifyGoogleAsync(string idToken, CancellationToken ct)
    {
        if (_google is null) return false;
        var id = await _google.VerifyAsync(idToken, ct).ConfigureAwait(false);
        if (id is null || !id.EmailVerified) return false;
        AuthDescription = "login Google " + id.Email;
        bool allowed = _config.AllowedGoogleEmails.Any(e => string.Equals(e, id.Email, StringComparison.OrdinalIgnoreCase));
        if (!allowed) _log.LogWarning("Google login for {Email} rejected: not in allow-list.", id.Email);
        return allowed;
    }

    // ---------------- main loop ----------------

    private async Task MessageLoopAsync(IReadOnlyList<DisplayInfo> displays, CancellationToken ct)
    {
        Thread? captureThread = null;

        await foreach (var msg in _channel.Inbound.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (PrintProtocol.IsPrintMessage(msg.Type))
            {
                await HandlePrintMessageAsync(msg, ct).ConfigureAwait(false);
                continue;
            }
            if (FileTransferManager.IsFileMessage(msg.Type))
            {
                await HandleFileMessageAsync(msg, ct).ConfigureAwait(false);
                continue;
            }
            if (IsAux && msg.Type != MessageType.Ping) continue;   // helper link: no capture, no input
            switch (msg.Type)
            {
                case MessageType.SettingsUpdate:
                    var newSettings = PayloadCodec.ReadSettings(msg.Span);
                    ApplySettings(newSettings, displays);
                    _adaptive?.UpdateSettings(newSettings);
                    // Start the capture thread on the first settings message. It creates and swaps
                    // capture objects itself — single-threaded ownership, no cross-thread disposal.
                    if (captureThread is null)
                    {
                        captureThread = new Thread(() => CaptureLoop(ct)) { IsBackground = true, Name = "CaptureLoop" };
                        _captureThread = captureThread;
                        captureThread.Start();

                        // Dedicated input thread for agent mode — a clean thread (never touches DXGI/DCs)
                        // bound to the current input desktop, so SendInput reaches the secure desktop.
                        if (DesktopFollow.Enabled && _inputThread is null)
                        {
                            _inputThread = new Thread(() => InputPumpLoop(ct)) { IsBackground = true, Name = "InputPump" };
                            _inputThread.Start();
                        }
                    }
                    break;

                case MessageType.AudioControl:
                    if (msg.Length >= 1 && msg.Span[0] != 0)
                    {
                        // Audio shares the lossless control lane; if that lane is backing up (stalled
                        // link) drop sound instead of queueing it ahead of video and input echoes.
                        _audio ??= new HostAudioStreamer(m => { if (_channel.PendingControl < 12) _channel.TrySend(m); }, _log);
                        _audio.Start();
                    }
                    else _audio?.Stop();
                    break;

                case MessageType.KeyFrameRequest:
                    _keyFrameRequested = true;
                    break;

                // Remote input is always injected; "lock host input" blocks the *local* user instead
                // (handled by HostPrivacyService), so these must not be gated on LockHostInput.
                case MessageType.MouseMove:
                    _inputActivity = true;
                    { var e = PayloadCodec.ReadMouseMove(msg.Span); RouteInput(() => _injector?.MouseMove(e)); }
                    break;
                case MessageType.MouseButton:
                    _inputActivity = true;
                    { var e = PayloadCodec.ReadMouseButton(msg.Span); RouteInput(() => _injector?.MouseButton(e)); }
                    break;
                case MessageType.MouseWheel:
                    _inputActivity = true;
                    { var e = PayloadCodec.ReadMouseWheel(msg.Span); RouteInput(() => _injector?.MouseWheel(e)); }
                    break;
                case MessageType.KeyEvent:
                    _inputActivity = true;
                    { var e = PayloadCodec.ReadKey(msg.Span); RouteInput(() => _injector?.Key(e)); }
                    break;

                case MessageType.ClipboardUpdate:
                    if (_settings.ClipboardSync) _clipboard?.SetClipboard(ClipboardCodec.Decode(msg.Span));
                    break;

                case MessageType.Ping:
                    // Echo the viewer's timestamp (if any) so it can match the answer to its ping.
                    await _channel.SendAsync(msg.Length is > 0 and <= 16
                        ? new Message(MessageType.Pong, msg.Span.ToArray())
                        : Message.Empty(MessageType.Pong), ct).ConfigureAwait(false);
                    break;

                case MessageType.Bye:
                    _running = false;
                    return;
            }
        }
    }

    /// <summary>
    /// In --agent mode remote input must be replayed from the capture thread (the one attached to the
    /// current input desktop via <see cref="DesktopFollow"/>), or SendInput never reaches the
    /// login/secure desktop. In the normal user-session host we inject inline as before.
    /// </summary>
    private void RouteInput(Action inject)
    {
        if (DesktopFollow.Enabled) _inputQueue.Enqueue(inject);
        else inject();
    }

    /// <summary>
    /// The viewer may vanish mid-press (drop, eviction, crash) without sending the KeyUp/ButtonUp, so
    /// release whatever it still holds. In agent mode this must run on the input worker (the thread
    /// bound to the input desktop), so queue it and give the worker a moment before it is stopped.
    /// </summary>
    private void ReleaseHeldInput()
    {
        var injector = _injector;
        if (injector is null) return;
        if (DesktopFollow.Enabled && _inputThread != null)
        {
            _inputQueue.Enqueue(injector.ReleaseAll);
            var deadline = Environment.TickCount64 + 300;
            while (!_inputQueue.IsEmpty && Environment.TickCount64 < deadline) Thread.Sleep(10);
        }
        else if (!DesktopFollow.Enabled)
        {
            try { injector.ReleaseAll(); } catch { }
        }
    }

    /// <summary>
    /// Supervises input injection for agent mode. A thread that has ever injected on one desktop cannot
    /// reliably inject on the secure desktop after switching — the input association stays tainted. So
    /// we spawn a FRESH worker thread per input desktop: each worker binds cleanly to the current input
    /// desktop as its first act (which makes SendInput accepted there, proven on the login screen), then
    /// exits the moment the input desktop changes, and this supervisor spawns a new clean worker.
    /// </summary>
    private void InputPumpLoop(CancellationToken ct)
    {
        Service.AgentDiag.Log("input supervisor started");
        // Keyed off _running only (cleared in RunAsync's finally after ReleaseHeldInput), so an evicted
        // session's final key/button releases still get injected after ct is cancelled.
        while (_running)
        {
            var worker = new Thread(() => InputWorker(ct)) { IsBackground = true, Name = "InputWorker" };
            worker.Start();
            worker.Join();
            Thread.Sleep(40);
        }
    }

    private void InputWorker(CancellationToken ct)
    {
        DesktopFollow.BindCurrentThreadToInput();
        string bound = DesktopFollow.BoundThreadDesktop ?? "";
        if (bound.Length == 0) { Thread.Sleep(120); return; } // couldn't bind; supervisor retries
        while (_running)
        {
            // The input desktop changed (lock/unlock/UAC) — exit so a fresh clean worker binds to it.
            if (DesktopFollow.CurrentInputDesktopName() != bound) return;
            while (_inputQueue.TryDequeue(out var doInput)) { try { doInput(); } catch { } }
            Thread.Sleep(6);
        }
    }

    private void ApplySettings(SessionSettings s, IReadOnlyList<DisplayInfo> displays)
    {
        var display = displays.FirstOrDefault(d => d.Index == s.DisplayIndex) ?? displays[0];

        _displays = displays;
        _settings = s;
        // Release anything the old injector still holds so a display switch can't strand a key.
        var oldInjector = _injector;
        if (oldInjector != null) RouteInput(oldInjector.ReleaseAll);
        _injector = new InputInjector(display);
        _adaptive ??= new AdaptiveController(s, display.RefreshHz);
        _privacy?.Apply(s.LockHostInput, s.BlankHostScreen);
        // Capture creation and display switching happen inside CaptureLoop, which owns the objects.
    }

    // ---------------- capture + encode thread ----------------

    private void CaptureLoop(CancellationToken ct)
    {
        // Keep the PC (and its display, which we are capturing) awake for as long as someone is
        // actually viewing it — the standard remote-desktop behaviour. ES_CONTINUOUS is per-thread,
        // so it is cleared automatically when this thread ends with the session.
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        try { CaptureLoopCore(ct); }
        finally { SetThreadExecutionState(ES_CONTINUOUS); }
    }

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private void CaptureLoopCore(CancellationToken ct)
    {
        var encoder = new JpegTileEncoder();
        var scaler = new FrameScaler();
        // H.264 path (physical PCs with a hardware encoder). Created lazily when the client asks for
        // H.264 and an encoder initialises for the current geometry; otherwise we stay on JPEG tiles.
        H264Encoder? h264 = null;
        long h264CreatedAt = 0;   // when the current H.264 encoder was (re)built — guards forced-keyframe rebuilds
        var activeCodec = VideoCodec.JpegTiles;
        VideoCodec? negotiatedFor = null; // codec the client asked for at the last negotiation
        var h264Tiles = new List<Tile>(1);
        uint frameId = 0;
        int idleFrames = 0;
        long lastSendTick = Environment.TickCount64;
        var sw = new Stopwatch();
        VideoConfig? announced = null;
        _secondStartTicks = Stopwatch.GetTimestamp();

        // Capture/encode pipeline: while frame N is being encoded and sent, frame N+1 is already
        // being captured on a worker thread (the capture backends double-buffer their output).
        // Throughput becomes max(capture, encode) instead of capture + encode — on GDI hosts
        // (VMs, RDP) that alone nearly doubles the frame rate.
        IScreenCapture? pendingOwner = null;
        CapturedFrame? lastGood = null;       // last non-empty frame, re-sent when a keyframe is asked on a static screen
        IScreenCapture? lastGoodOwner = null;
        Task<(CapturedFrame? Frame, long Ms)>? pendingCapture = null;
        // Best-case capture cost seen while the screen is busy. We key the DXGI→GDI demotion off the
        // MINIMUM (not an average) because that isolates the true readback floor from wait-for-change
        // and one-off spikes: a fast GPU whose DXGI occasionally stalls (e.g. 0.1 ms typical, rare
        // 117 ms) must stay on DXGI, while a virtual GPU whose *fastest* grab is still ~150 ms is
        // genuinely slow and should fall back to GDI.
        double captureMinMs = double.MaxValue;
        int captureSamples = 0;

        // Wait for an in-flight pipelined capture to finish. Must run before disposing the capture
        // object it uses — tearing a capture down mid-call crashes inside the driver.
        void DrainPending()
        {
            try { pendingCapture?.GetAwaiter().GetResult(); } catch { }
            pendingCapture = null;
            pendingOwner = null;
        }

        while (_running && !ct.IsCancellationRequested)
        {
            try
            {
                // Heartbeat: a static/privacy screen sends nothing, so a viewer that vanished without
                // FIN/RST would never fail a write. A tiny Pong (viewers already ignore it) keeps data
                // in flight so TCP gives up on a dead peer and the session (BlockInput, privacy) ends.
                if (Environment.TickCount64 - lastSendTick >= 5000)
                {
                    _channel.TrySend(Message.Empty(MessageType.Pong));
                    lastSendTick = Environment.TickCount64;
                }

                // Create or swap the capture for the requested display — only this thread ever
                // creates or disposes capture objects.
                var settings = _settings;
                var displays = _displays;
                if (displays.Count == 0) { Thread.Sleep(10); continue; }
                var wantDisplay = displays.FirstOrDefault(d => d.Index == settings.DisplayIndex) ?? displays[0];
                // In --agent mode: detect a switch to a new input desktop (user desktop, or the
                // Winlogon/UAC secure desktop). We must close the current capturer's DCs BEFORE
                // SetThreadDesktop (it fails while the thread holds a DC), so: detect → dispose →
                // attach → recreate on the new desktop. This is what keeps the login screen visible.
                bool desktopSwitched = DesktopFollow.PendingChanged();
                if (_capture is null || _capture.Display.Index != wantDisplay.Index || desktopSwitched)
                {
                    DrainPending();
                    _capture?.Dispose();
                    _capture = null;
                    if (desktopSwitched)
                    {
                        DesktopFollow.AttachPending();
                        _log.LogInformation("Input desktop -> {Desktop}", DesktopFollow.CurrentDesktop);
                    }
                    _capture = CreateCapture(wantDisplay);
                    _adaptive = new AdaptiveController(settings, wantDisplay.RefreshHz);
                    captureMinMs = double.MaxValue;
                    captureSamples = 0;
                    _gdiTargetW = _gdiTargetH = -1; // force the source-scale target to re-apply
                    _keyFrameRequested = true;
                    announced = null;
                    _log.LogInformation("Capturing {Display} via {Backend}", wantDisplay.DeviceName, _capture.BackendName);
                }

                var capture = _capture;
                var adaptive = _adaptive;
                if (capture is null || adaptive is null) { Thread.Sleep(10); continue; }

                // Tell a GDI capturer the desired source-scale target before it grabs (must happen
                // before the pipelined next-capture is kicked off). No pending capture may be in
                // flight when we resize its buffers, so drain first if the target actually changes.
                if (capture is GdiScreenCapture gdi)
                {
                    var st = _settings;
                    bool scale = st.ResolutionMode == ResolutionMode.Scaled && st.ScaledWidth > 0 && st.ScaledHeight > 0;
                    int tw = scale ? st.ScaledWidth : 0, th = scale ? st.ScaledHeight : 0;
                    if (tw != _gdiTargetW || th != _gdiTargetH)
                    {
                        DrainPending();
                        gdi.SetTargetSize(tw, th);
                        _gdiTargetW = tw;
                        _gdiTargetH = th;
                        _keyFrameRequested = true;
                    }
                }

                // Remote input means the user is interacting — cancel any idle backoff immediately
                // so the first visual response isn't delayed by a sleeping capture loop.
                if (_inputActivity) { _inputActivity = false; idleFrames = 0; }

                // Agent-mode input is injected by a dedicated clean thread (see InputPumpLoop), not
                // here — the capture thread has touched DXGI/D3D and its SendInput won't reach the
                // secure desktop.

                CapturedFrame? frame;
                long captureMs;
                // --agent mode must grab on THIS thread (the one attached to the input desktop) — a
                // pooled thread would be on the wrong desktop and miss the login screen. So pipelining
                // is disabled there; everywhere else it overlaps capture N+1 with encode N.
                bool pipeline = !DesktopFollow.Enabled;
                if (pipeline && pendingCapture != null && ReferenceEquals(pendingOwner, capture))
                {
                    (frame, captureMs) = pendingCapture.GetAwaiter().GetResult();
                }
                else
                {
                    var t = Stopwatch.StartNew();
                    frame = capture.Capture(timeoutMs: 100);
                    captureMs = t.ElapsedMilliseconds;
                }

                // Kick off the next capture right away; it overlaps with the encode below.
                if (pipeline)
                {
                    pendingOwner = capture;
                    pendingCapture = Task.Run(() =>
                    {
                        var t = Stopwatch.StartNew();
                        var f = capture.Capture(timeoutMs: 100);
                        return (f, t.ElapsedMilliseconds);
                    });
                }

                // Timing starts at the frame, not the wait-for-change — otherwise idle time would
                // masquerade as encode cost in the stats and the adaptive controller.
                sw.Restart();

                if (frame is null || frame.IsEmpty)
                {
                    // Nothing changed — but if the viewer asked for a keyframe (fresh/reset decoder) we
                    // must answer now: on a static screen (lock screen, idle desktop) the next change may
                    // never come and the viewer would stay black. Re-send the last frame as an IDR.
                    if (_keyFrameRequested && lastGood is { IsEmpty: false } && ReferenceEquals(lastGoodOwner, capture))
                        frame = lastGood;
                    else
                        continue; // loop straight back for the next event
                }
                lastGood = frame;
                lastGoodOwner = capture;

                // Reduced stream resolution. GDI scales at the source (SetTargetSize below already
                // told it to), so its frame arrives pre-shrunk and we skip the CPU pass. Other
                // backends hand back a native frame that we downscale here.
                var s = _settings;
                bool wantScale = s.ResolutionMode == ResolutionMode.Scaled && s.ScaledWidth > 0 && s.ScaledHeight > 0;
                if (wantScale && capture is not GdiScreenCapture)
                {
                    double k = Math.Min((double)s.ScaledWidth / frame.Width, (double)s.ScaledHeight / frame.Height);
                    if (k < 0.999)
                        frame = scaler.Scale(frame, (int)(frame.Width * k) & ~1, (int)(frame.Height * k) & ~1);
                }

                // Negotiate the codec for this geometry. The client's PreferredCodec asks for H.264;
                // we honour it only if an encoder actually initialises here (hardware present) — in a
                // VM that fails and we transparently stay on JPEG tiles. Re-decide on any geometry
                // change or when the client toggles the codec.
                var desiredCodec = _settings.PreferredCodec == VideoCodec.H264 ? VideoCodec.H264 : VideoCodec.JpegTiles;
                bool geoChanged = announced is null || announced.Width != frame.Width || announced.Height != frame.Height;
                // Compare against what was last *requested*, not what is active: a failed H.264 init
                // leaves active=JPEG, and retrying every frame would force a keyframe + VideoConfig each time.
                if (geoChanged || desiredCodec != negotiatedFor)
                {
                    negotiatedFor = desiredCodec;
                    if (h264 != null) { h264.Dispose(); h264 = null; }
                    activeCodec = VideoCodec.JpegTiles;
                    if (desiredCodec == VideoCodec.H264)
                    {
                        int fps = Math.Max(adaptive.CurrentFps, 30);
                        int bitrate = EstimateH264Bitrate(frame.Width, frame.Height, fps);
                        // Streaming requires a hardware encoder; without one (e.g. a VM) we fall back to
                        // JPEG so the viewer keeps showing video instead of stalling on a slow SW encoder.
                        h264 = H264Encoder.TryCreate(frame.Width, frame.Height, fps, bitrate,
                            preferHardware: true, out string why, hardwareOnly: true);
                        h264CreatedAt = Environment.TickCount64;
                        if (h264 != null) activeCodec = VideoCodec.H264;
                        else _log.LogInformation("H.264 requested but no hardware encoder ({Why}); using JPEG tiles.", why);
                    }
                    announced = new VideoConfig(frame.Width, frame.Height, activeCodec, encoder.TileSize);
                    _channel.TrySend(PayloadCodec.VideoConfigMsg(announced));
                    _keyFrameRequested = true;
                    _log.LogInformation("Streaming {W}x{H} as {Codec}", frame.Width, frame.Height, activeCodec);
                }

                bool wantKey = _keyFrameRequested;
                _keyFrameRequested = false;

                IReadOnlyList<Tile> tiles;
                bool wasKey;
                int encodeMs;
                if (activeCodec == VideoCodec.H264 && h264 != null)
                {
                    // A viewer asked for a keyframe (its decoder lost sync / was rebuilt / got a new surface).
                    // The MF encoder has no portable "force IDR" here and its GOP may be unbounded, so
                    // rebuild it: a fresh encoder always starts with SPS/PPS + IDR. Skip if it was just
                    // (re)built — it is about to emit one anyway — and rate-limit so requests can't thrash it.
                    long nowTick = Environment.TickCount64;
                    if (wantKey && nowTick - h264CreatedAt > 300)
                    {
                        int kfps = Math.Max(adaptive.CurrentFps, 30);
                        var fresh = H264Encoder.TryCreate(frame.Width, frame.Height, kfps,
                            EstimateH264Bitrate(frame.Width, frame.Height, kfps), preferHardware: true, out _, hardwareOnly: true);
                        if (fresh != null) { h264.Dispose(); h264 = fresh; }
                        h264CreatedAt = nowTick;   // also throttles retries if the rebuild failed
                    }
                    byte[] annexB = h264.Encode(frame.Bgra, frame.Stride, out wasKey);
                    encodeMs = (int)sw.ElapsedMilliseconds;
                    if (annexB.Length == 0) { PaceFrame(sw, adaptive); continue; } // encoder still warming up
                    h264Tiles.Clear();
                    h264Tiles.Add(new Tile(0, 0, (ushort)frame.Width, (ushort)frame.Height, annexB));
                    tiles = h264Tiles;
                    idleFrames = 0;
                }
                else
                {
                    encoder.SetQuality(adaptive.CurrentQuality);
                    tiles = encoder.Encode(frame, wantKey, out wasKey);
                    // Pure encode cost, measured before the (possibly blocking) send so the stat and the
                    // adaptive controller see real compression time, not network wait.
                    encodeMs = (int)sw.ElapsedMilliseconds;
                    if (tiles.Count == 0)
                    {
                        PaceFrame(sw, adaptive);
                        // Back off polling on a static screen so an idle desktop costs almost nothing.
                        // A single input/keyframe request resets this immediately.
                        if (++idleFrames > 8) Thread.Sleep(Math.Min(60, (idleFrames - 8) * 4));
                        continue;
                    }
                    idleFrames = 0;
                }

                var flags = wasKey ? FrameFlags.KeyFrame : FrameFlags.None;
                var frameMsg = VideoFrameCodec.Encode(frameId++, flags, tiles);
                int frameBytes = frameMsg.Length;
                // The channel's shallow video lane blocks here when the link is behind (backpressure),
                // so the encoder can't outrun the wire and latency stays bounded. It only returns
                // false while shutting down, in which case we recycle the buffer ourselves.
                if (!_channel.TrySend(frameMsg))
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(frameMsg.Payload);
                    _keyFrameRequested = true;
                }
                else lastSendTick = Environment.TickCount64;

                AccountBandwidth(frameBytes);
                adaptive.Observe(encodeMs, frameBytes, _measuredMbps);

                // Judge the capture backend only under motion: many dirty tiles means the acquire
                // returned immediately, so the measured time is real capture/readback cost. Demote
                // DXGI→GDI only when even the FASTEST recent grab is slow — that means the readback
                // itself is expensive (a virtual GPU at ~150 ms), not just an occasional stall on a
                // fast GPU. Keying off the minimum (over a longer window) stops us from wrongly
                // dropping a healthy DXGI (0.1 ms typical) to a slower GDI path just because of a spike.
                if (tiles.Count >= 8)
                {
                    if (captureMs < captureMinMs) captureMinMs = captureMs;
                    captureSamples++;
                    // Never in agent mode: GDI cannot see the login/lock screen (it would show only the
                    // wallpaper), so a slow DXGI picture beats an unusable fast one there.
                    if (!_forceGdi && !DesktopFollow.Enabled && captureSamples >= 30 && captureMinMs > 60 &&
                        capture.BackendName.StartsWith("DXGI", StringComparison.Ordinal))
                    {
                        _log.LogWarning(
                            "DXGI best-case capture {Ms:F0} ms — genuinely slow readback; switching to GDI.",
                            captureMinMs);
                        _forceGdi = true;
                        DrainPending();
                        var display = capture.Display;
                        capture.Dispose();
                        _capture = CreateCapture(display);
                        captureMinMs = double.MaxValue;
                        captureSamples = 0;
                        _gdiTargetW = _gdiTargetH = -1; // re-apply source-scale to the new GDI capturer
                        _keyFrameRequested = true;
                        continue;
                    }
                }

                string encName = activeCodec == VideoCodec.H264
                    ? "H.264 hardware" : $"JPEG · {capture.BackendName}";
                MaybeSendStat(adaptive, (int)captureMs, encodeMs, encName);
                PaceFrame(sw, adaptive);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // A capture object disposed under us (display switch) or a transient GPU loss lands
                // here. Recover instead of tearing the session down: brief pause, then resume with a
                // full refresh against whatever capture is current now.
                _log.LogWarning(ex, "Capture iteration error; recovering.");
                announced = null;
                _keyFrameRequested = true;
                DrainPending();
                Thread.Sleep(50);
            }
        }

        // Session over — drain the in-flight capture, then dispose everything this thread owns.
        DrainPending();
        _capture?.Dispose();
        _capture = null;
        h264?.Dispose();
        encoder.Dispose();
        scaler.Dispose();
        // DCs are closed now, so this thread's desktop handles can be released.
        DesktopFollow.ReleaseThread();
    }

    /// <summary>
    /// Target H.264 bitrate for a geometry/fps, nudged by the quality slider. Clamped to a sane band so
    /// it never starves (blocky) or floods the link. Inter-frame compression means the real average
    /// sits well below this on a mostly-static desktop.
    /// </summary>
    private int EstimateH264Bitrate(int width, int height, int fps)
    {
        double q = 0.5 + _settings.Quality / 100.0;           // 0.51 .. 1.5
        double bps = (double)width * height * fps * 0.08 * q; // ~12 Mbps at 1080p60, quality 75
        return (int)Math.Clamp(bps, 2_000_000, 25_000_000);
    }

    private static void PaceFrame(Stopwatch sw, AdaptiveController adaptive)
    {
        var target = adaptive.FrameInterval;
        var spent = sw.Elapsed;
        if (spent < target)
        {
            var remaining = target - spent;
            // Sleep the bulk, spin the last sliver for accurate high-fps pacing.
            if (remaining > TimeSpan.FromMilliseconds(2))
                Thread.Sleep(remaining - TimeSpan.FromMilliseconds(1));
        }
    }

    private void AccountBandwidth(int bytes)
    {
        _bytesThisSecond += bytes;
        _framesThisSecond++;
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _secondStartTicks) / (double)Stopwatch.Frequency;
        if (elapsed >= 1.0)
        {
            _measuredMbps = _bytesThisSecond * 8 / elapsed / 1_000_000;
            _measuredFps = (int)Math.Round(_framesThisSecond / elapsed);
            _bytesThisSecond = 0;
            _framesThisSecond = 0;
            _secondStartTicks = now;
        }
    }

    private long _lastStatTicks;
    private void MaybeSendStat(AdaptiveController adaptive, int captureMs, int encodeMs, string backend)
    {
        long now = Stopwatch.GetTimestamp();
        if ((now - _lastStatTicks) / (double)Stopwatch.Frequency < 0.5) return;
        _lastStatTicks = now;
        // Report the fps actually achieved (frames sent per second), not the pacing target —
        // that's what the user perceives, and it makes fps-picker changes honestly visible.
        // The RoundTripMs slot carries the capture cost so the client can show cap/enc separately.
        int shownFps = _measuredFps > 0 ? _measuredFps : adaptive.CurrentFps;
        _channel.TrySend(PayloadCodec.Stat(new SessionStat(
            shownFps, _measuredMbps, captureMs, encodeMs, backend)));
    }

    private void OnHostClipboardChanged(ClipboardData data)
    {
        if (_settings.ClipboardSync)
            _channel.TrySend(ClipboardCodec.Encode(data));
    }

    // ---------------- capture backend selection ----------------

    private IScreenCapture CreateCapture(DisplayInfo display)
    {
#if ENABLE_DXGI
        // Prefer DXGI Desktop Duplication. It captures the DWM-composited output, which is the ONLY
        // way to see the modern login/lock/UAC screen — GDI returns blank there because LogonUI is
        // rendered through DWM/DirectX, not GDI. As SYSTEM in the console session (agent mode) DXGI can
        // duplicate the secure desktop; it recreates on the ACCESS_LOST that a desktop switch raises.
        if (_config.PreferHardwareCapture && !_forceGdi)
        {
            try { return new DesktopDuplicationCapture(display); }
            catch (Exception ex) { _log.LogWarning(ex, "DXGI duplication unavailable; falling back to GDI."); }
        }
#endif
        return new GdiScreenCapture(display);
    }

    private IReadOnlyList<DisplayInfo> EnumerateDisplays()
    {
#if ENABLE_DXGI
        if (_config.PreferHardwareCapture)
        {
            try
            {
                var d = DesktopDuplicationCapture.EnumerateDisplays();
                if (d.Count > 0) return d;
            }
            catch { }
        }
#endif
        return GdiScreenCapture.EnumerateDisplays();
    }
}
