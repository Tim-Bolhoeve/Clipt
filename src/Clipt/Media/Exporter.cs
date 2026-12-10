using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>Non-destructive edits of one clip, stored next to it as &lt;clip&gt;.mp4.json.</summary>
public sealed class ClipEdit
{
    public double In { get; set; }
    public double Out { get; set; }
    public float[] Volumes { get; set; } = Array.Empty<float>();
    public bool[] Muted { get; set; } = Array.Empty<bool>();

    public static string PathFor(string clip) => clip + ".json";

    public static ClipEdit Load(string clip, ClipInfo info)
    {
        ClipEdit? e = null;
        try { if (File.Exists(PathFor(clip))) e = JsonSerializer.Deserialize<ClipEdit>(File.ReadAllText(PathFor(clip))); } catch { }
        e ??= new ClipEdit { In = 0, Out = info.Duration };
        int n = info.Sources.Count;
        if (e.Volumes.Length != n) e.Volumes = Enumerable.Repeat(1f, n).ToArray();
        if (e.Muted.Length != n) e.Muted = new bool[n];
        if (e.Out <= e.In || e.Out > info.Duration) { e.In = 0; e.Out = info.Duration; }
        return e;
    }

    public void Save(string clip)
    {
        try { File.WriteAllText(PathFor(clip), JsonSerializer.Serialize(this)); } catch (Exception ex) { Log.Warn($"edit save: {ex.Message}"); }
    }

    public bool IsUntouched(ClipInfo info) =>
        In < 0.01 && Out > info.Duration - 0.01 && Volumes.All(v => Math.Abs(v - 1) < 0.001) && !Muted.Any(m => m);

    public double Length => Out - In;
}

/// <summary>Resolution/fps/bitrate choice for the size-limited export (PLAN.md 5.3).</summary>
public sealed record SmallPlan(int Height, int Fps, int VideoKbps, int AudioKbps, bool TooLong, double MaxSeconds)
{
    static readonly (int h, int f)[] Ladder = { (1080, 60), (720, 60), (720, 30), (540, 30), (480, 30), (360, 30) };

    public static long LimitBytes(int limitMb) => limitMb * 1_000_000L - 50_000;

    public static SmallPlan Make(ClipInfo info, double duration, int limitMb, double reduce = 1.0, int skipSteps = 0)
    {
        int audio = duration <= 60 ? 128 : duration <= 180 ? 96 : 64;
        double budgetKbits = LimitBytes(limitMb) * 8 * 0.96 / 1000;
        int video = (int)((budgetKbits / Math.Max(0.5, duration) - audio) * reduce);
        double maxSeconds = budgetKbits / (150 + audio);
        if (video < 150) return new SmallPlan(0, 0, video, audio, true, maxSeconds);

        double aspect = info.Height > 0 ? (double)info.Width / info.Height : 16.0 / 9;
        int srcFps = (int)Math.Round(info.Fps > 0 ? info.Fps : 60);
        var steps = Ladder.Select(s => (h: Math.Min(s.h, info.Height > 0 ? info.Height : s.h), f: Math.Min(s.f, srcFps))).Distinct().ToList();
        int start = Math.Min(skipSteps, steps.Count - 1);
        var pick = steps[^1];
        for (int i = start; i < steps.Count; i++)
        {
            var (h, f) = steps[i];
            double bpp = video * 1000.0 / (h * aspect * h * f);
            if (bpp >= 0.04) { pick = steps[i]; break; }
        }
        return new SmallPlan(pick.h & ~1, pick.f, video, audio, false, maxSeconds);
    }

    public string Label => TooLong ? "te lang" : $"{Height}p{Fps}";
}

