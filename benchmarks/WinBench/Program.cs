using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NanoScribe.Asr;
using NanoScribe.Polish;

string? mode = null;
string? audioPath = null;
string? ggufPath = null;
string? outJsonPath = null;
double trimSeconds = 0;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i].ToLowerInvariant())
    {
        case "--mode" when i + 1 < args.Length:
            mode = args[++i].ToLowerInvariant();
            break;
        case "--audio" when i + 1 < args.Length:
            audioPath = args[++i];
            break;
        case "--gguf" when i + 1 < args.Length:
            ggufPath = args[++i];
            break;
        case "--out" when i + 1 < args.Length:
            outJsonPath = args[++i];
            break;
        case "--trim-seconds" when i + 1 < args.Length:
            double.TryParse(args[++i], out trimSeconds);
            break;
    }
}

if (string.IsNullOrWhiteSpace(mode) || string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
{
    Console.Error.WriteLine("Usage: WinBench --mode <tinyasr|rules|gguf> --audio <file.mp3|wav|pcm> [--gguf <model.gguf>] [--trim-seconds <N>] [--out <result.json>]");
    return 1;
}

float[] pcm = LoadPcm16kMono(audioPath, trimSeconds);
double durationSec = pcm.Length / 16000.0;

var swTotal = Stopwatch.StartNew();

using var asr = new TinyAsrEngine();
var swAsrLoad = Stopwatch.StartNew();
bool ok = await asr.InitializeAsync();
swAsrLoad.Stop();
if (!ok)
{
    Console.Error.WriteLine($"TinyASR initialization failed: {asr.LastError}");
    return 1;
}

await asr.StartSessionAsync();
var swStream = Stopwatch.StartNew();
const int chunkSize = 1600; // 100 ms chunks at 16 kHz
for (int offset = 0; offset < pcm.Length; offset += chunkSize)
{
    int len = Math.Min(chunkSize, pcm.Length - offset);
    float[] chunk = new float[len];
    Array.Copy(pcm, offset, chunk, 0, len);
    asr.PushAudioAsync(chunk, len);
}
string rawTranscript = await asr.FinishSessionAsync();
swStream.Stop();

long polishColdMs = 0;
long polishHotMs = 0;
string finalOutput = rawTranscript;

if (mode == "rules")
{
    var swRules = Stopwatch.StartNew();
    finalOutput = RuleBasedCleaner.Clean(rawTranscript, allowMultiLineLists: true);
    swRules.Stop();
    polishColdMs = swRules.ElapsedMilliseconds;
    polishHotMs = polishColdMs;
}
else if (mode == "gguf")
{
    using var polish = new SmartPolishEngine();
    bool prevEnabled = polish.IsEnabled;
    polish.IsEnabled = true;

    if (!string.IsNullOrWhiteSpace(ggufPath))
    {
        if (!File.Exists(ggufPath))
        {
            Console.Error.WriteLine($"GGUF model not found: {ggufPath}");
            polish.IsEnabled = prevEnabled;
            return 1;
        }
        var (impOk, impMsg) = await polish.ImportGgufAsync(ggufPath);
        if (!impOk)
        {
            Console.Error.WriteLine($"GGUF import failed: {impMsg}");
            polish.IsEnabled = prevEnabled;
            return 1;
        }
        // Unload after import so the first timed pass measures a true Cold Start
        polish.UnloadAsync();
        await Task.Delay(200);
    }

    var swCold = Stopwatch.StartNew();
    finalOutput = await polish.PolishAsync(rawTranscript, "en", allowMultiLineLists: true);
    swCold.Stop();
    polishColdMs = swCold.ElapsedMilliseconds;

    var swHot = Stopwatch.StartNew();
    finalOutput = await polish.PolishAsync(rawTranscript, "en", allowMultiLineLists: true);
    swHot.Stop();
    polishHotMs = swHot.ElapsedMilliseconds;

    polish.IsEnabled = prevEnabled;
}

swTotal.Stop();

int words = finalOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
Console.WriteLine($"RESULT|mode={mode}|durationSec={durationSec:F2}|asrLoadMs={swAsrLoad.ElapsedMilliseconds}|asrStreamAndFinishMs={swStream.ElapsedMilliseconds}|polishColdMs={polishColdMs}|polishHotMs={polishHotMs}|words={words}");

if (!string.IsNullOrWhiteSpace(outJsonPath))
{
    var payload = new
    {
        mode,
        audioDurationSec = Math.Round(durationSec, 2),
        asrLoadMs = swAsrLoad.ElapsedMilliseconds,
        asrStreamAndFinishMs = swStream.ElapsedMilliseconds,
        polishColdMs,
        polishHotMs,
        words,
        rawTranscript,
        finalTranscript = finalOutput
    };
    File.WriteAllText(outJsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
}

return 0;

static float[] LoadPcm16kMono(string path, double trimSec)
{
    float[] samples;
    if (path.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase))
    {
        byte[] bytes = File.ReadAllBytes(path);
        samples = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
    }
    else
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider mono = reader.WaveFormat.Channels == 1
            ? reader
            : new StereoToMonoSampleProvider(reader);
        ISampleProvider resampled = reader.WaveFormat.SampleRate == 16000
            ? mono
            : new WdlResamplingSampleProvider(mono, 16000);

        var list = new List<float>(16000 * 60);
        float[] buf = new float[16000];
        int read;
        while ((read = resampled.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < read; i++) list.Add(buf[i]);
        }
        samples = list.ToArray();
    }

    if (trimSec > 0)
    {
        int start = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) > 0.02f)
            {
                start = Math.Max(0, i - 1600);
                break;
            }
        }
        int targetLen = Math.Min(samples.Length - start, (int)(trimSec * 16000));
        float[] sliced = new float[targetLen];
        Array.Copy(samples, start, sliced, 0, targetLen);
        return sliced;
    }

    return samples;
}
