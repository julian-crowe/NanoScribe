using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace NanoScribe.Asr;

public sealed class InstalledPack
{
    public string FileName { get; set; } = "";
    public List<string> Langs { get; set; } = new();
    public bool BuiltIn { get; set; }
}

public sealed record LanguageOption(string PackFileName, string LangCode, bool BuiltIn)
{
    public string DisplayName
    {
        get
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(LangCode.Replace('_', '-'));
                string name = string.IsNullOrWhiteSpace(culture.EnglishName) ? LangCode : culture.EnglishName;
                return $"{name} ({LangCode})";
            }
            catch
            {
                return LangCode;
            }
        }
    }

    public override string ToString() => DisplayName;
}

internal sealed class PackSettings
{
    public string ActivePack { get; set; } = ModelPackManager.BundledAsrFile;
    public string ActiveLang { get; set; } = ModelPackManager.DefaultLang;
    public bool MigratedToEnV11 { get; set; }
    public List<InstalledPack> Packs { get; set; } = new();
}

/// <summary>
/// Manages bundled and user-imported .tzf / .tzf.gz language packs completely offline
/// inside %LocalAppData%\NanoScribe\models\. Zero network code.
/// </summary>
public sealed class ModelPackManager
{
    public const string BundledAsrFile = "en.tzf";
    public const string VadFile = "silero_vad.onnx";
    public const string ParaFile = "tinypar.tpar";
    public const string DefaultLang = "en";
    public const string ModelsDownloadUrl = "https://github.com/dkaraush/tinyasr/tree/main/models";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public string ModelsDir { get; }
    private readonly string _settingsPath;
    private PackSettings _settings;

    public ModelPackManager()
    {
        ModelsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NanoScribe", "models");
        Directory.CreateDirectory(ModelsDir);
        _settingsPath = Path.Combine(ModelsDir, "packs.json");
        _settings = LoadSettings();
        if (!_settings.MigratedToEnV11)
        {
            if (_settings.ActivePack.Equals("en-es-it-pt.tzf", StringComparison.OrdinalIgnoreCase) &&
                _settings.ActiveLang.Equals("en", StringComparison.OrdinalIgnoreCase))
            {
                _settings.ActivePack = BundledAsrFile;
            }
            _settings.MigratedToEnV11 = true;
            SaveSettings();
        }
    }

    public string GetVadPath() => Path.Combine(ModelsDir, VadFile);
    public string GetParaPath() => Path.Combine(ModelsDir, ParaFile);

    public (string packFile, string langCode) GetActiveSelection()
    {
        string path = Path.Combine(ModelsDir, _settings.ActivePack);
        if (File.Exists(path))
        {
            return (_settings.ActivePack, _settings.ActiveLang);
        }
        return (BundledAsrFile, DefaultLang);
    }

    public void SetActiveSelection(string packFileName, string langCode)
    {
        _settings.ActivePack = packFileName;
        _settings.ActiveLang = langCode;
        SaveSettings();
    }

    public List<InstalledPack> GetInstalledPacks()
    {
        var valid = _settings.Packs
            .Where(p => !string.IsNullOrWhiteSpace(p.FileName) &&
                        File.Exists(Path.Combine(ModelsDir, p.FileName)) &&
                        p.Langs.Count > 0)
            .ToList();

        if (valid.All(p => !p.FileName.Equals(BundledAsrFile, StringComparison.OrdinalIgnoreCase)))
        {
            valid.Insert(0, new InstalledPack
            {
                FileName = BundledAsrFile,
                Langs = new List<string> { "en" },
                BuiltIn = true
            });
        }
        return valid;
    }

    public List<LanguageOption> GetLanguageOptions()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<LanguageOption>();