/// <summary>Exports through ffmpeg.exe (progress via -progress pipe:1).</summary>
public static class Exporter
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static string F(double v) => v.ToString("0.###", Inv);

    public static async Task ExportOriginalAsync(ClipInfo info, ClipEdit edit, string output, IProgress<double> progress, CancellationToken ct)
    {
        if (edit.IsUntouched(info))
        {
            // Nothing changed: copy video + the mixed track, no re-encode.
            await RunAsync($"-y -i \"{info.Path}\" -map 0:v:0 -map 0:a:0? -c copy -movflags +faststart \"{output}\"", info.Duration, progress, 0, 1, ct);
            return;
        }
        long br = Math.Max(2_000_000, info.VideoBitrate);
        var errors = new List<string>();
        foreach (var enc in new[] { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" })
        {
            string v = enc switch
            {
                "h264_nvenc" => $"-c:v h264_nvenc -preset p5 -tune hq -rc vbr -b:v {br} -maxrate {br * 3 / 2} -bufsize {br * 2}",
                "h264_amf" => $"-c:v h264_amf -quality quality -rc vbr_peak -b:v {br} -maxrate {br * 3 / 2}",
                "h264_qsv" => $"-c:v h264_qsv -b:v {br} -maxrate {br * 3 / 2}",
                _ => $"-c:v libx264 -preset medium -b:v {br} -maxrate {br * 3 / 2} -bufsize {br * 2}",
            };
            string args = $"-y -ss {F(edit.In)} -i \"{info.Path}\" -t {F(edit.Length)} -filter_complex \"{AudioGraph(info, edit)}\" " +
                          $"-map 0:v:0 -map [mix] {v} -pix_fmt yuv420p -g {(int)Math.Round(info.Fps) * 2} -c:a aac -b:a 192k -movflags +faststart \"{output}\"";
            try
            {
                await RunAsync(args, edit.Length, progress, 0, 1, ct);
                Log.Info($"export original via {enc}: {output}");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { errors.Add($"{enc}: {e.Message}"); TryDelete(output); }
        }
        throw new InvalidOperationException("Exporteren mislukt:\n" + string.Join("\n", errors));
    }

    /// <summary>Two-pass x264 to a hard size limit; re-encodes with less bitrate / a lower step until it fits.</summary>
    public static async Task<SmallPlan> ExportSmallAsync(ClipInfo info, ClipEdit edit, int limitMb, string output, IProgress<double> progress, CancellationToken ct)
    {
        long limit = SmallPlan.LimitBytes(limitMb);
        string log = Path.Combine(Path.GetTempPath(), $"clipt_2pass_{Environment.ProcessId}_{Environment.TickCount64}");
        double reduce = 1.0;
        int skip = 0;
        try
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                var plan = SmallPlan.Make(info, edit.Length, limitMb, reduce, skip);
                if (plan.TooLong) throw new InvalidOperationException($"Clip is te lang voor {limitMb} MB (max ± {plan.MaxSeconds:0} s). Maak hem korter.");
                string vf = $"scale=-2:{plan.Height}:flags=lanczos,fps={plan.Fps}";
                string common = $"-y -ss {F(edit.In)} -i \"{info.Path}\" -t {F(edit.Length)}";
                string x264 = $"-c:v libx264 -preset slow -b:v {plan.VideoKbps}k -pix_fmt yuv420p -passlogfile \"{log}\"";
                double a = attempt * 0.0; // progress spans reset per attempt
                await RunAsync($"{common} -vf \"{vf}\" {x264} -pass 1 -an -f null NUL", edit.Length, progress, 0, 0.4, ct);
                await RunAsync($"{common} -filter_complex \"[0:v]{vf}[v];{AudioGraph(info, edit)}\" -map [v] -map [mix] {x264} -pass 2 " +
                               $"-c:a aac -b:a {plan.AudioKbps}k -movflags +faststart \"{output}\"", edit.Length, progress, 0.4, 0.6, ct);
                long size = new FileInfo(output).Length;
                Log.Info($"export small attempt {attempt + 1}: {plan.Label} {plan.VideoKbps} kbps → {size:N0} bytes (limit {limit:N0})");
                if (size <= limit) return plan;
                reduce *= limit / (double)size * 0.97;
                if (attempt >= 2) { skip++; reduce = 1.0; }
            }
            TryDelete(output);
            throw new InvalidOperationException($"Kon de clip niet onder {limitMb} MB krijgen.");
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(log)!, Path.GetFileName(log) + "*")) TryDelete(f);
        }
    }

    /// <summary>Per-source volume → sum without level drop → limiter, labelled [mix].</summary>
    static string AudioGraph(ClipInfo info, ClipEdit edit)
    {
        var src = info.Sources;
        if (src.Count == 0) return "anullsrc=r=48000:cl=stereo[mix]";
        var sb = new StringBuilder();
        var labels = new List<string>();
        for (int i = 0; i < src.Count; i++)
        {
            float v = edit.Muted[i] ? 0 : edit.Volumes[i];
            sb.Append($"[0:a:{src[i].Index}]volume={F(v)}[s{i}];");
            labels.Add($"[s{i}]");
        }
        if (labels.Count == 1) sb.Append($"{labels[0]}alimiter=limit=0.97:level=false[mix]");
        else sb.Append($"{string.Concat(labels)}amix=inputs={labels.Count}:normalize=0:duration=longest,alimiter=limit=0.97:level=false[mix]");
        return sb.ToString();
    }

    static async Task RunAsync(string args, double duration, IProgress<double> progress, double from, double span, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Ffmpeg.Exe, $"-hide_banner -loglevel error -nostats -progress pipe:1 {args}")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync(ct)) != null)
        {
            if (line.StartsWith("out_time_us=") && long.TryParse(line.AsSpan(12), out long us) && duration > 0)
                progress.Report(from + span * Math.Clamp(us / 1e6 / duration, 0, 1));
        }
        await p.WaitForExitAsync(ct);
        ct.ThrowIfCancellationRequested();
        string err = await errTask;
        if (p.ExitCode != 0) throw new InvalidOperationException(err.Trim().Split('\n').LastOrDefault() ?? $"ffmpeg exit {p.ExitCode}");
        progress.Report(from + span);
    }

    static void TryDelete(string f) { try { File.Delete(f); } catch { } }
}
