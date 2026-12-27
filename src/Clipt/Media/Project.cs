using System.Text.Json;
using System.Text.Json.Serialization;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>A piece of a clip on a track. Times in seconds; In/Out are source times, Start is the place on the timeline.</summary>
public sealed class ProjectItem
{
    public int Id { get; set; }
    /// <summary>Items with the same link (video + its audio) are selected, moved and trimmed together. 0 = not linked.</summary>
    public int Link { get; set; }
    public string Path { get; set; } = "";
    public double Start { get; set; }
    public double In { get; set; }
    public double Out { get; set; }
    /// <summary>Which sound of the file: 0 = the first (in clips of Clipt: everything together), else the number of the track.</summary>
    public int Sound { get; set; }
    /// <summary>Length of the whole source file: how far the edges can be pulled out.</summary>
    public double SourceLength { get; set; }

    /// <summary>2 = twice as fast, 0.5 = slow motion. The pitch of the sound goes along.</summary>
    public double Speed { get; set; } = 1;
    /// <summary>Seconds (on the timeline) at the start/end: picture from/to black or white, sound from/to silence.</summary>
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }

    /// <summary>Crossfade: seconds at the start in which the piece before it on the track still goes on (past its own end) and
    /// flows over into this one. Only works while the two touch, see <see cref="Project.CrossOf"/>.</summary>
    public double Cross { get; set; }

    // Sound
    public double Volume { get; set; } = 1;

    // Picture
    public bool FadeWhite { get; set; }
    public string Look { get; set; } = "";
    /// <summary>-100..100, 0 = unchanged.</summary>
    public int Brightness { get; set; }
    public int Contrast { get; set; }
    public int Saturation { get; set; }
    /// <summary>1..4; Pan -100..100 = which part is in view (0 = middle).</summary>
    public double Zoom { get; set; } = 1;
    public int PanX { get; set; }
    public int PanY { get; set; }
    public bool Mirror { get; set; }
    public bool Vignette { get; set; }
    public bool Bars { get; set; }
    public string Text { get; set; } = "";
    /// <summary>"top", "middle" or "bottom".</summary>
    public string TextPlace { get; set; } = "bottom";
    public int TextSize { get; set; } = 1;
    public int TextColor { get; set; }

    [JsonIgnore] public double Length => (Out - In) / Speed;
    [JsonIgnore] public double End => Start + Length;
    public ProjectItem Clone() => (ProjectItem)MemberwiseClone();

    /// <summary>The fades as they are used: together never longer than the piece.</summary>
    [JsonIgnore] public (double In, double Out) Fades
    {
        get { double a = Math.Clamp(FadeIn, 0, Length); return (a, Math.Clamp(FadeOut, 0, Length - a)); }
    }

    /// <summary>0..1 at t seconds into the piece.</summary>
    public double FadeAt(double t)
    {
        var (a, b) = Fades;
        double f = 1;
        if (t < a) f = t / a;
        if (b > 0 && t > Length - b) f = Math.Min(f, (Length - t) / b);
        return Math.Clamp(f, 0, 1);
    }

    /// <summary>Anything that changes the picture besides fades and speed.</summary>
    [JsonIgnore] public bool HasPictureFx => Look.Length > 0 || Brightness != 0 || Contrast != 0 || Saturation != 0 || Zoom > 1 || Mirror || Vignette || Bars || !string.IsNullOrWhiteSpace(Text);
    [JsonIgnore] public bool Plain => !HasPictureFx && Speed == 1 && FadeIn == 0 && FadeOut == 0 && Cross == 0;

    /// <summary>Takes over the effects (not the speed: that would change its length). Both must be picture or both sound.</summary>
    public void CopyEffects(ProjectItem o)
    {
        (FadeIn, FadeOut, Volume, FadeWhite) = (o.FadeIn, o.FadeOut, o.Volume, o.FadeWhite);
        (Look, Brightness, Contrast, Saturation) = (o.Look, o.Brightness, o.Contrast, o.Saturation);
        (Zoom, PanX, PanY, Mirror, Vignette, Bars) = (o.Zoom, o.PanX, o.PanY, o.Mirror, o.Vignette, o.Bars);
        (Text, TextPlace, TextSize, TextColor) = (o.Text, o.TextPlace, o.TextSize, o.TextColor);
    }

    /// <summary>Values from a file: everything back in range.</summary>
    public void Clean()
    {
        static double In(double v, double lo, double hi, double other) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : other;
        Speed = Speed > 0 ? In(Speed, 0.1, 10, 1) : 1;
        FadeIn = In(FadeIn, 0, 60, 0); FadeOut = In(FadeOut, 0, 60, 0);
        Cross = In(Cross, 0, 10, 0);
        Sound = Math.Max(0, Sound);
        Volume = In(Volume, 0, 4, 1); Zoom = In(Zoom, 1, 4, 1);
        Brightness = Math.Clamp(Brightness, -100, 100); Contrast = Math.Clamp(Contrast, -100, 100); Saturation = Math.Clamp(Saturation, -100, 100);
        PanX = Math.Clamp(PanX, -100, 100); PanY = Math.Clamp(PanY, -100, 100);
        Look ??= ""; Text ??= ""; TextPlace ??= "bottom";
    }
}

