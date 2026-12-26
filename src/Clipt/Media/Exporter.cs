using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>
/// Non-destructive edits of one clip, stored next to it as &lt;clip&gt;.mp4.json.
/// Times are clip seconds. The clip plays from In to Out, minus the Removed ranges (cuts).
/// </summary>
public sealed class ClipEdit
{
    public double In { get; set; }
    public double Out { get; set; }
    public float[] Volumes { get; set; } = Array.Empty<float>();
    public bool[] Muted { get; set; } = Array.Empty<bool>();
    public bool[] Solo { get; set; } = Array.Empty<bool>();
    /// <summary>Split points made with the cut tool.</summary>
    public List<double> Splits { get; set; } = new();
    /// <summary>Cut-out ranges [start, end], sorted and merged.</summary>
    public List<double[]> Removed { get; set; } = new();
    /// <summary>Crop as fractions of the frame [x, y, w, h], or null for the full frame.</summary>
    public double[]? Crop { get; set; }
    /// <summary>"free", "16:9", "9:16", "1:1" or "4:3".</summary>
    public string CropPreset { get; set; } = "free";

    const double Eps = 1e-4;
    static readonly JsonSerializerOptions Json = new();

    public static string PathFor(string clip) => clip + ".json";

    public static ClipEdit Load(string clip, ClipInfo info)
    {
        ClipEdit? e = null;
        try { if (File.Exists(PathFor(clip))) e = JsonSerializer.Deserialize<ClipEdit>(File.ReadAllText(PathFor(clip))); } catch { }
        return Normalize(e, info);
    }

    public static ClipEdit FromJson(string json, ClipInfo info) => Normalize(JsonSerializer.Deserialize<ClipEdit>(json), info);
    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public ClipEdit Clone() => JsonSerializer.Deserialize<ClipEdit>(ToJson())!;

    static ClipEdit Normalize(ClipEdit? e, ClipInfo info)
    {
        e ??= new ClipEdit { In = 0, Out = info.Duration };
        int n = info.Sources.Count;
        if (e.Volumes.Length != n) e.Volumes = Enumerable.Repeat(1f, n).ToArray();
        if (e.Muted.Length != n) e.Muted = new bool[n];
        if (e.Solo.Length != n) e.Solo = new bool[n];
        if (e.Out <= e.In || e.Out > info.Duration + 0.01) { e.In = 0; e.Out = info.Duration; }
        e.Splits = e.Splits.Where(s => s > 0 && s < info.Duration).Distinct().Order().ToList();
        e.Removed = e.Removed.Where(r => r.Length == 2 && r[1] > r[0]).ToList();
        e.MergeRemoved();
        if (e.Crop is not null and not { Length: 4 }) e.Crop = null;
        if (e.Crop is { } c && (c[2] < 0.02 || c[3] < 0.02 || c[0] < -0.0001 || c[1] < -0.0001 || c[0] + c[2] > 1.0001 || c[1] + c[3] > 1.0001)) e.Crop = null;
        return e;
    }

    public void Save(string clip)
    {
        try { File.WriteAllText(PathFor(clip), ToJson()); } catch (Exception ex) { Log.Warn($"edit save: {ex.Message}"); }
    }

    /// <summary>Pieces between In, the split points and Out.</summary>
    public List<(double Start, double End)> Segments()
    {
        var b = new List<double> { In };
        b.AddRange(Splits.Where(s => s > In + Eps && s < Out - Eps));
        b.Add(Out);
        var list = new List<(double, double)>();
        for (int i = 0; i + 1 < b.Count; i++) list.Add((b[i], b[i + 1]));
        return list;
    }

    public bool IsRemoved(double a, double b) => Removed.Any(r => r[0] <= a + Eps && r[1] >= b - Eps);

    /// <summary>What ends up in the export: [In, Out] minus the removed ranges.</summary>
    public List<(double Start, double End)> Kept()
    {
        var kept = new List<(double, double)>();
        double t = In;
        foreach (var r in Removed)
        {
            if (r[1] <= t) continue;
            if (r[0] >= Out) break;
            if (r[0] > t) kept.Add((t, Math.Min(r[0], Out)));
            t = Math.Max(t, r[1]);
        }
        if (t < Out - Eps) kept.Add((t, Out));
        return kept.Where(k => k.Item2 - k.Item1 > 0.02).ToList();
    }

