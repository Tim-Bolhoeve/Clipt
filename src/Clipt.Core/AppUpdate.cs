using System.Reflection;
using System.Runtime.InteropServices;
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

    // ---- is the user busy? (no update popup during a fullscreen game or presentation) ----

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    /// <summary>True while a fullscreen app / D3D game / presentation runs (QUNS_BUSY, RUNNING_D3D_FULL_SCREEN, PRESENTATION_MODE).</summary>
    public static bool UserBusy()
    {
        try { return SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4; }
        catch { return false; }
    }
}