public sealed class ProjectTrack
{
    public bool Audio { get; set; }
    /// <summary>Hidden (video) or muted (audio).</summary>
    public bool Off { get; set; }
    public List<ProjectItem> Items { get; set; } = new();
}

/// <summary>What is visible from Start to End: source Path from In on, at the speed and with the effects of Item (a copy).
/// During a crossfade From is the piece before it, which flows over into Item in Cross seconds from Item.Start on.</summary>
public sealed record VideoSegment(double Start, double End, string Path, double In, ProjectItem Item, ProjectItem? From = null, double Cross = 0)
{
    /// <summary>Source time of From at t (past its Out).</summary>
    public double FromAt(double t) => From!.In + (t - From.Start) * From.Speed;
    /// <summary>0..1: how much of Item is in the picture.</summary>
    public double Mix(double t) => From == null ? 1 : Math.Clamp((t - Item.Start) / Cross, 0, 1);
    public double SourceAt(double t) => In + (t - Start) * Item.Speed;
}

/// <summary>Items copied from the timeline: times relative to the first one, tracks by kind and number.</summary>
public sealed record CopiedItem(ProjectItem Item, bool Audio, int Track);

/// <summary>
/// The video editor's timeline: video tracks (the highest one with a picture wins) and audio tracks (all mixed).
/// Items on a track never overlap: placing something overwrites what was there.
/// </summary>
public sealed class Project
{
    public const double MinLength = 0.1;
    const double Eps = 1e-4;

    /// <summary>Video tracks bottom to top, then audio tracks.</summary>
    public List<ProjectTrack> Tracks { get; set; } = new();
    public int LastId { get; set; }

    public static Project New() => new() { Tracks = { new(), new(), new() { Audio = true }, new() { Audio = true } } };

    public string ToJson() => JsonSerializer.Serialize(this);

    public static Project FromJson(string json)
    {
        var p = JsonSerializer.Deserialize<Project>(json) ?? New();
        foreach (var i in p.Items) i.Clean();
        foreach (var t in p.Tracks) t.Items.RemoveAll(i => i.Path.Length == 0 || i.Length < 0.01 || i.Start < 0 || i.In < 0);
        if (!p.Tracks.Any(t => !t.Audio)) p.Tracks.Insert(0, new());
        if (!p.Tracks.Any(t => t.Audio)) p.Tracks.Add(new() { Audio = true });
        return p;
    }

    public static Project Load(string file)
    {
        try { if (File.Exists(file)) return FromJson(File.ReadAllText(file)); }
        catch (Exception e) { Log.Warn($"project load: {e.Message}"); }
        return New();
    }

    public void Save(string file)
    {
        try
        {
            // Through a temp file: a crash halfway never leaves a broken project.
            File.WriteAllText(file + ".tmp", ToJson());
            File.Move(file + ".tmp", file, true);
        }
        catch (Exception e) { Log.Warn($"project save: {e.Message}"); }
    }

    /// <summary>Clips were moved to another folder (old → new path): the saved project follows them.</summary>
    public static void MoveClips(string file, IReadOnlyDictionary<string, string> places)
    {
        if (!File.Exists(file)) return;
        try
        {
            var p = FromJson(File.ReadAllText(file));
            var moved = p.Items.Where(i => places.ContainsKey(i.Path)).ToList();
            foreach (var i in moved) i.Path = places[i.Path];
            if (moved.Count > 0) p.Save(file);
        }
        catch (Exception e) { Log.Warn($"project paths: {e.Message}"); }
    }