    /// <summary>Moves cut <paramref name="i"/> to t (kept 0.1 s away from its neighbours); removed ranges that started or
    /// ended at the cut move along. Returns the time it ended up at.</summary>
    public double MoveSplit(int i, double t)
    {
        if (i < 0 || i >= Splits.Count) return t;
        double p = Splits[i];
        double lo = Math.Max(In, i > 0 ? Splits[i - 1] : 0) + 0.1;
        double hi = Math.Min(Out, i + 1 < Splits.Count ? Splits[i + 1] : Out) - 0.1;
        if (hi <= lo) return p;
        double q = Math.Round(Math.Clamp(t, lo, hi), 3);
        foreach (var r in Removed)
        {
            if (Math.Abs(r[0] - p) < Eps) r[0] = q;
            if (Math.Abs(r[1] - p) < Eps) r[1] = q;
        }
        Splits[i] = q;
        return q;
    }

    /// <summary>Takes cut <paramref name="i"/> away. If only one side was removed, that side comes back (one piece, kept).</summary>
    public void RemoveSplit(int i)
    {
        if (i < 0 || i >= Splits.Count) return;
        double p = Splits[i];
        var segs = Segments();
        int k = segs.FindIndex(s => Math.Abs(s.End - p) < Eps);
        if (k >= 0 && k + 1 < segs.Count)
        {
            var (la, lb) = segs[k];
            var (ra, rb) = segs[k + 1];
            bool left = IsRemoved(la, lb), right = IsRemoved(ra, rb);
            if (left && !right) ToggleRemoved(la, lb);
            else if (right && !left) ToggleRemoved(ra, rb);
        }
        Splits.RemoveAt(i);
    }

    public void ToggleRemoved(double a, double b)
    {
        if (IsRemoved(a, b))
        {
            // Put the piece back: take [a, b] out of every removed range.
            var next = new List<double[]>();
            foreach (var r in Removed)
            {
                if (r[1] <= a + Eps || r[0] >= b - Eps) { next.Add(r); continue; }
                if (r[0] < a - Eps) next.Add(new[] { r[0], a });
                if (r[1] > b + Eps) next.Add(new[] { b, r[1] });
            }
            Removed = next;
        }
        else Removed.Add(new[] { a, b });
        MergeRemoved();
    }

    void MergeRemoved()
    {
        var merged = new List<double[]>();
        foreach (var r in Removed.OrderBy(r => r[0]))
        {
            if (merged.Count > 0 && r[0] <= merged[^1][1] + Eps) merged[^1][1] = Math.Max(merged[^1][1], r[1]);
            else merged.Add(new[] { r[0], r[1] });
        }
        Removed = merged;
    }

    /// <summary>Whether a source track is heard (not muted, and soloed when any track is soloed).</summary>
    public bool Audible(int i) => !Muted[i] && (!Solo.Any(s => s) || Solo[i]) && Volumes[i] > 0;

    public bool IsUntouched(ClipInfo info) =>
        In < 0.01 && Out > info.Duration - 0.01 && Removed.Count == 0 && Crop == null &&
        Volumes.All(v => Math.Abs(v - 1) < 0.001) && !Muted.Any(m => m) && !Solo.Any(s => s);

    public double Length => Kept().Sum(k => k.End - k.Start);

    /// <summary>Output frame in source pixels (even sizes), after the crop.</summary>
    public (int W, int H, int X, int Y) CropPixels(ClipInfo info)
    {
        if (Crop == null) return (info.Width, info.Height, 0, 0);
        int w = Math.Min(info.Width, Math.Max(16, (int)Math.Round(Crop[2] * info.Width))) & ~1;
        int h = Math.Min(info.Height, Math.Max(16, (int)Math.Round(Crop[3] * info.Height))) & ~1;
        int x = Math.Clamp((int)Math.Round(Crop[0] * info.Width), 0, info.Width - w), y = Math.Clamp((int)Math.Round(Crop[1] * info.Height), 0, info.Height - h);
        return (w, h, x, y);
    }
}

/// <summary>Resolution/fps/bitrate choice for the size-limited export (PLAN.md 5.3). Height = output height.</summary>
public sealed record SmallPlan(int Height, int Fps, int VideoKbps, int AudioKbps, bool TooLong, double MaxSeconds)
{
    /// <summary>The clip already fits: copied without re-encoding.</summary>
    public bool Copy { get; init; }

    static readonly (int h, int f)[] Ladder = { (1080, 60), (720, 60), (720, 30), (540, 30), (480, 30), (360, 30) };
    const double MinBpp = 0.04;

