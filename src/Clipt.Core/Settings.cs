using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clipt.Core;

/// <summary>User settings, stored as JSON in %APPDATA%\Clipt\settings.json. Defaults follow PLAN.md section 6.</summary>
public sealed class Settings
{
    /// <summary>Folder the user picks; Clipt writes into its own subfolders there ("Clipt", "Clipt exports").</summary>
    public string MainFolder { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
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
    public bool ClipboardAfterExport { get; set; } = true;
    /// <summary>"original" or "small".</summary>
    public string DefaultExport { get; set; } = "original";
    /// <summary>Size limit for the small export in MB (decimal); the file always ends up at or below limit − 0.05 MB.</summary>
    public int SizeLimitMB { get; set; } = DiscordFreeMB;
    /// <summary>What Discord allows without Nitro (20 MB since August 2026, 10 MB before).</summary>
    public const int DiscordFreeMB = 20;
    public const int MaxSizeLimitMB = 1000;
    /// <summary>Which one-time changes this file already had, see <see cref="Migrate"/>.</summary>
    public int Version { get; set; } = 0;
    public string LastExportFolder { get; set; } = "";
    /// <summary>Limit for the clips folder in GB (decimal); 0 = no limit. Over it: warning, or cleanup when AutoCleanup.</summary>
    public int MaxStorageGB { get; set; } = 50;
    /// <summary>Delete the oldest non-favourite clips when the folder is over MaxStorageGB.</summary>
    public bool AutoCleanup { get; set; } = false;
    /// <summary>Start the recorder when Windows starts (installed builds only).</summary>
    public bool StartWithWindows { get; set; } = true;
    /// <summary>UI language: "en" (default) or "nl".</summary>
    public string Language { get; set; } = "en";
    /// <summary>"system" (default: follow the Windows light/dark app mode), "dark" or "light".</summary>
    public string Theme { get; set; } = "system";
    /// <summary>Extra process names (without .exe) left out of the desktop track. UI for this comes after v1.</summary>
    public List<string> ExcludedApps { get; set; } = new();

    /// <summary>Named after the app (not "clips") so it never mixes with a folder the user already has.</summary>
    [JsonIgnore] public string ClipsFolder => Path.Combine(MainFolder, "Clipt");
    /// <summary>Clips folder before 0.5.2; recognised clips are moved to <see cref="ClipsFolder"/> on start.</summary>
    [JsonIgnore] public string OldClipsFolder => Path.Combine(MainFolder, "clips");
    /// <summary>Rolling recording buffer: local app data (hidden, not roaming), out of sight of the user.</summary>
    [JsonIgnore] public static string BufferFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clipt", "buffer");
    /// <summary>Where the buffer lived before 0.5.1 (inside the main folder); cleaned up on start.</summary>
    [JsonIgnore] public string OldBufferFolder => Path.Combine(MainFolder, "buffer");
    [JsonIgnore] public string ExportsFolder => Path.Combine(MainFolder, "Clipt exports");

    public static string AppDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clipt");
    /// <summary>The video editor's project (written by the window, read by the recorder's cleanup).</summary>
    public static string ProjectFile => Path.Combine(AppDataFolder, "project.json");
    public static string DefaultPath => Path.Combine(AppDataFolder, "settings.json");

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Json), Json)!;

    /// <summary>True when a change needs the recorder to restart its capture pipeline.</summary>
    public bool CaptureDiffers(Settings o) =>
        MainFolder != o.MainFolder || Monitor != o.Monitor || Height != o.Height || Aspect != o.Aspect || Fps != o.Fps ||
        BitrateMbps != o.BitrateMbps || Encoder != o.Encoder || SecondsBack != o.SecondsBack || SecondsAfter != o.SecondsAfter ||
        RecordCursor != o.RecordCursor || RecordDiscord != o.RecordDiscord || Microphone != o.Microphone ||
        !ExcludedApps.SequenceEqual(o.ExcludedApps);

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
        s.Migrate();
        s.Clamp();
        // Writes new keys with their defaults; only when the text changes, so file watchers don't loop.
        try
        {
            string json = JsonSerializer.Serialize(s, Json);
            if (!File.Exists(path) || File.ReadAllText(path) != json) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, json); }
        }
        catch (IOException) { }
        return s;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>Once per file: moves old defaults along, so a value the user picks afterwards is left alone.</summary>
    void Migrate()
    {
        if (Version < 1 && SizeLimitMB == 10) SizeLimitMB = DiscordFreeMB; // the default up to 0.6.0
        Version = Math.Max(Version, 1);
    }

    void Clamp()
    {
        Fps = Math.Clamp(Fps, 15, 240);
        Height = Math.Clamp(Height, 360, 4320);
        SecondsBack = Math.Clamp(SecondsBack, 5, 600);
        SecondsAfter = Math.Clamp(SecondsAfter, 0, 10);
        BitrateMbps = Math.Clamp(BitrateMbps, 0, 150);
        SizeLimitMB = Math.Clamp(SizeLimitMB, 1, MaxSizeLimitMB);
        MaxStorageGB = Math.Clamp(MaxStorageGB, 0, 100_000);
        if (DefaultExport != "small") DefaultExport = "original";
    }

    /// <summary>Width/height ratio of the output, or null for the monitor's own ratio.</summary>
    [JsonIgnore] public double? AspectRatio => Aspect.Trim() switch
    {
        "native" => null,
        var a when a.Split(':') is [var w, var h] && double.TryParse(w, out var dw) && double.TryParse(h, out var dh) && dh > 0 => dw / dh,
        _ => 16.0 / 9.0,
    };

    public long BitrateFor(int width, int height, int fps) =>
        BitrateMbps > 0 ? BitrateMbps * 1_000_000L : (long)Math.Round(width * (double)height * fps * 0.16 / 1e6) * 1_000_000L;
}
