using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace FaceGallery.Core;

public sealed record ScanProgress(string Phase, int Done, int Total, TimeSpan? Eta);

/// <summary>Lets the person pause a running scan; work in flight finishes, nothing new starts.</summary>
public sealed class PauseGate
{
    volatile TaskCompletionSource? _paused;
    public bool IsPaused => _paused is not null;
    public void Pause() => _paused ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Resume() { var p = _paused; _paused = null; p?.TrySetResult(); }
    public Task WaitAsync(CancellationToken ct) => _paused?.Task.WaitAsync(ct) ?? Task.CompletedTask;
}

public sealed class Scanner(Db db, FaceEngine engine, Action<string> log)
{
    const int WorkSide = 1280, ThumbSide = 360, CropSide = 128;
    const int RecallOnAccess = 0x400000, RecallOnOpen = 0x40000;

    static readonly HashSet<string> Photos = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jfif", ".png", ".webp", ".heic", ".heif", ".avif", ".bmp", ".gif", ".tif", ".tiff", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf" };
    static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".avi", ".mkv", ".m4v", ".wmv", ".webm", ".3gp", ".mts", ".m2ts" };

    public PauseGate Gate { get; } = new();
    /// <summary>Raised (on a worker thread) when stored data changed enough to be worth showing: files listed, grouping done.</summary>
    public event Action? Updated;

    /// <summary>The path as it is really spelled on disk, so "c:\pics" and "C:\Pics" share one index.</summary>
    public static string Canonical(string path)
    {
        path = Path.GetFullPath(path.Trim().Trim('"'));
        var root = Path.GetPathRoot(path)!;
        var result = root.Length == 3 ? root.ToUpperInvariant() : root;
        foreach (var part in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            string? real = null;
            try { real = Directory.EnumerateDirectories(result, part).FirstOrDefault(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* parent not listable: keep what was typed */ }
            result = real ?? Path.Combine(result, part);
        }
        return result;
    }

    static IEnumerable<FileRow> Enumerate(string root)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        return new FileSystemEnumerable<FileRow>(root, (ref FileSystemEntry e) => new FileRow
        {
            Path = e.ToFullPath(), Size = e.Length, Mtime = e.LastWriteTimeUtc.UtcTicks,
            IsVideo = Videos.Contains(Path.GetExtension(e.FileName).ToString()),
            // A cloud-only file would be downloaded the moment it is read; this app stays offline.
            Status = ((int)e.Attributes & (RecallOnAccess | RecallOnOpen)) != 0 ? FileStatus.CloudOnly : FileStatus.Pending
        }, opts)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                if (e.IsDirectory || e.FileName.StartsWith("._")) return false; // "._x.jpg" is macOS bookkeeping, not a picture
                var ext = Path.GetExtension(e.FileName).ToString();
                return Photos.Contains(ext) || Videos.Contains(ext);
            },
            // Junctions and folder links can loop back on themselves.
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0 || e.ToFileSystemInfo().LinkTarget is null
        };
    }

    public async Task ScanAsync(string root, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        progress.Report(new("מאתר קבצים", 0, 0, null));
        var todo = await Task.Run(() => db.Sync(root, Enumerate(root).Select(f => { ct.ThrowIfCancellationRequested(); return f; })), ct);
        Updated?.Invoke();

        // Leave about half the cores to the rest of the computer.
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        await AnalyseAllAsync("מזהה פנים בתמונות", [.. todo.Where(f => !f.IsVideo)], workers, AnalysePhotoAsync, progress, ct);
        await AnalyseAllAsync("מזהה פנים בסרטונים", [.. todo.Where(f => f.IsVideo)], GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 10L << 30 ? 2 : 1, AnalyseVideoAsync, progress, ct);
        await FindDuplicatesAsync(root, progress, ct);
    }

    async Task AnalyseAllAsync(string title, List<FileRow> files, int workers, Func<FileRow, CancellationToken, Task<AnalysedFile>> analyse, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        if (files.Count == 0) return;
        progress.Report(new(title, 0, files.Count, null));
        int done = 0;
        var clock = Stopwatch.StartNew();
        // Bounded: if the disk is slower than the analysis, workers wait instead of filling memory.
        var results = Channel.CreateBounded<AnalysedFile>(64);
        var writer = Task.Run(() => StoreAsync(results.Reader));
        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, async (f, token) =>
            {
                if (Gate.IsPaused) { clock.Stop(); await Gate.WaitAsync(token); clock.Start(); }
                AnalysedFile result;
                try { result = await analyse(f, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    log($"{f.Path}: {e.GetType().Name} 0x{e.HResult:X8} {e.Message}");
                    result = new(f.Id, 0, 0, null, 0, null, FileStatus.Failed, Explain(e), []);
                }
                await results.Writer.WriteAsync(result, token);
                int n = Interlocked.Increment(ref done);
                progress.Report(new(title, n, files.Count, n < 5 ? null : clock.Elapsed / n * (files.Count - n)));
            });
        }
        finally
        {
            results.Writer.TryComplete();
            await writer;
            await Task.Run(() => db.Group(engine.Name, engine.Thresholds), CancellationToken.None);
            Updated?.Invoke();
        }
    }

    /// <summary>Saves in batches: one transaction per file would make the disk the bottleneck.</summary>
    async Task StoreAsync(ChannelReader<AnalysedFile> results)
    {
        var batch = new List<AnalysedFile>();
        try
        {
            while (await results.WaitToReadAsync())
            {
                var until = Environment.TickCount64 + 1000;
                while (batch.Count < 50 && Environment.TickCount64 < until)
                {
                    if (results.TryRead(out var r)) batch.Add(r);
                    else if (results.Completion.IsCompleted) break;
                    else await Task.Delay(50);
                }
                db.Save(batch, engine.Name);
                batch.Clear();
            }
        }
        catch
        {
            // Keep draining so workers do not hang on a full channel; the failure still ends the scan when this task is awaited.
            await foreach (var _ in results.ReadAllAsync()) { }
            throw;
        }
    }

    static string Explain(Exception e) => e switch
    {
        UnauthorizedAccessException => "אין הרשאה לקרוא את הקובץ",
        FileNotFoundException or DirectoryNotFoundException => "הקובץ לא נמצא",
        IOException => "הקובץ נעול או לא זמין",
        _ => "הקובץ פגום, או של-Windows חסר רכיב לפורמט הזה"
    };

    async Task<AnalysedFile> AnalysePhotoAsync(FileRow f, CancellationToken ct)
    {
        var img = await Imaging.LoadAsync(f.Path, WorkSide, readDate: true);
        var faces = new List<NewFace>();
        foreach (var face in engine.Analyze(img.Pixels)) faces.Add(await ToNewFace(face, img.Pixels, null));
        return new(f.Id, img.OriginalWidth, img.OriginalHeight, img.Taken?.ToUniversalTime().Ticks, 0, await Imaging.EncodeJpegAsync(img.Pixels, ThumbSide), FileStatus.Done, null, faces);
    }

    async Task<AnalysedFile> AnalyseVideoAsync(FileRow f, CancellationToken ct)
    {
        try { return await SampleVideoAsync(f, ct); }
        // Windows' decoder holds hundreds of MB of native memory that .NET cannot see, so nothing would trigger its release.
        finally { GC.Collect(); GC.WaitForPendingFinalizers(); }
    }

    async Task<AnalysedFile> SampleVideoAsync(FileRow f, CancellationToken ct)
    {
        var v = await Imaging.OpenVideoAsync(f.Path);
        // shortcut: at most 400 samples per video, so beyond ~13 minutes the gap grows past 2s; raise if brief appearances in long films matter.
        var step = TimeSpan.FromSeconds(Math.Max(2, v.Duration.TotalSeconds / 400));
        byte[]? thumb = null;
        int? lastFrame = null;
        var people = new List<NewFace>();
        for (var t = TimeSpan.Zero; t < v.Duration || thumb is null; t += step)
        {
            ct.ThrowIfCancellationRequested();
            await Gate.WaitAsync(ct);
            Pixels frame;
            try { frame = await Imaging.VideoFrameAsync(v, t, WorkSide); }
            catch when (thumb is not null) { continue; } // one bad spot should not lose the whole video
            thumb ??= await Imaging.EncodeJpegAsync(frame, ThumbSide);
            int print = Fingerprint(frame.Bgra);
            if (print == lastFrame) continue; // sparse key frames: same picture as last time
            lastFrame = print;
            foreach (var face in engine.Analyze(frame))
            {
                // One entry per person in the video: the first moment seen, with the best-looking crop.
                int i = people.FindIndex(p => TensorPrimitives.Dot(p.Embedding, face.Embedding) > engine.Thresholds.Join);
                if (i < 0) people.Add(await ToNewFace(face, frame, (long)t.TotalMilliseconds));
                else if (face.Quality > people[i].Quality) people[i] = await ToNewFace(face, frame, people[i].TsMs);
            }
        }
        return new(f.Id, v.Width, v.Height, v.Taken?.ToUniversalTime().Ticks, (long)v.Duration.TotalMilliseconds, thumb, FileStatus.Done, null, people);
    }

    static int Fingerprint(byte[] pixels) { var h = new HashCode(); h.AddBytes(pixels); return h.ToHashCode(); }

    static async Task<NewFace> ToNewFace(Face f, Pixels img, long? ts) =>
        new(f.X / img.Width, f.Y / img.Height, f.W / img.Width, f.H / img.Height, f.Quality, ts, f.Embedding,
            await Imaging.EncodeJpegAsync(Imaging.CropFace(img, f.X, f.Y, f.W, f.H), CropSide));

    /// <summary>Only files that share a size can be identical, so only those are read.</summary>
    async Task FindDuplicatesAsync(string root, IProgress<ScanProgress> progress, CancellationToken ct)
    {
        var files = db.Files(root).Where(f => f.Status != FileStatus.CloudOnly && f.Size > 0).GroupBy(f => f.Size).Where(g => g.Count() > 1).SelectMany(g => g).Where(f => f.Hash is null).ToList();
        if (files.Count == 0) return;
        var hashes = new ConcurrentBag<(long, string)>();
        int done = 0;
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct }, async (f, token) =>
        {
            await Gate.WaitAsync(token);
            try
            {
                await using var s = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan | FileOptions.Asynchronous);
                hashes.Add((f.Id, Convert.ToHexString(await SHA256.HashDataAsync(s, token))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"{f.Path}: {e.Message}"); }
            progress.Report(new("מחפש קבצים זהים", Interlocked.Increment(ref done), files.Count, null));
        });
        db.SetHashes(hashes);
        Updated?.Invoke();
    }
}