    public static long LimitBytes(int limitMb) => limitMb * 1_000_000L - 50_000;
    static int AudioFor(double duration) => duration <= 60 ? 128 : duration <= 180 ? 96 : 64;
    static double BudgetKbits(int limitMb) => LimitBytes(limitMb) * 8 * 0.96 / 1000;

    /// <summary>The ladder for a w×h source at fps (no upscaling, no higher fps than the source).</summary>
    public static List<(int H, int Fps)> Steps(int h, double fps)
    {
        int srcFps = (int)Math.Round(fps > 0 ? fps : 60);
        return Ladder.Select(s => (Math.Min(s.h, h > 0 ? h : s.h) & ~1, Math.Min(s.f, srcFps))).Distinct().ToList();
    }

    static double PixelsPerFrame(int w, int h, int height) => (double)w / Math.Max(1, h) * height * height;

    /// <param name="maxBitrate">Bitrate of the "original" export (bit/s): the small one never gets more.</param>
    public static SmallPlan Make(int w, int h, double fps, double duration, int limitMb, long maxBitrate, double reduce = 1.0, int skipSteps = 0)
    {
        int audio = AudioFor(duration);
        double budget = BudgetKbits(limitMb);
        double room = budget / Math.Max(0.5, duration) - audio;
        int video = (int)(room * reduce);
        double maxSeconds = budget / (150 + audio);
        if (video < 150) return new SmallPlan(0, 0, video, audio, true, maxSeconds);

        var steps = Steps(h, fps);
        var pick = steps[^1];
        for (int i = Math.Min(skipSteps, steps.Count - 1); i < steps.Count; i++)
        {
            var (sh, sf) = steps[i];
            if (video * 1000.0 / (PixelsPerFrame(w, h, sh) * sf) >= MinBpp) { pick = steps[i]; break; }
        }
        // The step follows from the room there is; more bits than the source has would only make the file bigger, not better.
        return new SmallPlan(pick.H, pick.Fps, (int)(Math.Min(room, maxBitrate / 1000.0) * reduce), audio, false, maxSeconds);
    }

    /// <summary>Seconds to cut away so the next better step fits, or null when already at the top.</summary>
    public (double Seconds, string Label)? NextStepHint(int w, int h, double fps, double duration, int limitMb)
    {
        if (TooLong || Copy) return null;
        var steps = Steps(h, fps);
        int idx = steps.IndexOf((Height, Fps));
        if (idx <= 0) return null;
        var (nh, nf) = steps[idx - 1];
        double needVideo = MinBpp * PixelsPerFrame(w, h, nh) * nf / 1000;
        double budget = BudgetKbits(limitMb);
        double d = budget / (needVideo + AudioFor(duration));
        d = budget / (needVideo + AudioFor(d)); // audio rate depends on the new length
        return d < duration ? (duration - d, $"{nh}p{nf}") : null;
    }

    public string Label => TooLong ? T("too long", "te lang") : $"{Height}p{Fps}";
}

