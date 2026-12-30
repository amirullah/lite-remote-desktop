using NAudio.Wave;
using RemoteDesktop.Shared.Audio;

namespace RemoteDesktop.Client.Services;

/// <summary>Plays the PC's sound in the Windows viewer (Opus → PCM16 → NAudio, ~200 ms max buffer).</summary>
internal sealed class AudioPlayer : IDisposable
{
    private readonly OpusAudioDecoder _decoder = new();
    private readonly BufferedWaveProvider _buffer;
    private readonly WaveOutEvent _out;
    private readonly short[] _pcm = new short[OpusAudio.FrameShorts];
    private readonly byte[] _bytes = new byte[OpusAudio.FrameShorts * 2];

    public AudioPlayer()
    {
        _buffer = new BufferedWaveProvider(new WaveFormat(OpusAudio.SampleRate, 16, OpusAudio.Channels))
        {
            BufferDuration = TimeSpan.FromMilliseconds(400),
            DiscardOnBufferOverflow = true,   // network burst: drop rather than drift behind the picture
        };
        _out = new WaveOutEvent { DesiredLatency = 120 };
        _out.Init(_buffer);
        _out.Play();
    }

    public void Submit(ReadOnlySpan<byte> packet)
    {
        int n;
        try { n = _decoder.Decode(packet, _pcm); } catch { return; }
        if (n <= 0) return;
        if (_buffer.BufferedDuration > TimeSpan.FromMilliseconds(250)) _buffer.ClearBuffer();   // catch up
        Buffer.BlockCopy(_pcm, 0, _bytes, 0, n * 2);
        _buffer.AddSamples(_bytes, 0, n * 2);
    }

    public void Dispose()
    {
        try { _out.Stop(); } catch { }
        _out.Dispose();
    }
}
