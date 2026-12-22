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
    /// <summary>Length of the whole source file: how far the edges can be pulled out.</summary>
    public double SourceLength { get; set; }

    [JsonIgnore] public double Length => Out - In;
    [JsonIgnore] public double End => Start + Out - In;
    public ProjectItem Clone() => (ProjectItem)MemberwiseClone();
}

public sealed class ProjectTrack
{
    public bool Audio { get; set; }
    /// <summary>Hidden (video) or muted (audio).</summary>
    public bool Off { get; set; }
    public List<ProjectItem> Items { get; set; } = new();
}

/// <summary>What is visible from Start to End: source Path from In on.</summary>
public sealed record VideoSegment(double Start, double End, string Path, double In);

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
        if (audio) { var i = Make(); Track(true, n).Items.Add(i); added.Add(i.Id); }
        Settle(added);
        return added;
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
    }

    void Clear(ProjectTrack t, double a, double b, HashSet<int> keep, Dictionary<int, int> links)
    {
        foreach (var i in t.Items.ToList())
        {
            if (keep.Contains(i.Id) || i.End <= a + Eps || i.Start >= b - Eps) continue;
            bool left = i.Start < a - MinLength, right = i.End > b + MinLength;
            if (left && right) t.Items.Add(TailOf(i, b, links));
            if (left) i.Out = i.In + (a - i.Start);
            else if (right) { i.In += b - i.Start; i.Start = b; }
            else t.Items.Remove(i);
        }
    }

    /// <summary>New item for the part of i from time t on. Tails of linked items are linked to each other.</summary>
    ProjectItem TailOf(ProjectItem i, double t, Dictionary<int, int> links)
    {
        var r = i.Clone();
        r.Id = ++LastId;
        r.In += t - i.Start;
        r.Start = t;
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
                i.Out = i.In + (t - i.Start);
                tr.Items.Sort((a, b) => a.Start.CompareTo(b.Start));
                n++;
            }
        return n;
    }

    public void Remove(HashSet<int> ids) { foreach (var t in Tracks) t.Items.RemoveAll(i => ids.Contains(i.Id)); }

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
        var times = tracks.SelectMany(t => t).SelectMany(i => new[] { i.Start, i.End }).Distinct().Order().ToList();
        var list = new List<VideoSegment>();
        for (int k = 0; k + 1 < times.Count; k++)
        {
            double a = times[k], b = times[k + 1], mid = (a + b) / 2;
            if (b - a < Eps) continue;
            // LastOrDefault: while dragging, the dragged item is last in the list and lies on top.
            var item = tracks.Select(t => t.LastOrDefault(i => i.Start <= mid && i.End > mid)).FirstOrDefault(i => i != null);
            if (item == null) continue;
            double src = item.In + a - item.Start;
            // A cut without a change just plays on: keep it one segment.
            if (list.Count > 0 && list[^1] is var p && p.Path == item.Path && Math.Abs(p.End - a) < Eps && Math.Abs(p.In + p.End - p.Start - src) < Eps)
                list[^1] = p with { End = b };
            else list.Add(new VideoSegment(a, b, item.Path, src));
        }
        return list;
    }

    /// <summary>Audio items that are heard.</summary>
    public IEnumerable<ProjectItem> HeardItems() => Tracks.Where(t => t.Audio && !t.Off).SelectMany(t => t.Items);
}

/// <summary>What the editor knows about the source files: facts, sound and a thumbnail. Loaded on demand, freed with the editor.</summary>
public sealed class MediaPool : IDisposable
{
    public sealed class Source
    {
        public ClipInfo? Info;
        public DecodedTrack? Audio;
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
                    s.Audio = await Task.Run(() => DecodedTrack.DecodeAll(s.Info, new[] { s.Info.Audio[0] }, _cts.Token)[0], _cts.Token);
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