/// <summary>Exports through ffmpeg.exe (progress via -progress pipe:1).</summary>
public static class Exporter
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>H.264 encoders in order of preference: GPU first, x264 always works.</summary>
    internal static readonly string[] Encoders = { "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };
    internal static string EncoderArgs(string enc, long br) => enc switch
    {
        "h264_nvenc" => $"-c:v h264_nvenc -preset p5 -tune hq -rc vbr -b:v {br} -maxrate {br * 3 / 2} -bufsize {br * 2}",
        "h264_amf" => $"-c:v h264_amf -quality quality -rc vbr_peak -b:v {br} -maxrate {br * 3 / 2}",
        "h264_qsv" => $"-c:v h264_qsv -b:v {br} -maxrate {br * 3 / 2}",
        _ => $"-c:v libx264 -preset medium -b:v {br} -maxrate {br * 3 / 2} -bufsize {br * 2}",
    };

    static string F(double v) => v.ToString("0.####", Inv);

    /// <summary>Bitrate for the "original" export: the source's own, less when part of the picture is cropped away.</summary>
    static long OriginalBitrate(ClipInfo info, int cropW, int cropH)
    {
        double area = (double)cropW * cropH / Math.Max(1, info.Width * info.Height);
        return Math.Max(2_000_000, (long)(Math.Max(2_000_000, info.VideoBitrate) * Math.Clamp(area * 1.15, 0.3, 1)));
    }

    /// <summary>What the size-limited export will make of this edit.</summary>
    public static SmallPlan PlanSmall(ClipInfo info, ClipEdit edit, int limitMb)
    {
        var (w, h, _, _) = edit.CropPixels(info);
        // Nothing changed and it fits as it is (192 kbps mix track, some room to spare): no re-encode needed.
        if (edit.IsUntouched(info) && (info.VideoBitrate + 200_000) / 8 * info.Duration < SmallPlan.LimitBytes(limitMb) * 0.97)
            return new SmallPlan(h, (int)Math.Round(info.Fps), (int)(info.VideoBitrate / 1000), 192, false, 0) { Copy = true };
        return SmallPlan.Make(w, h, info.Fps, edit.Length, limitMb, OriginalBitrate(info, w, h));
    }

    public static async Task ExportOriginalAsync(ClipInfo info, ClipEdit edit, string output, IProgress<double> progress, CancellationToken ct)
    {
        if (edit.IsUntouched(info))
        {
            // Nothing changed: copy video + the mixed track, no re-encode.
            await RunAsync($"-y -i \"{info.Path}\" -map 0:v:0 -map 0:a:0? -c copy -movflags +faststart \"{output}\"", info.Duration, progress, 0, 1, ct);
            return;
        }
        var (cw, ch, _, _) = edit.CropPixels(info);
        long br = OriginalBitrate(info, cw, ch);
        var errors = new List<string>();
        foreach (var enc in Encoders)
        {
            string v = EncoderArgs(enc, br);
            string args = $"{Input(info, edit)} -filter_complex \"{Graph(info, edit, "", audio: true)}\" " +
                          $"-map [v] -map [mix] {v} -pix_fmt yuv420p -g {(int)Math.Round(info.Fps) * 2} -c:a aac -b:a 192k -movflags +faststart \"{output}\"";
            try
            {
                await RunAsync(args, edit.Length, progress, 0, 1, ct);
                Log.Info($"export original via {enc}: {output}");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { errors.Add($"{enc}: {e.Message}"); TryDelete(output); }
        }
        throw new InvalidOperationException(T("Export failed:\n", "Exporteren mislukt:\n") + string.Join("\n", errors));
    }

    /// <summary>Two-pass x264 to a hard size limit; re-encodes with less bitrate / a lower step until it fits.</summary>
    public static async Task<SmallPlan> ExportSmallAsync(ClipInfo info, ClipEdit edit, int limitMb, string output, IProgress<double> progress, CancellationToken ct)
    {
        var (cw, ch, _, _) = edit.CropPixels(info);
        if (PlanSmall(info, edit, limitMb) is { Copy: true } copy)
        {
            await ExportOriginalAsync(info, edit, output, progress, ct);
            long size = new FileInfo(output).Length;
            Log.Info($"export small: copied, {size:N0} bytes");
            if (size <= SmallPlan.LimitBytes(limitMb)) return copy;
        }
        string log = Path.Combine(Path.GetTempPath(), $"clipt_2pass_{Environment.ProcessId}_{Environment.TickCount64}");
        double length = edit.Length;
        try
        {
            return await FitAsync(cw, ch, info.Fps, length, limitMb, OriginalBitrate(info, cw, ch), output, async plan =>
            {
                string vf = $"scale=-2:{plan.Height}:flags=lanczos,fps={plan.Fps}";
                string x264 = $"-c:v libx264 -preset slow -b:v {plan.VideoKbps}k -pix_fmt yuv420p -passlogfile \"{log}\"";
                await RunAsync($"{Input(info, edit)} -filter_complex \"{Graph(info, edit, vf, audio: false)}\" -map [v] {x264} -pass 1 -an -f null NUL",
                    length, progress, 0, 0.4, ct);
                await RunAsync($"{Input(info, edit)} -filter_complex \"{Graph(info, edit, vf, audio: true)}\" -map [v] -map [mix] {x264} -pass 2 " +
                               $"-c:a aac -b:a {plan.AudioKbps}k -movflags +faststart \"{output}\"", length, progress, 0.4, 0.6, ct);
            });
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(log)!, Path.GetFileName(log) + "*")) TryDelete(f);
        }
    }

    /// <summary>Runs an encode for a size-limited plan until the file fits: less bitrate first, then lower steps.</summary>
    internal static async Task<SmallPlan> FitAsync(int w, int h, double fps, double length, int limitMb, long maxBitrate, string output, Func<SmallPlan, Task> encode)
    {
        long limit = SmallPlan.LimitBytes(limitMb);
        double reduce = 1.0;
        int skip = 0;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var plan = SmallPlan.Make(w, h, fps, length, limitMb, maxBitrate, reduce, skip);
            if (plan.TooLong) throw new InvalidOperationException(T($"Clip is too long for {limitMb} MB (max ± {plan.MaxSeconds:0} s). Make it shorter.", $"Clip is te lang voor {limitMb} MB (max ± {plan.MaxSeconds:0} s). Maak hem korter."));
            await encode(plan);
            long size = new FileInfo(output).Length;
            Log.Info($"export small attempt {attempt + 1}: {plan.Label} {plan.VideoKbps} kbps → {size:N0} bytes (limit {limit:N0})");
            if (size <= limit) return plan;
            reduce *= limit / (double)size * 0.97;
            if (attempt >= 2) { skip++; reduce = 1.0; }
        }
        TryDelete(output);
        throw new InvalidOperationException(T($"Could not get the clip under {limitMb} MB.", $"Kon de clip niet onder {limitMb} MB krijgen."));
    }

    /// <summary>Reads only [In, Out] of the file; filter times below are relative to In.</summary>
    static string Input(ClipInfo info, ClipEdit e) => $"-y -ss {F(e.In)} -t {F(e.Out - e.In)} -i \"{info.Path}\"";

    /// <summary>
    /// Filter graph → [v] (crop, kept pieces joined, extra video filters) and optionally [mix]
    /// (per-source volume → sum without level drop → limiter, cut the same way).
    /// </summary>
    static string Graph(ClipInfo info, ClipEdit e, string videoFilters, bool audio)
    {
        var kept = e.Kept().Select(k => (A: k.Start - e.In, B: k.End - e.In)).ToList();
        int n = kept.Count;
        bool cut = n > 1 || (n == 1 && (kept[0].A > 0.01 || kept[0].B < e.Out - e.In - 0.01));
        var g = new StringBuilder();

        // Video
        var (cw, ch, cx, cy) = e.CropPixels(info);
        string crop = e.Crop != null ? $"crop={cw}:{ch}:{cx}:{cy}" : "null";
        string tail = string.IsNullOrEmpty(videoFilters) ? "null" : videoFilters;
        if (!cut) g.Append($"[0:v]{crop},{tail}[v]");
        else
        {
            g.Append($"[0:v]{crop},split={n}");
            for (int i = 0; i < n; i++) g.Append($"[vs{i}]");
            g.Append(';');
            for (int i = 0; i < n; i++) g.Append($"[vs{i}]trim=start={F(kept[i].A)}:end={F(kept[i].B)},setpts=PTS-STARTPTS[vk{i}];");
            for (int i = 0; i < n; i++) g.Append($"[vk{i}]");
            g.Append($"concat=n={n}:v=1:a=0,{tail}[v]");
        }
        if (!audio) return g.ToString();

        // Audio
        g.Append(';');
        var src = info.Sources;
        var labels = new List<string>();
        for (int i = 0; i < src.Count; i++)
        {
            if (!e.Audible(i)) continue;
            g.Append($"[0:a:{src[i].Index}]volume={F(e.Volumes[i])}[s{i}];");
            labels.Add($"[s{i}]");
        }
        string full = cut ? "[mixfull]" : "[mix]";
        if (labels.Count == 0) g.Append($"anullsrc=r=48000:cl=stereo:d={F(e.Out - e.In)},atrim=duration={F(e.Out - e.In)}{full}");
        else if (labels.Count == 1) g.Append($"{labels[0]}alimiter=limit=0.97:level=false{full}");
        else g.Append($"{string.Concat(labels)}amix=inputs={labels.Count}:normalize=0:duration=longest,alimiter=limit=0.97:level=false{full}");
        if (cut)
        {
            g.Append($";[mixfull]asplit={n}");
            for (int i = 0; i < n; i++) g.Append($"[as{i}]");
            g.Append(';');
            for (int i = 0; i < n; i++) g.Append($"[as{i}]atrim=start={F(kept[i].A)}:end={F(kept[i].B)},asetpts=PTS-STARTPTS[ak{i}];");
            for (int i = 0; i < n; i++) g.Append($"[ak{i}]");
            g.Append($"concat=n={n}:v=0:a=1[mix]");
        }
        return g.ToString();
    }

    internal static async Task RunAsync(string args, double duration, IProgress<double> progress, double from, double span, CancellationToken ct)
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
