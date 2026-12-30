using System.IO;
using System.Media;

namespace NanoScribe.Audio;

/// <summary>
/// Synthesizes two crisp, ultra-short (~55ms) in-memory UI chimes for hotkey press & release.
/// Zero external audio files, zero latency.
/// </summary>
public sealed class SoundFeedback
{
    private readonly byte[] _startWav;
    private readonly byte[] _stopWav;

    public bool Enabled { get; set; } = true;

    public SoundFeedback()
    {
        // Soft ascending glass ping on start (640 Hz -> 920 Hz, 58ms)
        _startWav = SynthesizeTone(freqStart: 640.0, freqEnd: 920.0, durationMs: 58, volume: 0.18);
        // Soft descending gentle tick on stop (720 Hz -> 480 Hz, 50ms)
        _stopWav = SynthesizeTone(freqStart: 720.0, freqEnd: 480.0, durationMs: 50, volume: 0.16);
    }

    public void PlayStart()
    {
        if (!Enabled) return;
        PlayAsync(_startWav);
    }

    public void PlayStop()
    {
        if (!Enabled) return;
        PlayAsync(_stopWav);
    }

    private static void PlayAsync(byte[] wavBytes)
    {
        Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(wavBytes, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch
            {
                // Ignore audio playback errors if no output device is attached
            }
        });
    }

    private static byte[] SynthesizeTone(double freqStart, double freqEnd, int durationMs, double volume)
    {
        const int sampleRate = 44100;
        int sampleCount = sampleRate * durationMs / 1000;
        int dataSize = sampleCount * 2;

        using var ms = new MemoryStream(44 + dataSize);
        using var bw = new BinaryWriter(ms);

        // RIFF / WAVE header (16-bit mono PCM)
        bw.Write("RIFF"u8);
        bw.Write(36 + dataSize);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataSize);

        double phase = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleCount;
            double freq = freqStart + (freqEnd - freqStart) * t;
            phase += 2.0 * Math.PI * freq / sampleRate;

            // Smooth raised-cosine fade in (15%) and exponential-like fade out (85%)
            double env = t < 0.15
                ? 0.5 * (1.0 - Math.Cos(Math.PI * (t / 0.15)))
                : Math.Pow(1.0 - ((t - 0.15) / 0.85), 1.6);

            double sample = Math.Sin(phase) * env * volume;
            bw.Write((short)Math.Clamp(sample * 32767.0, short.MinValue, short.MaxValue));
        }

        return ms.ToArray();
    }
}