    [JsonIgnore] public IEnumerable<ProjectItem> Items => Tracks.SelectMany(t => t.Items);
    [JsonIgnore] public double Length => Items.Select(i => i.End).DefaultIfEmpty(0).Max();
    [JsonIgnore] public bool Empty => !Items.Any();
    public List<ProjectTrack> Kind(bool audio) => Tracks.Where(t => t.Audio == audio).ToList();
    public ProjectTrack TrackOf(ProjectItem item) => Tracks.First(t => t.Items.Contains(item));
    public int NumberOf(ProjectTrack t) => Kind(t.Audio).IndexOf(t);
    public string NameOf(ProjectTrack t) => (t.Audio ? "A" : "V") + (NumberOf(t) + 1);

    public ProjectTrack AddTrack(bool audio)
    {
        var t = new ProjectTrack { Audio = audio };
        if (audio) Tracks.Add(t); else Tracks.Insert(Kind(false).Count, t);
        return t;
    }

    /// <summary>Track <paramref name="number"/> (from 0) of a kind; made when it doesn't exist yet.</summary>
    ProjectTrack Track(bool audio, int number)
    {
        while (Kind(audio).Count <= number) AddTrack(audio);
        return Kind(audio)[number];
    }

    /// <summary>The items plus everything linked to them.</summary>
    public HashSet<int> WithLinks(IEnumerable<int> ids)
    {
        var set = ids.ToHashSet();
        var links = Items.Where(i => i.Link != 0 && set.Contains(i.Id)).Select(i => i.Link).ToHashSet();
        foreach (var i in Items) if (links.Contains(i.Link)) set.Add(i.Id);
        return set;
    }

    /// <summary>Puts a whole clip on the timeline: picture on the track, sound on the audio track with the same number.
    /// On an audio track only the sound is placed. Returns the new items.</summary>
    public HashSet<int> AddClip(ClipInfo info, double start, ProjectTrack? track = null)
    {
        track ??= Kind(false)[0];
        int n = NumberOf(track);
        bool video = !track.Audio && info.Width > 0, audio = info.Audio.Count > 0;
        int link = video && audio ? ++LastId : 0;
        ProjectItem Make() => new() { Id = ++LastId, Link = link, Path = info.Path, Start = Math.Max(0, start), In = 0, Out = info.Duration, SourceLength = info.Duration };
        var added = new HashSet<int>();
        if (video) { var i = Make(); track.Items.Add(i); added.Add(i.Id); }
        if (audio)
        {
            var i = Make();
            var t = Track(true, n);
            // Music (sound without a picture) under this spot stays: the sound of the clip goes to a free track.
            bool Free(ProjectTrack x) => !x.Items.Any(o => o.Start < i.End - Eps && o.End > i.Start + Eps);
            if (video && t.Items.Any(o => o.Link == 0 && o.Start < i.End - Eps && o.End > i.Start + Eps)) t = Kind(true).FirstOrDefault(Free) ?? AddTrack(true);
            t.Items.Add(i);
            added.Add(i.Id);
        }
        Settle(added);
        return added;
    }

    /// <summary>Puts music under the video, on a sound track no video track uses (so clips never overwrite it).
    /// Longer than the video: it stops there, with a fade-out.</summary>
    public HashSet<int> AddMusic(ClipInfo info)
    {
        double length = Length;
        int own = Kind(false).Count;
        var track = Kind(true).Skip(own).FirstOrDefault(t => t.Items.Count == 0);
        while (track == null) if (AddTrack(true) is var t && NumberOf(t) >= own) track = t;
        var i = new ProjectItem { Id = ++LastId, Path = info.Path, Out = info.Duration, SourceLength = info.Duration, Volume = 0.5 };
        if (length > MinLength && info.Duration > length) { i.Out = length; i.FadeOut = Math.Min(2, length / 4); }
        track.Items.Add(i);
        return new() { i.Id };
    }

