using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using Clipt.Core;

namespace Clipt.Media;

/// <summary>Thumbnails made with ffmpeg.exe, cached in %LOCALAPPDATA%\Clipt\thumbs (key = path + size + mtime).</summary>
public static class Thumbnails
{
    static readonly SemaphoreSlim Gate = new(2);
    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clipt", "thumbs");

    static string Key(string clip, string kind)
    {
        var fi = new FileInfo(clip);
        var h = SHA1.HashData(Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{kind}"));
        return Path.Combine(Folder, Convert.ToHexString(h)[..20] + ".jpg");
    }

    /// <summary>One frame at ~1 s, 320 px wide.</summary>
    public static Task<BitmapImage?> PosterAsync(string clip) =>
        MakeAsync(clip, "poster", f => $"-ss 1 -i \"{clip}\" -frames:v 1 -vf scale=320:-2 -q:v 4 \"{f}\"");

    /// <summary>A strip of `count` frames spread over the clip, tiled into one image (for the timeline).</summary>
    public static Task<BitmapImage?> StripAsync(string clip, double duration, int count) =>
        MakeAsync(clip, $"strip{count}", f =>
            $"-i \"{clip}\" -vf \"fps={(count / Math.Max(0.5, duration)).ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture)},scale=160:-2,tile={count}x1\" -frames:v 1 -q:v 5 \"{f}\"");

    static async Task<BitmapImage?> MakeAsync(string clip, string kind, Func<string, string> args)
    {
        try
        {
            string file = Key(clip, kind);
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Folder);
                await Gate.WaitAsync();
                try
                {
                    string tmp = file + ".tmp.jpg";
                    var psi = new ProcessStartInfo(Ffmpeg.Exe, $"-hide_banner -loglevel error -y {args(tmp)}")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                    using var p = Process.Start(psi)!;
                    await p.StandardError.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    if (p.ExitCode != 0 || !File.Exists(tmp)) return null;
                    File.Move(tmp, file, true);
                }
                finally { Gate.Release(); }
            }
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
            bmp.UriSource = new Uri(file);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception e)
        {
            Log.Warn($"thumbnail {Path.GetFileName(clip)}: {e.Message}");
            return null;
        }
    }
}
