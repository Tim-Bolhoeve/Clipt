using System.Text.Json;

namespace Clipt.Core;

/// <summary>
/// Clip folder bookkeeping shared by recorder and window: favourites (stored in &lt;clips&gt;\.clipt\favorites.json,
/// as paths relative to the clips folder so they survive a folder move), total size, and cleanup of old clips.
/// </summary>
public static class ClipStorage
{
    static readonly object Lock = new();

    static string FavFile(string clipsFolder) => Path.Combine(clipsFolder, ".clipt", "favorites.json");

    public static HashSet<string> LoadFavorites(string clipsFolder)
    {
        lock (Lock)
        {
            try
            {
                var f = FavFile(clipsFolder);
                if (File.Exists(f)) return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(f)) ?? new(), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception e) { Log.Warn($"favorites: {e.Message}"); }
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static bool IsFavorite(HashSet<string> favs, string clipsFolder, string clip) => favs.Contains(Path.GetRelativePath(clipsFolder, clip));

    public static void SetFavorite(string clipsFolder, string clip, bool on)
    {
        lock (Lock)
        {
            var favs = LoadFavorites(clipsFolder);
            string rel = Path.GetRelativePath(clipsFolder, clip);
            if (on) favs.Add(rel); else favs.Remove(rel);
            try
            {
                var f = FavFile(clipsFolder);
                var dir = Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                dir.Attributes |= FileAttributes.Hidden;
                File.WriteAllText(f, JsonSerializer.Serialize(favs.Order().ToList()));
            }
            catch (Exception e) { Log.Warn($"favorites save: {e.Message}"); }
        }
    }

    public static List<FileInfo> Clips(string clipsFolder) =>
        Directory.Exists(clipsFolder)
            ? new DirectoryInfo(clipsFolder).EnumerateFiles("*.mp4", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).ToList()
            : new List<FileInfo>();

    public static long TotalBytes(string clipsFolder) => Clips(clipsFolder).Sum(f => f.Length);

    /// <summary>
    /// When the clips take more than the limit: with autoDelete, deletes the oldest non-favourite clips (permanently, with
    /// their edit files) until 90 % of the limit is left; the newest clip is never touched. Returns (bytes now, clips deleted).
    /// </summary>
    public static (long Bytes, int Deleted) Enforce(string clipsFolder, int limitGb, bool autoDelete) =>
        Enforce(clipsFolder, limitGb * 1_000_000_000L, autoDelete);

    public static (long Bytes, int Deleted) Enforce(string clipsFolder, long limitBytes, bool autoDelete)
    {
        var clips = Clips(clipsFolder);
        long total = clips.Sum(f => f.Length);
        if (limitBytes <= 0 || total <= limitBytes || !autoDelete) return (total, 0);

        long target = (long)(limitBytes * 0.9);
        var favs = LoadFavorites(clipsFolder);
        int deleted = 0;
        foreach (var f in clips.Skip(1).OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= target) break;
            if (IsFavorite(favs, clipsFolder, f.FullName)) continue;
            try
            {
                long len = f.Length;
                f.Delete();
                try { File.Delete(f.FullName + ".json"); } catch { }
                total -= len;
                deleted++;
                Log.Info($"cleanup: deleted {f.FullName} ({len / 1e6:0} MB)");
            }
            catch (Exception e) { Log.Warn($"cleanup {f.Name}: {e.Message}"); }
        }
        foreach (var d in Directory.GetDirectories(clipsFolder))
            try { if (Path.GetFileName(d) != ".clipt" && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        return (total, deleted);
    }

    public static string FormatBytes(long b) => b >= 1_000_000_000 ? $"{b / 1e9:0.0} GB" : $"{b / 1e6:0} MB";
}
