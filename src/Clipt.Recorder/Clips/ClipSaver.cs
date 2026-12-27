using Clipt.Core;
using Clipt.Core.Audio;
using System.Diagnostics;
using System.Text;
using Clipt.Recorder.Buffer;
using Clipt.Recorder.Win32;

namespace Clipt.Recorder.Clips;

/// <summary>
/// Turns the last N seconds of the ring into &lt;main folder&gt;\Clipt\&lt;Game&gt;\&lt;Game&gt; yyyy-MM-dd HH-mm-ss.mp4.
/// Segments are byte-concatenated (one continuous TS stream), then ffmpeg stream-copies video and the
/// separate audio tracks and adds a mixed track first (the one every player/Discord plays).
/// </summary>
public sealed class ClipSaver
{
    Settings _settings;
    public Settings Settings { set => _settings = value; }
    readonly SegmentRing _ring;
    /// <summary>Which audio tracks have sound between two moments: number in the ring and title.</summary>
    readonly Func<double, double, IReadOnlyList<(int Index, string Title)>> _tracks;
    int _busy;

    public ClipSaver(Settings settings, SegmentRing ring, Func<double, double, IReadOnlyList<(int Index, string Title)>> tracks)
    {
        _settings = settings;
        _ring = ring;
        _tracks = tracks;
    }

    public bool Busy => Volatile.Read(ref _busy) > 0;

    /// <summary>Starts saving a clip that ends now (+ SecondsAfter). Reports the file path or an error.</summary>
    public void SaveAsync(Action<string> onSaved, Action<string> onError)
    {
        double pressed = Clock.Now;
        string game = GameDetector.CurrentName();
        var stamp = DateTime.Now;
        Interlocked.Increment(ref _busy);
        Task.Run(() =>
        {
            try { onSaved(Save(pressed, game, stamp)); }
            catch (Exception e) { Log.Error("clip save failed", e); onError(e.Message); }
            finally { Interlocked.Decrement(ref _busy); }
        });
    }

    string Save(double pressed, string game, DateTime stamp)
    {
        var sw = Stopwatch.StartNew();
        double end = pressed + _settings.SecondsAfter;
        double start = pressed - _settings.SecondsBack;

        // Wait until the segment containing 'end' has been closed (≤ 1 s, keyframe interval).
        while (_ring.LastEnd < end && sw.Elapsed.TotalSeconds < _settings.SecondsAfter + 5) Thread.Sleep(50);
        var segs = _ring.Segments(start, end);
        if (segs.Count == 0) throw new InvalidOperationException(T("Nothing recorded yet", "Nog niets opgenomen"));
        double clipStart = segs[0].Start;
        double duration = Math.Min(end, segs[^1].End) - clipStart;

        string folder = Path.Combine(_settings.ClipsFolder, game);
        Directory.CreateDirectory(folder);
        string name = $"{game} {stamp:yyyy-MM-dd HH-mm-ss}";
        string output = Unique(Path.Combine(folder, name + ".mp4"));

        // One continuous TS stream → byte concatenation is valid.
        string joined = Path.Combine(Settings.BufferFolder, $"clip_{Environment.TickCount64}.ts");
        using (var dst = File.Create(joined))
            foreach (var s in segs)
            {
                try { using var src = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); src.CopyTo(dst); }
                catch (FileNotFoundException) { Log.Warn($"segment gone: {s.Path}"); }
            }

        try
        {
            RunFfmpeg(Args(joined, output, duration, _tracks(clipStart, clipStart + duration)));
        }
        finally { try { File.Delete(joined); } catch { } }

        Log.Info($"clip saved: {output} ({duration:F1} s, {segs.Count} segments, {sw.ElapsedMilliseconds} ms)");
        return output;
    }

    static string Args(string input, string output, double duration, IReadOnlyList<(int Index, string Title)> tracks)
    {
        int n = tracks.Count;
        var a = new StringBuilder();
        a.Append($"-hide_banner -loglevel error -y -fflags +genpts -i \"{input}\" -t {duration.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)} ");
        // Mixed track (no level drop, limiter against clipping) goes first; separate tracks follow unchanged.
        var ins = string.Concat(tracks.Select(t => $"[0:a:{t.Index}]"));
        a.Append($"-filter_complex \"{ins}amix=inputs={n}:normalize=0:duration=longest,alimiter=limit=0.97:level=false[mix]\" ");
        a.Append("-map 0:v:0 -map [mix] ");
        foreach (var t in tracks) a.Append($"-map 0:a:{t.Index} ");
        a.Append("-c:v copy -c:a copy -c:a:0 aac -b:a:0 192k ");
        a.Append("-metadata:s:a:0 title=Mix -metadata:s:a:0 handler_name=Mix -disposition:a:0 default ");
        for (int i = 0; i < n; i++) a.Append($"-metadata:s:a:{i + 1} title=\"{tracks[i].Title}\" -metadata:s:a:{i + 1} handler_name=\"{tracks[i].Title}\" -disposition:a:{i + 1} 0 ");
        a.Append($"-movflags +faststart \"{output}\"");
        return a.ToString();
    }

    static void RunFfmpeg(string args)
    {
        var psi = new ProcessStartInfo(Ffmpeg.Exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(60_000)) { p.Kill(); throw new TimeoutException(T("ffmpeg took too long", "ffmpeg duurde te lang")); }
        if (p.ExitCode != 0) throw new InvalidOperationException("ffmpeg: " + err.Trim());
    }

    static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path);
        for (int i = 2; ; i++) { var p = Path.Combine(dir, $"{name} ({i}).mp4"); if (!File.Exists(p)) return p; }
    }
}