    /// <summary>Changes the speed of pieces (with what is linked to them). Everything after a piece moves along, so nothing
    /// is overwritten when it gets longer and no gap appears when it gets shorter.</summary>
    public bool SetSpeed(HashSet<int> ids, double speed)
    {
        ids = WithLinks(ids);
        var groups = Items.Where(i => ids.Contains(i.Id)).GroupBy(i => i.Link != 0 ? i.Link : -i.Id).Select(g => g.ToList()).OrderBy(g => g.Min(i => i.Start)).ToList();
        bool changed = false;
        foreach (var g in groups)
        {
            if (g.All(i => i.Speed == speed)) continue;
            changed = true;
            double first = g.Min(i => i.Start), end = g.Max(i => i.End);
            foreach (var i in g)
            {
                i.Start = first + (i.Start - first) * i.Speed / speed; // picture and sound stay in sync
                i.Speed = speed;
            }
            Shift(end, g.Max(i => i.End) - end, g);
            Settle(g.Select(i => i.Id).ToHashSet());
        }
        return changed;
    }

    /// <summary>Moves everything that starts at or after t; to the left only as far as nothing overlaps.</summary>
    double Shift(double t, double by, List<ProjectItem> except)
    {
        bool Later(ProjectItem i) => i.Start >= t - Eps && !except.Contains(i);
        if (by < 0)
            foreach (var tr in Tracks)
                if (tr.Items.Any(Later))
                    by = Math.Max(by, Math.Min(0, tr.Items.Where(i => !Later(i)).Select(i => i.End).DefaultIfEmpty(0).Max() - tr.Items.Where(Later).Min(i => i.Start)));
        foreach (var i in Items.Where(Later).ToList()) i.Start += by;
        return by;
    }

    /// <summary>Removes every moment without a clip. Music (sound that doesn't belong to a clip) stays where it is.</summary>
    public bool CloseGaps()
    {
        double end = 0, shift = 0;
        var pictures = Kind(false).SelectMany(t => t.Items).ToHashSet();
        foreach (var i in Items.Where(i => pictures.Count == 0 || i.Link != 0 || pictures.Contains(i)).OrderBy(i => i.Start).ToList())
        {
            double e = i.End;
            if (i.Start > end + Eps) shift += i.Start - end;
            end = Math.Max(end, e);
            i.Start -= shift;
        }
        return shift > 0;
    }

    /// <summary>Makes room for items that were just placed or moved: what lies under them is trimmed, split or removed.</summary>
    public void Settle(HashSet<int> placed)
    {
        var links = new Dictionary<int, int>();
        foreach (var t in Tracks)
        {
            foreach (var p in t.Items.Where(i => placed.Contains(i.Id)).ToList()) Clear(t, p.Start, p.End, placed, links);
            t.Items.Sort((a, b) => a.Start.CompareTo(b.Start));
        }
        EndCrosses();
    }

    // ---------- crossfades ----------

    const double Touch = 0.005;

    static ProjectItem? Before(IEnumerable<ProjectItem> track, ProjectItem i) => track.FirstOrDefault(o => o != i && Math.Abs(o.End - i.Start) < Touch);

    /// <summary>The crossfade at the start of a piece as it is used: the piece before it, and how long (it must have that much left after its end).</summary>
    public static (ProjectItem From, double Seconds)? CrossOf(IEnumerable<ProjectItem> track, ProjectItem i)
    {
        if (i.Cross <= 0 || Before(track, i) is not { } from) return null;
        double s = Math.Min(Math.Min(i.Cross, i.Length), (from.SourceLength - from.Out) / from.Speed);
        return s < 0.05 ? null : (from, s);
    }

    /// <summary>A piece that was moved away from the one before it has no crossfade any more.</summary>
    void EndCrosses() { foreach (var t in Tracks) foreach (var i in t.Items) if (i.Cross > 0 && Before(t.Items, i) == null) i.Cross = 0; }

