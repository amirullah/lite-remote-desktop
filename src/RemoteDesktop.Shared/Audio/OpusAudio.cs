using Concentus;
using Concentus.Enums;

namespace RemoteDesktop.Shared.Audio;

/// <summary>
/// PC sound → viewer: 48 kHz stereo, 20 ms Opus packets (~64 kbit/s). Concentus is a pure-managed Opus,
/// so the same code runs on the Windows host, Android and Mac without native libraries.
/// </summary>
public static class OpusAudio
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int FrameSamples = 960;             // 20 ms per channel
    public const int FrameShorts = FrameSamples * Channels;
    public const int MaxPacket = 1500;
}

public sealed class OpusAudioEncoder
{
    private readonly IOpusEncoder _enc;
    private readonly byte[] _out = new byte[OpusAudio.MaxPacket];

    public OpusAudioEncoder(int bitrate = 64000)
    {
        _enc = OpusCodecFactory.CreateEncoder(OpusAudio.SampleRate, OpusAudio.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _enc.Bitrate = bitrate;
        _enc.Complexity = 5;   // light on weak CPUs; still transparent for desktop audio
    }

    /// <summary>Encode one 20 ms interleaved stereo frame (<see cref="OpusAudio.FrameShorts"/> samples).</summary>
    public ReadOnlyMemory<byte> Encode(ReadOnlySpan<short> pcm)
    {
        int n = _enc.Encode(pcm, OpusAudio.FrameSamples, _out, _out.Length);
        return new ReadOnlyMemory<byte>(_out, 0, n);
    }
}

public sealed class OpusAudioDecoder
{
    private readonly IOpusDecoder _dec = OpusCodecFactory.CreateDecoder(OpusAudio.SampleRate, OpusAudio.Channels);

    /// <summary>Decode one packet into interleaved PCM16; returns the number of shorts written.</summary>
    public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm)
        => _dec.Decode(packet, pcm, OpusAudio.FrameSamples, false) * OpusAudio.Channels;
}
