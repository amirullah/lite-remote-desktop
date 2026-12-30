using System.Collections.Concurrent;
using Android.Media;
using RemoteDesktop.Shared.Audio;

namespace RemoteDesktop.Maui;

/// <summary>
/// Plays the PC's sound: Opus packets are decoded on arrival and written to a streaming AudioTrack
/// from a dedicated thread. The queue is kept short (≈200 ms) — if the network bunches packets up we
/// drop the oldest instead of letting latency grow, so sound stays in step with the picture.
/// </summary>
public sealed class AndroidAudioPlayer : IDisposable
{
    private const int MaxQueuedFrames = 10;   // 10 × 20 ms
    private readonly OpusAudioDecoder _decoder = new();
    private readonly BlockingCollection<short[]> _queue = new(new ConcurrentQueue<short[]>());
    private readonly AudioTrack _track;
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly short[] _scratch = new short[OpusAudio.FrameShorts];

    public AndroidAudioPlayer()
    {
        int min = AudioTrack.GetMinBufferSize(OpusAudio.SampleRate, ChannelOut.Stereo, Encoding.Pcm16bit);
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)!
                .SetContentType(AudioContentType.Music)!
                .Build()!)
            .SetAudioFormat(new AudioFormat.Builder()
                .SetSampleRate(OpusAudio.SampleRate)!
                .SetChannelMask(ChannelOut.Stereo)!
                .SetEncoding(Encoding.Pcm16bit)!
                .Build()!)
            .SetBufferSizeInBytes(Math.Max(min, OpusAudio.FrameShorts * 2 * 4))
            .SetTransferMode(AudioTrackMode.Stream)
            .Build();
        _track.Play();
        _thread = new Thread(Run) { IsBackground = true, Name = "LiteRemote-Audio" };
        _thread.Start();
    }

    /// <summary>Called on the network thread for each packet.</summary>
    public void Submit(ReadOnlySpan<byte> packet)
    {
        if (_stop) return;
        int n;
        try { n = _decoder.Decode(packet, _scratch); } catch { return; }
        if (n <= 0) return;
        // Runs on the network thread and may race Dispose(): never throw from here, or the whole
        // session would drop.
        try
        {
            while (_queue.Count >= MaxQueuedFrames && _queue.TryTake(out _)) { }   // stay low-latency
            _queue.TryAdd(_scratch.AsSpan(0, n).ToArray());
        }
        catch (InvalidOperationException) { }
    }

    private void Run()
    {
        try
        {
            foreach (var pcm in _queue.GetConsumingEnumerable())
            {
                if (_stop) break;
                _track.Write(pcm, 0, pcm.Length);   // blocks until the track has room: natural pacing
            }
        }
        catch { /* track released while writing */ }
    }

    public void Dispose()
    {
        _stop = true;
        _queue.CompleteAdding();
        try { _track.Stop(); } catch { }
        try { _thread.Join(500); } catch { }
        try { _track.Release(); } catch { }
    }
}
