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
        Dictionary<int, FxFiles> fx = new();
        try
        {
            fx = await PrepareAsync(p, w, h);
            var (inputs, graph, length) = Build(p, fx, w, h, fps, w, h, fps, audio: true);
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
        finally { TryDelete(graphFile); Clean(fx); }
    }

    /// <summary>Two-pass export that stays under the size limit (same steps as for a single clip).</summary>
    public static async Task<SmallPlan> ExportSmallAsync(Project p, IReadOnlyDictionary<string, ClipInfo> infos, int limitMb, string output, IProgress<double> progress, CancellationToken ct)
    {
        var (w, h, fps, br) = Format(Used(p, infos));
        string graphFile = TempFile("graph"), log = TempFile("2pass");
        Dictionary<int, FxFiles> fx = new();
        try
        {
            fx = await PrepareAsync(p, w, h);
            return await Exporter.FitAsync(w, h, fps, p.Length, limitMb, br, output, async plan =>
            {
                int ow = (int)Math.Round((double)w / h * plan.Height / 2) * 2;
                string x264 = $"-c:v libx264 -preset slow -b:v {plan.VideoKbps}k -pix_fmt yuv420p -passlogfile \"{log}\"";
                var (inputs, graph, length) = Build(p, fx, w, h, fps, ow, plan.Height, plan.Fps, audio: false);
                await File.WriteAllTextAsync(graphFile, graph, ct);
                await RunAsync($"-y {inputs} -/filter_complex \"{graphFile}\" -map [v] {x264} -pass 1 -an -f null NUL", length, progress, 0, 0.4, ct);
                (inputs, graph, length) = Build(p, fx, w, h, fps, ow, plan.Height, plan.Fps, audio: true);
                await File.WriteAllTextAsync(graphFile, graph, ct);
                await RunAsync($"-y {inputs} -/filter_complex \"{graphFile}\" -map [v] -map [mix] {x264} -pass 2 -t {F(length)} -c:a aac -b:a {plan.AudioKbps}k -movflags +faststart \"{output}\"",
                    length, progress, 0.4, 0.6, ct);
            });
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(log)!, Path.GetFileName(log) + "*")) TryDelete(f);
            TryDelete(graphFile);
            Clean(fx);
        }
    }

    /// <summary>Files for ffmpeg: colour table and overlay picture of a piece (null = none).</summary>
    sealed record FxFiles(string? Cube, string? Overlay);

    /// <summary>Makes the effect files, on a thread of their own (drawing needs STA). Equal effects share a file.</summary>
    static Task<Dictionary<int, FxFiles>> PrepareAsync(Project p, int w, int h)
    {
        var done = new TaskCompletionSource<Dictionary<int, FxFiles>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var made = new Dictionary<string, string>();
            string File(string key, string ext, Action<string> write)
            {
                if (made.TryGetValue(key, out var f)) return f;
                made[key] = f = TempFile($"fx{made.Count}") + ext;
                write(f);
                return f;
            }
            try
            {
                var fx = new Dictionary<int, FxFiles>();
                foreach (var i in p.VideoSegments().SelectMany(s => new[] { s.Item, s.From }).OfType<ProjectItem>().DistinctBy(i => i.Id))
                {
                    string? cube = Effects.Colors(i) is { } m ? File(string.Join(' ', m), ".cube", f => System.IO.File.WriteAllText(f, Effects.Cube(m))) : null;
                    string key = Effects.OverlayKey(i, w, h);
                    string? overlay = key.Length == 0 ? null : File(key, ".png", f =>
                    {
                        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Effects.Overlay(i, w, h)));
                        using var s = System.IO.File.Create(f);
                        png.Save(s);
                    });
                    if (cube != null || overlay != null) fx[i.Id] = new(cube, overlay);
                }
                done.SetResult(fx);
            }
            catch (Exception e) { foreach (var f in made.Values) TryDelete(f); done.SetException(e); }
        }) { IsBackground = true, Name = "effects" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    static void Clean(Dictionary<int, FxFiles> fx)
    {
        foreach (var f in fx.Values.SelectMany(f => new[] { f.Cube, f.Overlay }).OfType<string>().Distinct()) TryDelete(f);
    }

    /// <summary>A path as a filter option: escaped for the option, then for the graph.</summary>
    static string Quote(string path) => "'" + path.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'").Replace("'", "'\\''") + "'";

    /// <summary>Always limited range: after an RGB step ffmpeg may pick full range, and then black turns grey in a fade.</summary>
    const string Yuv = "format=pix_fmts=yuv420p:color_ranges=tv";

    static List<ClipInfo> Used(Project p, IReadOnlyDictionary<string, ClipInfo> infos) =>
        p.Tracks.Where(t => !t.Audio).SelectMany(t => t.Items).Select(i => i.Path).Distinct(StringComparer.OrdinalIgnoreCase).Select(x => infos[x]).ToList();

    /// <summary>
    /// Inputs + filter graph. Every segment gets its own input that only reads its part, and is cut to an exact number of
    /// frames, so picture and sound can't drift apart however many cuts there are.
    /// </summary>
    static (string Inputs, string Graph, double Length) Build(Project p, Dictionary<int, FxFiles> fx, int w, int h, int fps, int ow, int oh, int ofps, bool audio)
    {
        var inputs = new StringBuilder();
        var g = new StringBuilder();
        int input = 0, part = 0;
        long at = 0;
        // Few decoder threads per input: with many clips, all of them being open at once would eat memory.
        void Input(string path, double? start, double length, string only) =>
            inputs.Append($"-threads 2 {only} {(start is double ss ? $"-ss {F(ss)} " : "")}-t {F(length)} -i \"{path}\" ");
        void Gap(long frames) { if (frames > 0) g.Append($"color=black:s={w}x{h}:r={fps}:d={F(frames / (double)fps + 1)},format=yuv420p,setsar=1,trim=end_frame={frames},setpts=PTS-STARTPTS[p{part++}];"); }

        // One piece with its effects, from t on the timeline for a number of frames, as [name].
        void Picture(ProjectItem i, double t, long frames, string name)
        {
            var files = fx.GetValueOrDefault(i.Id);
            Input(i.Path, i.In + (t - i.Start) * i.Speed, frames / (double)fps * i.Speed + 0.5, "-an");
            g.Append($"[{input++}:v:0]");
            if (i.Speed != 1) g.Append($"setpts=PTS/{F(i.Speed)},");
            g.Append($"fps={fps}:start_time=0,scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={w}:{h}:-1:-1,setsar=1,");
            if (i.Zoom > 1)
            {
                int zw = Math.Max(16, (int)(w / i.Zoom)) & ~1, zh = Math.Max(16, (int)(h / i.Zoom)) & ~1;
                g.Append($"crop={zw}:{zh}:{(int)((w - zw) * (i.PanX + 100) / 200.0)}:{(int)((h - zh) * (i.PanY + 100) / 200.0)},scale={w}:{h}:flags=bicubic,setsar=1,");
            }
            if (i.Mirror) g.Append("hflip,");
            if (files?.Cube is { } cube) g.Append($"lut3d=file={Quote(cube)},");
            g.Append($"{Yuv},tpad=stop_mode=clone:stop_duration=2,trim=end_frame={frames},setpts=PTS-STARTPTS");
            if (files?.Overlay is { } overlay) g.Append($"[b{name}];movie=filename={Quote(overlay)}[o{name}];[b{name}][o{name}]overlay=0:0,{Yuv}");
            // Fades run on the time in the piece: another track may cover its start or end.
            var (fadeIn, fadeOut) = i.Fades;
            if (fadeIn > 0 || fadeOut > 0)
            {
                string color = i.FadeWhite ? ":color=white" : "";
                g.Append($",setpts=PTS+{F(t - i.Start)}/TB");
                if (fadeIn > 0) g.Append($",fade=t=in:st=0:d={F(fadeIn)}{color}");
                if (fadeOut > 0) g.Append($",fade=t=out:st={F(i.Length - fadeOut)}:d={F(fadeOut)}{color}");
                g.Append($",{Yuv},setpts=PTS-STARTPTS");
            }
            g.Append($"[{name}];");
        }

        foreach (var s in p.VideoSegments())
        {
            long a = (long)Math.Round(s.Start * fps), b = (long)Math.Round(s.End * fps);
            if (b <= a) continue;
            Gap(a - at);
            if (s.From == null) Picture(s.Item, s.Start, b - a, $"p{part}");
            else
            {
                // Crossfade: the piece before lies on top and becomes transparent.
                Picture(s.Item, s.Start, b - a, $"n{part}");
                Picture(s.From, s.Start, b - a, $"f{part}");
                g.Append($"[f{part}]format=yuva420p,setpts=PTS+{F(s.Start - s.Item.Start)}/TB,fade=t=out:st=0:d={F(s.Cross)}:alpha=1,setpts=PTS-STARTPTS[t{part}];[n{part}][t{part}]overlay=0:0,{Yuv}[p{part}];");
            }
            part++;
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
        foreach (var (i, crossIn, tail) in p.HeardItems())
        {
            // Clipt clips start with a bit of sound before the first picture. Seeking lands on that picture and would lose the
            // sound before it, so near the start: read from 0 and trim. first_pts=0 fills whatever is missing, so sound never shifts.
            bool fromStart = i.In < 1;
            Input(i.Path, fromStart ? null : i.In, (fromStart ? i.Out : i.Out - i.In) + tail * i.Speed, "-vn");
            string trim = fromStart ? $"atrim=start={F(i.In)},asetpts=PTS-{F(i.In)}/TB," : "";
            g.Append($"[{input++}:a:{i.Sound}]{trim}aresample=48000:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo,");
            // Speed: just play the samples faster or slower, like the preview.
            if (i.Speed != 1) g.Append($"asetrate={(int)Math.Round(48000 * i.Speed)},aresample=48000,");
            if (i.Volume != 1) g.Append($"volume={F(i.Volume)},");
            var (fadeIn, fadeOut) = i.Fades;
            if (fadeIn > 0) g.Append($"afade=t=in:st=0:d={F(fadeIn)}:curve=tri,");
            if (fadeOut > 0) g.Append($"afade=t=out:st={F(i.Length - fadeOut)}:d={F(fadeOut)}:curve=tri,");
            if (crossIn > 0) g.Append($"afade=t=in:st=0:d={F(crossIn)}:curve=qsin,");
            if (tail > 0) g.Append($"afade=t=out:st={F(i.Length)}:d={F(tail)}:curve=qsin,");
            g.Append($"adelay={(long)Math.Round(i.Start * 48000)}S:all=1[a{n++}];");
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

    static string TempFile(string kind) => Path.Combine(Path.GetTempPath(), $"clipt_{kind}_{Environment.ProcessId}_{Interlocked.Increment(ref _files)}_{Environment.TickCount64}");
    static int _files;
    static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