        foreach (var pack in GetInstalledPacks().OrderByDescending(p => p.BuiltIn))
        {
            foreach (var code in pack.Langs)
            {
                if (seen.Add(code))
                {
                    result.Add(new LanguageOption(pack.FileName, code, pack.BuiltIn));
                }
            }
        }
        return result;
    }

    public void RegisterPack(string fileName, List<string> langs)
    {
        _settings.Packs.RemoveAll(p => p.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        _settings.Packs.Add(new InstalledPack
        {
            FileName = fileName,
            Langs = langs,
            BuiltIn = fileName.Equals(BundledAsrFile, StringComparison.OrdinalIgnoreCase)
        });
        SaveSettings();
    }

    public bool RemovePack(string fileName)
    {
        if (fileName.Equals(BundledAsrFile, StringComparison.OrdinalIgnoreCase))
            return false;

        string target = Path.Combine(ModelsDir, fileName);
        if (File.Exists(target)) File.Delete(target);

        _settings.Packs.RemoveAll(p => p.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (_settings.ActivePack.Equals(fileName, StringComparison.OrdinalIgnoreCase))
        {
            _settings.ActivePack = BundledAsrFile;
            _settings.ActiveLang = DefaultLang;
        }
        SaveSettings();
        return true;
    }

    public void EnsureBundledModelsExtracted()
    {
        string modelsSrcDir = Path.Combine(AppContext.BaseDirectory, "models");
        ExtractGzipIfNeeded(Path.Combine(modelsSrcDir, "en.tzf.gz"), Path.Combine(ModelsDir, BundledAsrFile));
        ExtractGzipIfNeeded(Path.Combine(modelsSrcDir, "silero_vad.onnx.gz"), GetVadPath());
        string paraGz = Path.Combine(modelsSrcDir, "tinypar.tpar.gz");
        if (File.Exists(paraGz))
        {
            try { ExtractGzipIfNeeded(paraGz, GetParaPath()); } catch { }
        }
    }

    /// <summary>
    /// Copies a user-selected .tzf or .tzf.gz file into %LocalAppData%\NanoScribe\models\,
    /// auto-detecting gzip via magic bytes 0x1F 0x8B.
    /// </summary>
    public string StagePackFromFile(string sourcePath)
    {
        string baseName = Path.GetFileName(sourcePath);
        if (baseName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            baseName = baseName[..^3];
        if (baseName.EndsWith(".tzf", StringComparison.OrdinalIgnoreCase))
            baseName = baseName[..^4];

        var safeChars = baseName.Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray();
        string cleanBase = new string(safeChars);
        if (string.IsNullOrWhiteSpace(cleanBase))
            cleanBase = $"pack_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        string finalName = $"{cleanBase}.tzf";
        if (finalName.Equals(BundledAsrFile, StringComparison.OrdinalIgnoreCase))
            finalName = $"{cleanBase}_custom.tzf";

        string outPath = Path.Combine(ModelsDir, finalName);
        string tmpPath = outPath + ".importing.tmp";

        using (var fsIn = File.OpenRead(sourcePath))
        {
            int b0 = fsIn.ReadByte();
            int b1 = fsIn.ReadByte();
            fsIn.Position = 0;
            bool isGzip = b0 == 0x1F && b1 == 0x8B;

            using Stream src = isGzip ? new GZipStream(fsIn, CompressionMode.Decompress) : fsIn;
            using var fsOut = File.Create(tmpPath);
            src.CopyTo(fsOut, 65536);
        }

        File.Move(tmpPath, outPath, overwrite: true);
        return outPath;
    }

    private static void ExtractGzipIfNeeded(string gzPath, string outPath)
    {
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024) return;
        if (!File.Exists(gzPath))
            throw new FileNotFoundException($"Missing bundled model file: {gzPath}");

        string tmp = outPath + ".tmp";
        using (var fsIn = File.OpenRead(gzPath))
        using (var gz = new GZipStream(fsIn, CompressionMode.Decompress))
        using (var fsOut = File.Create(tmp))
        {
            gz.CopyTo(fsOut, 65536);
        }
        File.Move(tmp, outPath, overwrite: true);
    }

    private PackSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<PackSettings>(File.ReadAllText(_settingsPath));
                if (loaded != null) return loaded;
            }
        }
        catch { }
        return new PackSettings();
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, JsonOpts));
        }
        catch { }
    }
}
