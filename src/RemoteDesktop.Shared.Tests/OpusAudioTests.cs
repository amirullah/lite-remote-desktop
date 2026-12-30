using RemoteDesktop.Shared.Audio;
using Xunit;

namespace RemoteDesktop.Shared.Tests;

public class OpusAudioTests
{
    [Fact]
    public void SineSurvivesRoundTrip()
    {
        var enc = new OpusAudioEncoder();
        var dec = new OpusAudioDecoder();
        var pcm = new short[OpusAudio.FrameShorts];
        var outPcm = new short[OpusAudio.FrameShorts];
        double energy = 0; int t = 0;
        for (int f = 0; f < 10; f++)
        {
            for (int i = 0; i < OpusAudio.FrameSamples; i++, t++)
            {
                short v = (short)(8000 * Math.Sin(2 * Math.PI * 440 * t / OpusAudio.SampleRate));
                pcm[2 * i] = v; pcm[2 * i + 1] = v;
            }
            var packet = enc.Encode(pcm);
            Assert.InRange(packet.Length, 10, OpusAudio.MaxPacket);
            int n = dec.Decode(packet.Span, outPcm);
            Assert.Equal(OpusAudio.FrameShorts, n);
            if (f >= 5) foreach (var s in outPcm) energy += s * (double)s;   // after codec warm-up
        }
        double rms = Math.Sqrt(energy / (5.0 * OpusAudio.FrameShorts));
        Assert.InRange(rms, 3000, 8000);   // sine of amplitude 8000 has RMS ≈ 5657
    }
}
