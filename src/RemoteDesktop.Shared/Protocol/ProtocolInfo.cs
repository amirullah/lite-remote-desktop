namespace RemoteDesktop.Shared.Protocol;

/// <summary>
/// Protocol versioning for cross-client compatibility (Windows/Android/Mac). The version is exchanged
/// inside the existing auth handshake (see <c>AuthRequestData.ProtocolVersion</c> /
/// <c>AuthResponseData.ProtocolVersion</c>) — a peer that predates versioning simply omits the field,
/// which deserializes to <see cref="Current"/> and is treated as v1, so the current apps stay
/// interoperable. (audit M-A0: AUD-010; see docs/PROTOCOL-SPEC.md §3.)
/// </summary>
public static class ProtocolInfo
{
    /// <summary>The wire-protocol version this build speaks.</summary>
    public const int Current = 1;

    /// <summary>The oldest peer version this build still accepts. Bump only on a breaking change.</summary>
    public const int MinSupported = 1;

    /// <summary>
    /// Optional-feature bits advertised in the auth handshake (<c>AuthRequestData.Features</c> from the
    /// host, <c>AuthResponseData.Features</c> from the viewer). An absent field reads as 0, so an older
    /// peer simply doesn't get the feature offered — no version bump / break needed.
    /// </summary>
    public const int FeatureFileTransfer = 1;

    /// <summary>Print on the host's printers (messages 60..63, see <c>PrintCodec</c>). Requires <see cref="FeatureFileTransfer"/>.</summary>
    public const int FeaturePrint = 2;

    /// <summary>Every optional feature this build implements.</summary>
    /// <summary>Viewer-only flag: this connection is a background helper (print/files) — the host must
    /// not evict the active controller for it, and it gets no screen/input.</summary>
    public const int FeatureAuxOnly = 4;

    /// <summary>Host-only flag in AuthRequest: this host requires a 6-digit authenticator code
    /// (<c>AuthResponseData.Otp</c>) in addition to the password / Google login.</summary>
    public const int FeatureOtpRequired = 8;

    /// <summary>PC sound streaming (AudioControl / AudioFrame, Opus 48 kHz stereo).</summary>
    public const int FeatureAudio = 16;

    public const int LocalFeatures = FeatureFileTransfer | FeaturePrint | FeatureAudio;

    /// <summary>True if a peer advertising <paramref name="peerVersion"/> is compatible with this build.</summary>
    public static bool IsCompatible(int peerVersion) => peerVersion >= MinSupported;
}
