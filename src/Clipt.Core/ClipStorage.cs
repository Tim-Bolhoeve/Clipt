using System.Text.Json;
using System.Text.RegularExpressions;

namespace Clipt.Core;

/// <summary>
/// Clip folder bookkeeping shared by recorder and window: favourites (stored in &lt;clips&gt;\.clipt\favorites.json,
/// as paths relative to the clips folder so they survive a folder move), total size, and cleanup of old clips.
/// </summary>
public static class ClipStorage
{
    static readonly object Lock = new();

    /// <summary>"&lt;Game&gt; yyyy-MM-dd HH-mm-ss[ (n)].mp4", plus its ".mp4.json" edit file: the names Clipt gives its clips.</summary>
    static readonly Regex ClipName = new(@"^.+ \d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}( \(\d+\))?\.mp4(\.json)?$", RegexOptions.IgnoreCase);

    /// <summary>
    /// Moves clips from the old "clips" folder (before 0.5.2) into the new clips folder. Only game folders that hold
    /// nothing but Clipt's own clip files are moved, so a "clips" folder of the user's own is never touched.
    /// </summary>
    public static void MigrateOldFolder(string oldFolder, string newFolder)
    {
        if (!Directory.Exists(oldFolder) || string.Equals(Path.GetFullPath(oldFolder), Path.GetFullPath(newFolder), StringComparison.OrdinalIgnoreCase)) return;
        lock (Lock)
        {
            try
            {
                int moved = 0;
                foreach (var dir in Directory.GetDirectories(oldFolder))
                {
                    if (Path.GetFileName(dir) == ".clipt") continue;
                    if (Directory.GetDirectories(dir).Length > 0) continue;
                    var files = Directory.GetFiles(dir);
                    if (files.Length == 0 || !files.All(f => ClipName.IsMatch(Path.GetFileName(f)))) continue;
                    string target = Path.Combine(newFolder, Path.GetFileName(dir));
                    Directory.CreateDirectory(target);
                    foreach (var f in files)
                    {
                        string to = Path.Combine(target, Path.GetFileName(f));
                        if (File.Exists(to)) continue;
                        File.Move(f, to);
                        moved++;
                    }
                    if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                // Favourites are relative paths, so they stay valid after the move.
                string oldFav = FavFile(oldFolder), newFav = FavFile(newFolder);
                if (File.Exists(oldFav) && !File.Exists(newFav))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(newFav)!);
                    File.Move(oldFav, newFav);
                    File.SetAttributes(Path.GetDirectoryName(newFav)!, FileAttributes.Directory | FileAttributes.Hidden);
                    var hidden = Path.GetDirectoryName(oldFav)!;
                    if (!Directory.EnumerateFileSystemEntries(hidden).Any()) Directory.Delete(hidden);
                }
                if (!Directory.EnumerateFileSystemEntries(oldFolder).Any()) Directory.Delete(oldFolder);
                if (moved > 0) Log.Info($"moved {moved} files from {oldFolder} to {newFolder}");
            }
            catch (Exception e) { Log.Warn($"old clips folder: {e.Message}"); }
        }
    }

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

    /// <summary>Full paths of the clips used in a video editor project; null when the project exists but can't be read.</summary>
    public static HashSet<string>? ProjectClips(string projectFile)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(projectFile)) return used;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(projectFile));
            foreach (var track in doc.RootElement.GetProperty("Tracks").EnumerateArray())
                foreach (var item in track.GetProperty("Items").EnumerateArray())
                    if (item.GetProperty("Path").GetString() is { Length: > 0 } path) used.Add(Path.GetFullPath(path));
            return used;
        }
        catch (Exception e) { Log.Warn($"cleanup: project unreadable: {e.Message}"); return null; }
    }

    /// <summary>
    /// When the clips take more than the limit: with autoDelete, deletes the oldest non-favourite clips (permanently, with
    /// their edit files) until 90 % of the limit is left; the newest clip and clips used in the video editor's project are
    /// never touched (project unreadable: nothing is deleted). Returns (bytes now, clips deleted).
    /// </summary>
    public static (long Bytes, int Deleted) Enforce(string clipsFolder, int limitGb, bool autoDelete, string projectFile) =>
        Enforce(clipsFolder, limitGb * 1_000_000_000L, autoDelete, projectFile);

    public static (long Bytes, int Deleted) Enforce(string clipsFolder, long limitBytes, bool autoDelete, string projectFile)
    {
        var clips = Clips(clipsFolder);
        long total = clips.Sum(f => f.Length);
        if (limitBytes <= 0 || total <= limitBytes || !autoDelete) return (total, 0);
        if (ProjectClips(projectFile) is not { } inProject) return (total, 0);

        long target = (long)(limitBytes * 0.9);
        var favs = LoadFavorites(clipsFolder);
        int deleted = 0;
        foreach (var f in clips.Skip(1).OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= target) break;
            if (IsFavorite(favs, clipsFolder, f.FullName) || inProject.Contains(f.FullName)) continue;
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