    /// <summary>
    /// Lets pieces (with what is linked to them) flow over from the piece before them, 0 = a plain cut again. They really overlap:
    /// the piece before ends earlier by that much and everything from here on moves to the left, so nothing is lost.
    /// </summary>
    public bool SetCross(HashSet<int> ids, double seconds)
    {
        ids = WithLinks(ids);
        bool changed = false;
        foreach (var g in Items.Where(i => ids.Contains(i.Id)).GroupBy(i => i.Link != 0 ? i.Link : -i.Id).Select(g => g.ToList()).OrderBy(g => g.Min(i => i.Start)).ToList())
        {
            var pairs = g.Select(i => (Item: i, From: Before(TrackOf(i).Items, i)!)).Where(p => p.From != null).ToList();
            if (pairs.Count == 0) continue;
            double now = pairs.Max(p => p.Item.Cross), d = seconds - now;
            if (d > 0) d = Math.Min(d, Math.Min(pairs.Min(p => p.From.Length - Math.Max(MinLength, p.From.Cross)), pairs.Min(p => p.Item.Length) - now));
            if (Math.Abs(d) < Eps || d < 0 && now <= 0) continue;
            double at = pairs.Min(p => p.Item.Start);
            foreach (var (_, from) in pairs) from.Out -= d * from.Speed;
            double moved = -Shift(at, -d, new());
            foreach (var (i, from) in pairs)
            {
                from.Out = Math.Min(from.SourceLength, from.Out + (d - moved) * from.Speed); // another track was in the way
                i.Cross = Math.Max(0, now + moved);
                if (i.Cross > 0) i.FadeIn = from.FadeOut = 0;
            }
            changed |= moved != 0;
        }
        return changed;
    }

    void Clear(ProjectTrack t, double a, double b, HashSet<int> keep, Dictionary<int, int> links)
    {
        foreach (var i in t.Items.ToList())
        {
            if (keep.Contains(i.Id) || i.End <= a + Eps || i.Start >= b - Eps) continue;
            bool left = i.Start < a - MinLength, right = i.End > b + MinLength;
            if (left && right) t.Items.Add(TailOf(i, b, links));
            if (left) { i.Out = i.In + (a - i.Start) * i.Speed; i.FadeOut = 0; }
            else if (right) { i.In += (b - i.Start) * i.Speed; i.Start = b; i.FadeIn = 0; i.Cross = 0; }
            else t.Items.Remove(i);
        }
    }

    /// <summary>New item for the part of i from time t on. Tails of linked items are linked to each other.</summary>
    ProjectItem TailOf(ProjectItem i, double t, Dictionary<int, int> links)
    {
        var r = i.Clone();
        r.Id = ++LastId;
        r.In += (t - i.Start) * i.Speed;
        r.Start = t;
        r.FadeIn = 0;
        r.Cross = 0;
        if (i.Link != 0)
        {
            if (!links.TryGetValue(i.Link, out int l)) links[i.Link] = l = ++LastId;
            r.Link = l;
        }
        return r;
    }

    /// <summary>Cuts the given items (all items when none are given) at t. Returns how many were cut.</summary>
    public int Split(double t, HashSet<int> only)
    {
        var links = new Dictionary<int, int>();
        int n = 0;
        foreach (var tr in Tracks)
            foreach (var i in tr.Items.ToList())
            {
                if (only.Count > 0 && !only.Contains(i.Id)) continue;
                if (t < i.Start + MinLength || t > i.End - MinLength) continue;
                tr.Items.Add(TailOf(i, t, links));
                i.Out = i.In + (t - i.Start) * i.Speed;
                i.FadeOut = 0;
                tr.Items.Sort((a, b) => a.Start.CompareTo(b.Start));
                n++;
            }
        return n;
    }

    public void Remove(HashSet<int> ids) { foreach (var t in Tracks) t.Items.RemoveAll(i => ids.Contains(i.Id)); EndCrosses(); }

    /// <summary>The sound of clips apart: a piece per channel (Game, Chat, Media…) under each other, still linked to the picture.
    /// channels gives the track numbers in the file; fewer than two = nothing to split.</summary>
    public bool SplitSound(HashSet<int> ids, Func<ProjectItem, IReadOnlyList<int>> channels)
    {
        bool changed = false;
        foreach (var item in Kind(true).SelectMany(t => t.Items).Where(i => ids.Contains(i.Id) && i.Sound == 0).OrderBy(i => i.Start).ToList())
        {
            var list = channels(item);
            if (list.Count < 2) continue;
            changed = true;
            item.Sound = list[0];
            int number = NumberOf(TrackOf(item));
            foreach (int n in list.Skip(1))
            {
                // The next track down with room, so the same channel of several clips ends up on the same track.
                bool Free(ProjectTrack t) => t.Items.All(o => o.Start >= item.End - Eps || o.End <= item.Start + Eps);
                do number++; while (number < Kind(true).Count && !Free(Kind(true)[number]));
                var copy = item.Clone();
                (copy.Id, copy.Sound) = (++LastId, n);
                var track = Track(true, number);
                track.Items.Add(copy);
                track.Items.Sort((a, b) => a.Start.CompareTo(b.Start));
                ids.Add(copy.Id);
            }
        }
        EndCrosses();
        return changed;
    }

