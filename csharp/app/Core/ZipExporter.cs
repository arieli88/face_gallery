using System.IO;
using System.IO.Compression;
using System.Text;

namespace FaceGallery.Core;

public sealed record ExportItem(string Path, long Size, bool Liked, string People);

public static class ZipExporter
{
    /// <summary>Copies files into a new ZIP. Never overwrites: an existing target gets " (1)". Returns the final path and the files that could not be read.</summary>
    public static (string Zip, List<string> Skipped) Export(string target, string root, IReadOnlyList<ExportItem> items, bool keepTree, bool report,
        IProgress<double>? progress, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(target))!;
        long total = items.Sum(i => i.Size);
        if (FreeSpace(dir) is long free && free < total + (10 << 20))
            throw new IOException($"אין מספיק מקום בכונן היעד: דרושים {Format.Size(total)} ופנויים {Format.Size(free)}.");

        var partial = Path.Combine(dir, $"{Path.GetFileName(target)}.{Guid.NewGuid():N}.partial");
        var skipped = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (report) used.Add("report.csv");
        var csv = new StringBuilder("שם בארכיון,נתיב מקורי,אנשים,לייק\r\n");
        try
        {
            using (var zip = new ZipArchive(new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20), ZipArchiveMode.Create))
            {
                long done = 0;
                var buffer = new byte[1 << 20];
                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    FileStream src;
                    try { src = new(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped.Add(item.Path); done += item.Size; continue; }
                    using (src)
                    {
                        var name = Unique(keepTree ? Path.GetRelativePath(root, item.Path).Replace('\\', '/') : Path.GetFileName(item.Path), used);
                        // Photos and videos are already compressed; storing them is many times faster for about the same size.
                        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                        var time = File.GetLastWriteTime(item.Path);
                        if (time.Year is >= 1980 and <= 2107) entry.LastWriteTime = time;
                        using var dst = entry.Open();
                        for (int n; (n = src.Read(buffer)) > 0;)
                        {
                            ct.ThrowIfCancellationRequested();
                            dst.Write(buffer, 0, n);
                            done += n;
                            progress?.Report(total == 0 ? 1 : Math.Min(1, (double)done / total));
                        }
                        csv.Append($"{Csv(name)},{Csv(item.Path)},{Csv(item.People)},{(item.Liked ? "כן" : "לא")}\r\n");
                    }
                }
                if (report)
                {
                    using var w = new StreamWriter(zip.CreateEntry("report.csv").Open(), new UTF8Encoding(true)); // BOM: Excel needs it for Hebrew
                    w.Write(csv);
                }
            }
            if (skipped.Count == items.Count) throw new IOException("אי אפשר לקרוא אף אחד מהקבצים שנבחרו, ולכן לא נוצר ארכיון.");
            return (MoveUnique(partial, target), skipped);
        }
        catch { File.Delete(partial); throw; }
    }

    // Network folders have no drive letter to ask about.
    static long? FreeSpace(string dir) { try { return new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace; } catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; } }

    static string MoveUnique(string partial, string target)
    {
        for (int i = 0; ; i++)
        {
            var name = i == 0 ? target : Numbered(target, i);
            if (File.Exists(name)) continue;
            File.Move(partial, name);
            return name;
        }
    }

    static string Unique(string name, HashSet<string> used)
    {
        var candidate = name;
        for (int i = 1; !used.Add(candidate); i++) candidate = Numbered(name, i);
        return candidate;
    }

    static string Numbered(string name, int i) { var ext = Path.GetExtension(name); return $"{name[..^ext.Length]} ({i}){ext}"; }

    // A leading =,+,-,@ would run as a formula in Excel.
    static string Csv(string s) => $"\"{(s.Length > 0 && "=+-@".Contains(s[0]) ? "'" : "")}{s.Replace("\"", "\"\"")}\"";
}

public static class Format
{
    public static string Size(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.#} MB",
        _ => $"{(b + 1023) / 1024} KB"
    };
    public static string Duration(long ms) { var t = TimeSpan.FromMilliseconds(ms); return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t:mm\\:ss}"; }
}
