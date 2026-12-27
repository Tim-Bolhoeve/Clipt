using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;

namespace Clipt.Core;

/// <summary>
/// Installed-app plumbing (Velopack): version, update check against GitHub Releases, start with Windows,
/// and the signal that asks the recorder to quit (before an update is applied).
/// Dev builds (run via dotnet exec, not installed) skip everything here.
/// </summary>
public static class AppUpdate
{
    public const string RepoUrl = "https://github.com/Tim-Bolhoeve/Clipt";
    public const string QuitEventName = @"Local\Clipt.Recorder.Quit";
    public const string RecorderMutexName = @"Local\Clipt.Recorder";

    public static UpdateManager Manager() => new(new GithubSource(RepoUrl, null, false));

    public static bool IsInstalled
    {
        get { try { return Manager().IsInstalled; } catch { return false; } }
    }

    /// <summary>Version shown to the user: the installed package version, else the assembly version (dev).</summary>
    public static string Version
    {
        get
        {
            try { var v = Manager().CurrentVersion; if (v != null) return v.ToString(); } catch { }
            var a = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            int plus = a.IndexOf('+');
            return (plus > 0 ? a[..plus] : a) + " (dev)";
        }
    }

    /// <summary>Newer release on GitHub, or null (also when offline, not installed, or GitHub fails: never throws).</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            var m = Manager();
            if (!m.IsInstalled) return null;
            return await m.CheckForUpdatesAsync();
        }
        catch (Exception e)
        {
            Log.Warn($"update check skipped: {e.Message}");
            return null;
        }
    }

    public sealed record ReleaseNotes(string Version, string Text);

    /// <summary>
    /// Notes of every release after the installed version up to the new one, newest first. Falls back to only the new one's when
    /// GitHub doesn't answer in time or says something odd: the popup never waits long and never fails on this.
    /// </summary>
    public static async Task<IReadOnlyList<ReleaseNotes>> NotesAsync(string from, string to, string? latest, string? api = null)
    {
        var only = new[] { new ReleaseNotes(to, Tidy(latest)) };
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Clipt"); // GitHub refuses requests without one
            using var doc = JsonDocument.Parse(await http.GetStringAsync(api ?? RepoUrl.Replace("https://github.com/", "https://api.github.com/repos/") + "/releases?per_page=100"));
            var (min, max) = (Number(from), Number(to));
            if (min == null || max == null) return only;
            var list = doc.RootElement.EnumerateArray()
                .Where(r => !r.GetProperty("draft").GetBoolean() && !r.GetProperty("prerelease").GetBoolean())
                .Select(r => (Number: Number(r.GetProperty("tag_name").GetString()), Text: Tidy(r.GetProperty("body").GetString())))
                .Where(r => r.Number > min && r.Number < max && r.Text.Length > 0)
                .OrderByDescending(r => r.Number).Select(r => new ReleaseNotes(r.Number!.ToString(), r.Text));
            return only.Concat(list).ToList(); // the new version's own notes always come from the update itself
        }
        catch (Exception e)
        {
            Log.Warn($"older release notes skipped: {e.Message}");
            return only;
        }

        static Version? Number(string? tag) => System.Version.TryParse(tag?.TrimStart('v').Split('-', '+', ' ')[0], out var v) ? v : null;
        static string Tidy(string? text) => (text ?? "").Trim('\uFEFF', ' ', '\r', '\n', '\t');
    }

    // ---- start with Windows (HKCU Run → the stable "current" folder of the install) ----

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string RecorderExe => Path.Combine(AppContext.BaseDirectory, "Clipt.Recorder.exe");

    public static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on && File.Exists(RecorderExe)) k.SetValue("Clipt", $"\"{RecorderExe}\" --autostart");
            else if (k.GetValue("Clipt") != null) k.DeleteValue("Clipt", false);
        }
        catch (Exception e) { Log.Warn($"autostart: {e.Message}"); }
    }

    // ---- uninstall (Uninstall.exe in the install folder and the button in Settings) ----

    /// <summary>Velopack's Update.exe, one level above the "current" folder this app runs from.</summary>
    public static string UpdateExe => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Update.exe"));

    public static string UninstallQuestion => T("Uninstall Clipt?\n\nYour clips stay where they are. Clipt closes and is removed from this PC.", "Clipt verwijderen?\n\nJe clips blijven gewoon staan. Clipt sluit af en verdwijnt van deze pc.");

    /// <summary>
    /// Stops the recorder and starts "Update.exe uninstall" (removes the app, shortcuts and the Apps &amp; features entry).
    /// The caller must exit right after, so its files can be removed. False when this is not an installed copy.
    /// </summary>
    public static bool StartUninstall()
    {
        if (!IsInstalled || !File.Exists(UpdateExe)) return false;
        try
        {
            using var ev = EventWaitHandle.OpenExisting(QuitEventName);
            ev.Set();
        }
        catch { } // recorder not running
        Log.Info("uninstall started");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateExe, "uninstall") { UseShellExecute = false });
        return true;
    }
}