    /// <summary>Back to one piece with all the sound (volumes and fades of the first channel).</summary>
    public bool JoinSound(HashSet<int> ids)
    {
        var parts = Kind(true).SelectMany(t => t.Items).Where(i => ids.Contains(i.Id) && i.Sound > 0).ToList();
        foreach (var g in parts.GroupBy(i => (i.Link, i.Path, Math.Round(i.Start, 2), Math.Round(i.In, 2))))
        {
            g.First().Sound = 0;
            foreach (var other in g.Skip(1)) { TrackOf(other).Items.Remove(other); ids.Remove(other.Id); }
        }
        EndCrosses();
        return parts.Count > 0;
    }

    public void Unlink(HashSet<int> ids) { foreach (var i in Items) if (ids.Contains(i.Id)) i.Link = 0; }

    public List<CopiedItem> Copy(HashSet<int> ids)
    {
        var list = Tracks.SelectMany(t => t.Items.Where(i => ids.Contains(i.Id)).Select(i => new CopiedItem(i.Clone(), t.Audio, NumberOf(t)))).ToList();
        double first = list.Select(c => c.Item.Start).DefaultIfEmpty(0).Min();
        foreach (var c in list) c.Item.Start -= first;
        return list;
    }

    /// <summary>Pastes at t on the tracks the items came from. Returns the new items.</summary>
    public HashSet<int> Paste(IEnumerable<CopiedItem> copied, double t)
    {
        var links = new Dictionary<int, int>();
        var added = new HashSet<int>();
        foreach (var c in copied)
        {
            var i = c.Item.Clone();
            i.Id = ++LastId;
            i.Start += t;
            if (i.Link != 0)
            {
                if (!links.TryGetValue(i.Link, out int l)) links[i.Link] = l = ++LastId;
                i.Link = l;
            }
            Track(c.Audio, c.Track).Items.Add(i);
            added.Add(i.Id);
        }
        Settle(added);
        return added;
    }

    /// <summary>The picture as one row of segments: per moment the highest visible track that has something. Gaps are black.</summary>
    public List<VideoSegment> VideoSegments(Func<ProjectItem, bool>? use = null)
    {
        var tracks = Tracks.Where(t => !t.Audio && !t.Off).Select(t => t.Items.Where(i => use == null || use(i)).ToList()).Reverse().ToList();
        var crosses = new Dictionary<int, (ProjectItem From, double Seconds)>();
        foreach (var t in tracks) foreach (var i in t) if (CrossOf(t, i) is { } c) crosses[i.Id] = (c.From.Clone(), c.Seconds);
        var times = tracks.SelectMany(t => t).SelectMany(i => crosses.TryGetValue(i.Id, out var c) ? new[] { i.Start, i.Start + c.Seconds, i.End } : new[] { i.Start, i.End }).Distinct().Order().ToList();
        var list = new List<VideoSegment>();
        for (int k = 0; k + 1 < times.Count; k++)
        {
            double a = times[k], b = times[k + 1], mid = (a + b) / 2;
            if (b - a < Eps) continue;
            // LastOrDefault: while dragging, the dragged item is last in the list and lies on top.
            var item = tracks.Select(t => t.LastOrDefault(i => i.Start <= mid && i.End > mid)).FirstOrDefault(i => i != null);
            if (item == null) continue;
            double src = item.In + (a - item.Start) * item.Speed;
            var (from, cross) = crosses.TryGetValue(item.Id, out var x) && mid < item.Start + x.Seconds ? x : (null, 0);
            // A cut without a change just plays on: keep it one segment.
            if (list.Count > 0 && list[^1] is var p && p.Path == item.Path && Math.Abs(p.End - a) < Eps && Math.Abs(p.SourceAt(p.End) - src) < Eps
                && p.From?.Id == from?.Id && (p.Item.Id == item.Id || p.Item.Plain && item.Plain))
                list[^1] = p with { End = b };
            else list.Add(new VideoSegment(a, b, item.Path, src, item.Clone(), from, cross));
        }
        return list;
    }

