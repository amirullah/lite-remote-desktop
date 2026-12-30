using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RemoteDesktop.Shared.Audio;
using RemoteDesktop.Shared.Protocol;
using Message = RemoteDesktop.Shared.Protocol.Message;

namespace RemoteDesktop.Host.Services;

/// <summary>
/// Captures what the PC is playing (WASAPI loopback of the default speakers), converts it to 48 kHz
/// stereo PCM16, and hands 20 ms Opus packets to <paramref name="send"/>. Silence is not sent, so an idle
/// PC costs no bandwidth. Restarts itself when the default output device changes (headphones in/out).
/// </summary>
internal sealed class HostAudioStreamer : IDisposable
{
    private readonly Action<Message> _send;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private WasapiLoopbackCapture? _capture;
    private OpusAudioEncoder? _encoder;
    private readonly short[] _frame = new short[OpusAudio.FrameShorts];
    private int _filled;            // shorts in _frame
    private double _resamplePos;    // fractional read position for rate conversion
    private float _prevL, _prevR;   // last source sample (linear interpolation across buffers)
    private volatile bool _disposed;
    private volatile bool _wanted;   // Start() called and not Stop()ped — only then auto-restart
    private int _silentFrames;

    public HostAudioStreamer(Action<Message> send, ILogger log) { _send = send; _log = log; }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _wanted = true;
            if (_capture != null) return;
            try
            {
                _encoder ??= new OpusAudioEncoder();
                var cap = new WasapiLoopbackCapture();
                cap.DataAvailable += OnData;
                cap.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) _log.LogInformation("Audio capture stopped: {Msg}", e.Exception.Message);
                    lock (_gate) { if (ReferenceEquals(_capture, cap)) { _capture = null; cap.Dispose(); } }
                    // Device change / glitch: try again shortly while still wanted.
                    if (!_disposed && _wanted) _ = Task.Delay(1500).ContinueWith(_ => { if (_wanted) Start(); });
                };
                cap.StartRecording();
                _capture = cap;
                _log.LogInformation("Audio: streaming {Rate} Hz x{Ch} ({Fmt})", cap.WaveFormat.SampleRate, cap.WaveFormat.Channels, cap.WaveFormat.Encoding);
            }
            catch (Exception ex)
            {
                _log.LogInformation("Audio capture unavailable: {Msg}", ex.Message);   // e.g. no output device
            }
        }
    }

    public void Stop()
    {
        _wanted = false;
        WasapiLoopbackCapture? cap;
        lock (_gate) { cap = _capture; _capture = null; }
        if (cap is null) return;
        try { cap.StopRecording(); } catch { }
        try { cap.Dispose(); } catch { }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (sender is not WasapiLoopbackCapture cap || e.BytesRecorded == 0) return;
        var fmt = cap.WaveFormat;
        int ch = fmt.Channels;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt is WaveFormatExtensible x && x.SubFormat == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);
        int bps = fmt.BitsPerSample / 8;
        int frames = e.BytesRecorded / (bps * ch);
        double step = (double)fmt.SampleRate / OpusAudio.SampleRate;   // source frames per output frame

        float Sample(int frame, int c)
        {
            int o = (frame * ch + c) * bps;
            if (isFloat && bps == 4) return BitConverter.ToSingle(e.Buffer, o);
            if (bps == 2) return BitConverter.ToInt16(e.Buffer, o) / 32768f;
            if (bps == 4) return BitConverter.ToInt32(e.Buffer, o) / 2147483648f;
            return 0;
        }

        lock (_gate)
        {
            // Linear-interpolating resampler (source rate → 48 kHz), first two channels (front L/R).
            while (_resamplePos < frames)
            {
                int i = (int)_resamplePos;
                float t = (float)(_resamplePos - i);
                float l0 = i == 0 ? _prevL : Sample(i - 1, 0), l1 = Sample(i, 0);
                float r0 = i == 0 ? _prevR : Sample(i - 1, Math.Min(1, ch - 1)), r1 = Sample(i, Math.Min(1, ch - 1));
                float l = l0 + (l1 - l0) * t, r = r0 + (r1 - r0) * t;
                _frame[_filled++] = (short)Math.Clamp(l * 32767f, -32768f, 32767f);
                _frame[_filled++] = (short)Math.Clamp(r * 32767f, -32768f, 32767f);
                if (_filled == OpusAudio.FrameShorts) { Flush(); _filled = 0; }
                _resamplePos += step;
            }
            _resamplePos -= frames;
            if (frames > 0) { _prevL = Sample(frames - 1, 0); _prevR = Sample(frames - 1, Math.Min(1, ch - 1)); }
        }
    }

    private void Flush()
    {
        bool silent = true;
        foreach (var s in _frame) if (s > 64 || s < -64) { silent = false; break; }
        // Send a few silent frames after sound stops (lets the viewer's decoder fade out), then nothing.
        if (silent) { if (++_silentFrames > 5) return; } else _silentFrames = 0;
        try
        {
            var packet = _encoder!.Encode(_frame);
            var buf = packet.ToArray();
            _send(new Message(MessageType.AudioFrame, buf));
        }
        catch { /* never let audio take the session down */ }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
