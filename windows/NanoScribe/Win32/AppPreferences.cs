using System.IO;
using System.Text.Json;

namespace NanoScribe.Win32;

public sealed class AppPreferencesData
{
    public bool LiveTranscriptPreview { get; set; } = true; // ON by default
}

public static class AppPreferences
{
    private static readonly string PrefsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NanoScribe",
        "app_settings.json");

    private static AppPreferencesData? _cached;

    public static bool LiveTranscriptPreview
    {
        get => Load().LiveTranscriptPreview;
        set
        {
            var data = Load();
            data.LiveTranscriptPreview = value;
            Save(data);
        }
    }

    private static AppPreferencesData Load()
    {
        if (_cached != null) return _cached;
        try
        {
            if (File.Exists(PrefsPath))
            {
                _cached = JsonSerializer.Deserialize<AppPreferencesData>(File.ReadAllText(PrefsPath)) ?? new AppPreferencesData();
                return _cached;
            }
        }
        catch { }
        _cached = new AppPreferencesData();
        return _cached;
    }

    private static void Save(AppPreferencesData data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrefsPath)!);
            File.WriteAllText(PrefsPath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
