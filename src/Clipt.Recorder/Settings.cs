using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clipt.Recorder;

/// <summary>User settings, stored as JSON in %APPDATA%\Clipt\settings.json. Defaults follow PLAN.md section 6.</summary>
public sealed class Settings
{
    public string MainFolder { get; set; } = @"C:\Clipt";
    /// <summary>"primary" or a DXGI device name such as \\.\DISPLAY2.</summary>
    public string Monitor { get; set; } = "primary";
    public int Height { get; set; } = 1080;
    /// <summary>"16:9", "21:9", "4:3", "1:1" or "native".</summary>
    public string Aspect { get; set; } = "16:9";
    public int Fps { get; set; } = 60;
    /// <summary>0 = auto (≈0.16 bit per pixel per frame).</summary>
    public int BitrateMbps { get; set; } = 0;
    /// <summary>"auto", "h264_nvenc" or "h264_amf".</summary>
    public string Encoder { get; set; } = "auto";
    public int SecondsBack { get; set; } = 60;
    public int SecondsAfter { get; set; } = 0;
    public string Hotkey { get; set; } = "Alt+Z";
    public bool RecordCursor { get; set; } = true;
    public bool RecordDiscord { get; set; } = true;
    /// <summary>"default", "none" or a WASAPI endpoint id.</summary>
    public string Microphone { get; set; } = "default";
    public bool ClipSound { get; set; } = true;
    /// <summary>Extra process names (without .exe) left out of the desktop track. UI for this comes after v1.</summary>
    public List<string> ExcludedApps { get; set; } = new();

    [JsonIgnore] public string ClipsFolder => Path.Combine(MainFolder, "clips");
    [JsonIgnore] public string BufferFolder => Path.Combine(MainFolder, "buffer");

    public static string AppDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clipt");
    public static string DefaultPath => Path.Combine(AppDataFolder, "settings.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static Settings LoadOrCreate(string path)
    {
        Settings s;
        try
        {
            s = File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new() : new();
        }
        catch (Exception e)
        {
            Log.Warn($"settings.json unreadable, using defaults: {e.Message}");
            s = new();
        }
        s.Clamp();
        s.Save(path); // writes new keys with their defaults
        return s;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    void Clamp()
    {
        Fps = Math.Clamp(Fps, 15, 240);
        Height = Math.Clamp(Height, 360, 4320);
        SecondsBack = Math.Clamp(SecondsBack, 5, 600);
        SecondsAfter = Math.Clamp(SecondsAfter, 0, 10);
        BitrateMbps = Math.Clamp(BitrateMbps, 0, 150);
    }

    /// <summary>Width/height ratio of the output, or null for the monitor's own ratio.</summary>
    public double? AspectRatio => Aspect.Trim() switch
    {
        "native" => null,
        var a when a.Split(':') is [var w, var h] && double.TryParse(w, out var dw) && double.TryParse(h, out var dh) && dh > 0 => dw / dh,
        _ => 16.0 / 9.0,
    };

    public long BitrateFor(int width, int height, int fps) =>
        BitrateMbps > 0 ? BitrateMbps * 1_000_000L : (long)Math.Round(width * (double)height * fps * 0.16 / 1e6) * 1_000_000L;
}
