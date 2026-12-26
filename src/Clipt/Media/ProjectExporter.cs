using System.Globalization;
using System.Text;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>Exports a project to one MP4 through ffmpeg.exe: the visible segments one after the other, all audio mixed.</summary>
public static class ProjectExporter
{
    static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Output format: the largest source, at the highest frame rate (max 60).</summary>
    public static (int W, int H, int Fps, long Bitrate) Format(IReadOnlyCollection<ClipInfo> infos)
    {
        var videos = infos.Where(i => i.Width > 0).ToList();
        if (videos.Count == 0) return (1920, 1080, 60, 12_000_000);
        var big = videos.MaxBy(i => (long)i.Width * i.Height)!;
        int fps = Math.Clamp((int)Math.Round(videos.Max(i => i.Fps)), 1, 60);
        return (big.Width & ~1, big.Height & ~1, fps, Math.Max(2_000_000, videos.Max(i => i.VideoBitrate)));
    }

    public static async Task ExportAsync(Project p, IReadOnlyDictionary<string, ClipInfo> infos, string output, IProgress<double> progress, CancellationToken ct)
    {
        var (w, h, fps, br) = Format(Used(p, infos));
        string graphFile = TempFile("graph");
        try
        {
            var (inputs, graph, length) = Build(p, w, h, fps, w, h, fps, audio: true);
            await File.WriteAllTextAsync(graphFile, graph, ct);
            var errors = new List<string>();
            foreach (var enc in Exporter.Encoders)
            {
                string args = $"-y {inputs} -/filter_complex \"{graphFile}\" -map [v] -map [mix] {Exporter.EncoderArgs(enc, br)} -t {F(length)} -pix_fmt yuv420p -g {fps * 2} " +
                              $"-c:a aac -b:a 192k -movflags +faststart \"{output}\"";
                try
                {
                    await RunAsync(args, length, progress, 0, 1, ct);
                    Log.Info($"export project via {enc}: {w}x{h}@{fps} {length:0.00}s {output}");
                    return;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { errors.Add($"{enc}: {e.Message}"); }
            }
            throw new InvalidOperationException(T("Export failed:\n", "Exporteren mislukt:\n") + string.Join("\n", errors));
        }
        finally { TryDelete(graphFile); }
    }

    /// <summary>Two-pass export that stays under the size limit (same steps as for a single clip).</summary>
    public static async Task<SmallPlan> ExportSmallAsync(Project p, IReadOnlyDictionary<string, ClipInfo> infos, int limitMb, string output, IProgress<double> progress, CancellationToken ct)
    {
        var (w, h, fps, br) = Format(Used(p, infos));
        string graphFile = TempFile("graph"), log = TempFile("2pass");
        try
        {
            return await Exporter.FitAsync(w, h, fps, p.Length, limitMb, br, output, async plan =>
            {
                int ow = (int)Math.Round((double)w / h * plan.Height / 2) * 2;
                string x264 = $"-c:v libx264 -preset slow -b:v {plan.VideoKbps}k -pix_fmt yuv420p -passlogfile \"{log}\"";
                var (inputs, graph, length) = Build(p, w, h, fps, ow, plan.Height, plan.Fps, audio: false);
                await File.WriteAllTextAsync(graphFile, graph, ct);
                await RunAsync($"-y {inputs} -/filter_complex \"{graphFile}\" -map [v] {x264} -pass 1 -an -f null NUL", length, progress, 0, 0.4, ct);
                (inputs, graph, length) = Build(p, w, h, fps, ow, plan.Height, plan.Fps, audio: true);
                await File.WriteAllTextAsync(graphFile, graph, ct);
                await RunAsync($"-y {inputs} -/filter_complex \"{graphFile}\" -map [v] -map [mix] {x264} -pass 2 -t {F(length)} -c:a aac -b:a {plan.AudioKbps}k -movflags +faststart \"{output}\"",
                    length, progress, 0.4, 0.6, ct);
            });
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(log)!, Path.GetFileName(log) + "*")) TryDelete(f);
            TryDelete(graphFile);
        }
    }

    static List<ClipInfo> Used(Project p, IReadOnlyDictionary<string, ClipInfo> infos) =>
        p.Tracks.Where(t => !t.Audio).SelectMany(t => t.Items).Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Select(x => infos[x]).ToList();

    /// <summary>
    /// Inputs + filter graph. Every segment gets its own input that only reads its part, and is cut to an exact number of
    /// frames, so picture and sound can't drift apart however many cuts there are.
    /// </summary>
    static (string Inputs, string Graph, double Length) Build(Project p, int w, int h, int fps, int ow, int oh, int ofps, bool audio)
    {
        var inputs = new StringBuilder();
        var g = new StringBuilder();
        int input = 0, part = 0;
        long at = 0;
        // Few decoder threads per input: with many clips, all of them being open at once would eat memory.
        void Input(string path, double? start, double length, string only) =>
            inputs.Append($"-threads 2 {only} {(start is double ss ? $"-ss {F(ss)} " : "")}-t {F(length)} -i \"{path}\" ");
        void Gap(long frames) { if (frames > 0) g.Append($"color=black:s={w}x{h}:r={fps}:d={F(frames / (double)fps + 1)},format=yuv420p,setsar=1,trim=end_frame={frames},setpts=PTS-STARTPTS[p{part++}];"); }

        foreach (var s in p.VideoSegments())
        {
            long a = (long)Math.Round(s.Start * fps), b = (long)Math.Round(s.End * fps);
            if (b <= a) continue;
            Gap(a - at);
            Input(s.Path, s.In, (b - a) / (double)fps + 0.5, "-an");
            g.Append($"[{input++}:v:0]fps={fps}:start_time=0,scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={w}:{h}:-1:-1,setsar=1,format=yuv420p," +
                     $"tpad=stop_mode=clone:stop_duration=2,trim=end_frame={b - a},setpts=PTS-STARTPTS[p{part++}];");
            at = b;
        }
        long total = Math.Max(1, (long)Math.Round(p.Length * fps));
        Gap(total - at);
        for (int i = 0; i < part; i++) g.Append($"[p{i}]");
        g.Append($"concat=n={part}:v=1:a=0");
        if (ow != w || oh != h) g.Append($",scale={ow}:{oh}:flags=lanczos");
        if (ofps != fps) g.Append($",fps={ofps}");
        g.Append("[v]");
        double length = total / (double)fps;
        if (!audio) return (inputs.ToString(), g.ToString(), length);

        g.Append(';');
        int n = 0;
        foreach (var i in p.HeardItems())
        {
            // Clipt clips start with a bit of sound before the first picture. Seeking lands on that picture and would lose the
            // sound before it, so near the start: read from 0 and trim. first_pts=0 fills whatever is missing, so sound never shifts.
            bool fromStart = i.In < 1;
            Input(i.Path, fromStart ? null : i.In, fromStart ? i.Out : i.Length, "-vn");
            string trim = fromStart ? $"atrim=start={F(i.In)},asetpts=PTS-{F(i.In)}/TB," : "";
            g.Append($"[{input++}:a:0]{trim}aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo,adelay={(long)Math.Round(i.Start * 48000)}S:all=1[a{n++}];");
        }
        // Padding with an end of its own: "apad,atrim" sometimes never stops when the PC is busy, and the export hangs.
        if (n == 0) g.Append($"anullsrc=r=48000:cl=stereo:d={F(length)},atrim=duration={F(length)}[mix]");
        else
        {
            for (int i = 0; i < n; i++) g.Append($"[a{i}]");
            g.Append($"amix=inputs={n}:normalize=0:duration=longest,alimiter=limit=0.97:level=false:latency=1,apad=whole_dur={F(length)},atrim=duration={F(length)}[mix]");
        }
        return (inputs.ToString(), g.ToString(), length);
    }

    static Task RunAsync(string args, double length, IProgress<double> progress, double from, double span, CancellationToken ct)
    {
        // Windows' limit for a command line is 32767 characters.
        if (args.Length > 32000) throw new InvalidOperationException(T("Too many pieces on the timeline for one export.", "Te veel stukken op de tijdlijn voor één export."));
        return Exporter.RunAsync(args, length, progress, from, span, ct);
    }

    static string TempFile(string kind) => Path.Combine(Path.GetTempPath(), $"clipt_{kind}_{Environment.ProcessId}_{Environment.TickCount64}");
    static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
