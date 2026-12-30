using Microsoft.Extensions.Logging.Abstractions;
using RemoteDesktop.Shared.Audio;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Host.Services;

/// <summary>`--audio-probe`: play a Windows sound, capture it through HostAudioStreamer, decode, report.</summary>
internal static class AudioProbe
{
    private static string LogPath => Path.Combine(Path.GetTempPath(), "literemote-audio-probe.txt");
    private static void Log(string m) => File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {m}{Environment.NewLine}");

    public static int Run()
    {
        File.WriteAllText(LogPath, "");
        int rc = 1;
        var t = new Thread(() => rc = RunCore()) { IsBackground = true };
        t.SetApartmentState(ApartmentState.MTA);   // like the real session thread
        t.Start();
        if (!t.Join(30_000)) Log("TIMEOUT");
        return rc;
    }

    private static int RunCore()
    {
        int packets = 0; double energy = 0; long samples = 0;
        var dec = new OpusAudioDecoder();
        var pcm = new short[OpusAudio.FrameShorts];
        using var s = new HostAudioStreamer(m =>
        {
            if (m.Type != MessageType.AudioFrame) return;
            Interlocked.Increment(ref packets);
            int n = dec.Decode(m.Span, pcm);
            lock (pcm) { for (int i = 0; i < n; i++) energy += pcm[i] * (double)pcm[i]; samples += n; }
        }, NullLogger.Instance);
        Log("starting capture");
        s.Start();
        var wav = Directory.GetFiles(@"C:\Windows\Media", "*.wav").OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
        Log("start ok; playing: " + wav);
        if (wav != null) { using var p = new System.Media.SoundPlayer(wav); p.PlaySync(); }
        Thread.Sleep(500);
        Log("stopping");
        s.Stop();
        Log("stopped");
        double rms = samples > 0 ? Math.Sqrt(energy / samples) : 0;
        Log($"packets={packets} (~{packets * 20} ms of sound)  rms={rms:0}");
        return packets > 0 ? 0 : 1;
    }
}
