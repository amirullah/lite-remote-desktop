namespace RemoteDesktop.Shared.Protocol;

/// <summary>
/// Every framed message on the wire starts with a single <see cref="MessageType"/> byte.
/// Keeping the surface small keeps the hot path (video) branch-predictable and cheap.
/// </summary>
public enum MessageType : byte
{
    // --- Handshake / session ---
    Hello = 1,              // client -> host: version + capabilities
    HelloAck = 2,           // host   -> client: accepted capabilities + display list
    AuthRequest = 3,        // host   -> client: challenge (salt/nonce) or "oauth required"
    AuthResponse = 4,       // client -> host: password proof or OAuth id_token
    AuthResult = 5,         // host   -> client: ok / denied (+ reason)

    // --- Video ---
    VideoConfig = 10,       // host -> client: geometry/codec of the stream about to start
    VideoFrame = 11,        // host -> client: one (possibly partial/tile) frame
    KeyFrameRequest = 12,   // client -> host: please resend a full frame

    // --- Input ---
    MouseMove = 20,
    MouseButton = 21,
    MouseWheel = 22,
    KeyEvent = 23,

    // --- Clipboard ---
    ClipboardUpdate = 30,   // either direction: new clipboard content available
    ClipboardRequest = 31,  // pull large payload on demand

    // --- Settings / control ---
    SettingsUpdate = 40,    // client -> host: fps/resolution/display/quality change
    DisplayList = 41,       // host -> client: monitors changed
    Stat = 42,              // host -> client: bandwidth / fps / latency telemetry

    // --- File transfer (feature flag ProtocolInfo.FeatureFileTransfer; see FileTransferCodec) ---
    FileOffer = 50,           // sender -> receiver: id, size, name
    FileAnswer = 51,          // receiver -> sender: accept / reject (+ reason)
    FileChunk = 52,           // sender -> receiver: id, offset, bytes (bulk lane, windowed)
    FileAck = 53,             // receiver -> sender: bytes received so far (opens the window)
    FileDone = 54,            // sender -> receiver: SHA-256 of the whole file
    FileCancel = 55,          // either direction: abort / error
    FileListRequest = 56,     // viewer -> host: list a host directory ("" = start roots)
    FileListResponse = 57,    // host -> viewer: entries
    FileDownloadRequest = 58, // viewer -> host: send me this file (viewer-chosen id)
    FileResult = 59,          // receiver -> sender: final verdict after hash verify + rename

    // --- Print (feature flag ProtocolInfo.FeaturePrint; see PrintCodec) ---
    PrinterListRequest = 60,  // viewer -> host: list printers of the signed-in user
    PrinterListResponse = 61, // host -> viewer: printers (name, default, color, duplex)
    PrintRequest = 62,        // viewer -> host: print job options; host answers PrintResult(Ready) then the viewer uploads the file with the same id
    PrintResult = 63,         // host -> viewer: Ready (send the file) / Final (printed or error)

    // --- Audio (feature flag ProtocolInfo.FeatureAudio) ---
    AudioControl = 70,        // viewer -> host: 1 byte, 1 = stream PC sound, 0 = stop
    AudioFrame = 71,          // host -> viewer: one 20 ms Opus packet (48 kHz stereo)

    // --- Keepalive ---
    Ping = 90,
    Pong = 91,
    Bye = 99,
}
