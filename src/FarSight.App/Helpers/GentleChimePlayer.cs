using System.IO;
using System.Media;
using System.Text;

namespace FarSight.App.Helpers;

/// <summary>
/// Synthesizes a single soft, warm glass-bell chime in memory (~420ms, gentle 12ms attack,
/// smooth exponential decay, low comfortable volume) with zero external asset files or UI blocking.
/// </summary>
internal static class GentleChimePlayer
{
    private static readonly byte[] SoftBellWav = BuildSoftBellWav();

    public static void PlaySoftChimeAsync()
    {
        Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(SoftBellWav, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                // Ignore if system has no active audio output device
            }
        });
    }

    private static byte[] BuildSoftBellWav()
    {
        const int sampleRate = 44100;
        const double durationSec = 0.48;
        int sampleCount = (int)(sampleRate * durationSec);
        int dataBytes = sampleCount * 2; // 16-bit mono PCM

        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        // Standard RIFF/WAVE PCM header
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);               // PCM chunk size
        bw.Write((short)1);         // PCM format
        bw.Write((short)1);         // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);   // Byte rate
        bw.Write((short)2);         // Block align
        bw.Write((short)16);        // Bits per sample
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);

        // Warm D5 (587.33 Hz) fundamental + gentle octave harmonic (1174.66 Hz) with fast decay
        const double f1 = 587.33;
        const double f2 = 1174.66;
        const double attackSec = 0.014;
        const double masterVolume = 0.22; // Soft, non-startling even on headphones at midnight

        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double attack = t < attackSec ? 0.5 * (1.0 - Math.Cos(Math.PI * t / attackSec)) : 1.0;
            double env1 = Math.Exp(-t * 7.5);
            double env2 = Math.Exp(-t * 15.0);
            double tailFade = t > durationSec - 0.04 ? Math.Max(0.0, (durationSec - t) / 0.04) : 1.0;

            double sample =
                (Math.Sin(2.0 * Math.PI * f1 * t) * env1 +
                 0.18 * Math.Sin(2.0 * Math.PI * f2 * t) * env2)
                * attack * tailFade * masterVolume;

            short pcm = (short)Math.Clamp((int)Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
            bw.Write(pcm);
        }

        return ms.ToArray();
    }
}