    /// <summary>Audio items that are heard. CrossIn = flows over from the one before it; Tail = goes on that long after its end, into the next.</summary>
    public IEnumerable<(ProjectItem Item, double CrossIn, double Tail)> HeardItems()
    {
        foreach (var t in Tracks.Where(t => t.Audio && !t.Off))
        {
            var crosses = t.Items.Select(i => (Item: i, Cross: CrossOf(t.Items, i))).Where(c => c.Cross != null).ToList();
            foreach (var i in t.Items)
                yield return (i, crosses.FirstOrDefault(c => c.Item == i).Cross?.Seconds ?? 0, crosses.FirstOrDefault(c => c.Cross!.Value.From == i).Cross?.Seconds ?? 0);
        }
    }
}

/// <summary>What the editor knows about the source files: facts, sound and a thumbnail. Loaded on demand, freed with the editor.</summary>
public sealed class MediaPool : IDisposable
{
    public sealed class Source
    {
        public ClipInfo? Info;
        /// <summary>Decoded sound per track of the file; null = still loading.</summary>
        public readonly Dictionary<int, DecodedTrack?> Sounds = new();
        public DecodedTrack? Audio => Sounds.GetValueOrDefault(0);
        public System.Windows.Media.Imaging.BitmapSource? Poster;
        public bool Missing;
    }

    readonly Dictionary<string, Source> _sources = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _gate = new(2);
    /// <summary>A source finished loading (UI thread).</summary>
    public event Action? Loaded;
    public int Loading { get; private set; }

    /// <summary>The source, starting to load it when it is new. Call from the UI thread.</summary>
    public Source Get(string path)
    {
        if (_sources.TryGetValue(path, out var s)) return s;
        _sources[path] = s = new Source { Missing = !File.Exists(path) };
        if (!s.Missing) _ = LoadAsync(path, s);
        return s;
    }

    /// <summary>The sound a piece plays, or null while it isn't loaded. Separate channels are decoded once something uses them.</summary>
    public DecodedTrack? Sound(ProjectItem i)
    {
        var s = Get(i.Path);
        if (s.Sounds.TryGetValue(i.Sound, out var a)) return a;
        if (i.Sound == 0 || s.Info == null) return null;
        s.Sounds[i.Sound] = null;
        if (i.Sound < s.Info.Audio.Count) _ = LoadSoundAsync(s, s.Info, i.Sound);
        return null;
    }

    async Task LoadSoundAsync(Source s, ClipInfo info, int n)
    {
        Loading++;
        try
        {
            await _gate.WaitAsync(_cts.Token);
            try { s.Sounds[n] = await Task.Run(() => DecodedTrack.DecodeAll(info, new[] { info.Audio[n] }, _cts.Token)[0], _cts.Token); }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Error($"sound {n} of {info.Path}", e); }
        Loading--;
        if (!_cts.IsCancellationRequested) Loaded?.Invoke();
    }

    async Task LoadAsync(string path, Source s)
    {
        Loading++;
        try
        {
            var poster = Thumbnails.PosterAsync(path);
            await _gate.WaitAsync(_cts.Token);
            try
            {
                s.Info = await Task.Run(() => ClipInfo.Probe(path), _cts.Token);
                // Clipt clips: track 0 is the mix of all sources.
                if (s.Info.Audio.Count > 0)
                    s.Sounds[0] = await Task.Run(() => DecodedTrack.DecodeAll(s.Info, new[] { s.Info.Audio[0] }, _cts.Token)[0], _cts.Token);
            }
            finally { _gate.Release(); }
            s.Poster = await poster;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Error($"media {path}", e); s.Missing = true; }
        Loading--;
        if (!_cts.IsCancellationRequested) Loaded?.Invoke();
    }

    public void Dispose() => _cts.Cancel();
}
