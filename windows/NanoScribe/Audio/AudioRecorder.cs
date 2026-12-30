using NAudio.Wave;

namespace NanoScribe.Audio;

public sealed record MicDevice(int DeviceNumber, string Name);

/// <summary>
/// Captures 16 kHz mono 16-bit PCM microphone audio and converts it to float [-1, 1]
/// while computing real-time normalized RMS loudness for the 60fps reactive HUD waveform.
/// </summary>
public sealed class AudioRecorder : IDisposable
{
    private const int SampleRate = 16_000;
    private const int BufferMs = 30;

    private WaveInEvent? _waveIn;
    private readonly object _lock = new();

    public event Action<float[], int>? AudioChunkReady;
    public event Action<float>? AudioLevelChanged;

    public static List<MicDevice> GetInputDevices()
    {
        var list = new List<MicDevice>();
        int count = WaveInEvent.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            var caps = WaveInEvent.GetCapabilities(i);
            list.Add(new MicDevice(i, caps.ProductName));
        }
        return list;
    }

    public bool Start(int deviceNumber = 0)
    {
        lock (_lock)
        {
            StopInternal();
            try
            {
                if (WaveInEvent.DeviceCount <= 0) return false;
                int safeDevice = deviceNumber >= 0 && deviceNumber < WaveInEvent.DeviceCount ? deviceNumber : 0;

                var waveIn = new WaveInEvent
                {
                    DeviceNumber = safeDevice,
                    WaveFormat = new WaveFormat(SampleRate, 16, 1),
                    BufferMilliseconds = BufferMs,
                    NumberOfBuffers = 4
                };
                waveIn.DataAvailable += OnDataAvailable;
                waveIn.StartRecording();
                _waveIn = waveIn;
                return true;
            }
            catch
            {
                StopInternal();
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
        AudioLevelChanged?.Invoke(0f);
    }

    private void StopInternal()
    {
        if (_waveIn != null)
        {
            try
            {
                _waveIn.DataAvailable -= OnDataAvailable;
                _waveIn.StopRecording();
            }
            catch { }
            try { _waveIn.Dispose(); } catch { }
            _waveIn = null;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        int sampleCount = e.BytesRecorded / 2;
        if (sampleCount <= 0) return;

        var floats = new float[sampleCount];
        double sumSq = 0.0;

        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BitConverter.ToInt16(e.Buffer, i * 2);
            float v = sample / 32768f;
            floats[i] = v;
            sumSq += v * v;
        }

        double rms = Math.Sqrt(sumSq / sampleCount);
        double db = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -100.0;
        float normalized = (float)Math.Clamp((db + 52.0) / 40.0, 0.0, 1.0);

        AudioLevelChanged?.Invoke(normalized);
        AudioChunkReady?.Invoke(floats, sampleCount);
    }

    public void Dispose() => Stop();
}
