namespace Clipt.Core.Audio;

/// <summary>A sound channel: every channel with sound becomes its own track in a clip. Title is what is written in the file.</summary>
public sealed record Channel(string Id, string Title, long Bitrate);

/// <summary>What the user chose for an app on the Audio page. Name = how to show it while it isn't running.</summary>
public sealed class AppRule
{
    public string Channel { get; set; } = Channels.Game;
    public string Name { get; set; } = "";
}

/// <summary>Which app goes into which channel. Apps are known by the name of their exe: lower case, without .exe.</summary>
public static class Channels
{
    public const string Game = "game", Chat = "chat", Media = "media", Aux = "aux", Mic = "mic";
    /// <summary>Not recorded at all.</summary>
    public const string Off = "off";
    public const int MaxVolume = 200;

    public static readonly IReadOnlyList<Channel> All = new Channel[]
    {
        new(Game, "Game", 192_000), new(Chat, "Chat", 160_000), new(Media, "Media", 192_000), new(Aux, "Aux", 160_000), new(Mic, "Microphone", 160_000),
    };

    static readonly HashSet<string> ChatApps = new()
    {
        "discord", "discordptb", "discordcanary", "vesktop", "teamspeak", "ts3client_win64", "ts3client_win32", "mumble", "skype", "ms-teams", "teams",
        "zoom", "slack", "telegram", "whatsapp", "whatsapp.root", "signal", "guilded", "element",
    };
    static readonly HashSet<string> MediaApps = new()
    {
        "chrome", "firefox", "msedge", "opera", "brave", "vivaldi", "arc", "zen", "librewolf", "waterfox", "thorium", "chromium",
        "spotify", "applemusic", "itunes", "amplibraryagent", "tidal", "deezer", "amazon music", "youtube music", "foobar2000", "musicbee", "aimp", "winamp",
        "vlc", "mpc-hc64", "mpc-hc", "mpc-be64", "mpv", "potplayermini64", "wmplayer", "microsoft.media.player", "netflix", "plex", "clipt",
    };
    /// <summary>Programs that play your mic or other sound again (your voice would be in the clip twice), and Windows' own mixer.</summary>
    static readonly HashSet<string> Routers = new()
    {
        "steelseriessonar", "nvidia broadcast", "voicemeeter", "voicemeeterpro", "voicemeeter8", "voicemeeter8x64",
        "voicemeeterpro_x64", "voicemeeter_x64", "audiodg", "audiorelay", "obs64", "obs32", "clipt.recorder",
    };

    public static string Key(string exe) => exe.Trim().ToLowerInvariant() is var n && n.EndsWith(".exe") ? n[..^4] : n;
    public static bool IsRouter(string app) => Routers.Contains(app);
    public static string Default(string app) => ChatApps.Contains(app) ? Chat : MediaApps.Contains(app) ? Media : Game;
    /// <summary>Known chat apps are recorded from their start on, so the first word isn't lost.</summary>
    public static bool IsChatApp(string app) => ChatApps.Contains(app);

    /// <summary>Channel of an app: the user's choice, else the default.</summary>
    public static string Of(Settings s, string app) =>
        IsRouter(app) ? Off : s.Apps.TryGetValue(app, out var r) ? r.Channel : Default(app);
}
