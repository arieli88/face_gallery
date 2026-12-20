using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FaceGallery.Core;

namespace FaceGallery.UI;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public static class Pictures
{
    public static ImageSource? FromBytes(byte[]? jpg)
    {
        if (jpg is null) return null;
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.StreamSource = new MemoryStream(jpg);
        b.EndInit();
        b.Freeze();
        return b;
    }

    public static ImageSource FromPixels(Pixels p)
    {
        var b = BitmapSource.Create(p.Width, p.Height, 96, 96, PixelFormats.Bgr32, null, p.Bgra, p.Width * 4);
        b.Freeze();
        return b;
    }
}

/// <summary>Loads thumbnails off the UI thread, newest request first, and keeps only the most recent ones in memory.</summary>
public sealed class ThumbLoader
{
    const int Keep = 500;
    readonly Db _db;
    readonly ConcurrentStack<MediaItem> _wanted = new();
    readonly SemaphoreSlim _signal = new(0);
    readonly LinkedList<MediaItem> _recent = new();
    readonly ConcurrentDictionary<MediaItem, byte> _notReady = new();

    public ThumbLoader(Db db)
    {
        _db = db;
        for (int i = 0; i < 2; i++) new Thread(Work) { IsBackground = true, Name = "thumbs" }.Start();
    }

    public void Request(MediaItem m) { _wanted.Push(m); _signal.Release(); }

    /// <summary>Asks again for pictures that were on screen before the scan reached them.</summary>
    public void RetryNotReady() { foreach (var m in _notReady.Keys) if (_notReady.TryRemove(m, out _)) Request(m); }

    void Work()
    {
        while (true)
        {
            _signal.Wait();
            if (!_wanted.TryPop(out var m)) continue;
            ImageSource? img = null;
            try { img = Pictures.FromBytes(_db.Thumb(m.Id)); }
            catch (Exception e) { App.Log($"thumb {m.Path}: {e.Message}"); }
            if (img is null) { if (m.Status == FileStatus.Pending) _notReady[m] = 0; else m.SetThumb(null); continue; }
            m.SetThumb(img);
            lock (_recent)
            {
                _recent.AddLast(m);
                if (_recent.Count > Keep) { _recent.First!.Value.ForgetThumb(); _recent.RemoveFirst(); }
            }
        }
    }
}

public sealed class MediaItem(ThumbLoader loader) : Observable
{
    public long Id; public string Path = ""; public FileStatus Status; public string? Error; public string? Hash;
    public long SizeBytes; public bool IsVideo { get; private set; }
    public int Width, Height; public DateTime Taken; public long DurationMs;
    public List<FaceRow> Faces = [];
    public HashSet<long> People = [];

    public string Name { get; private set; } = "";
    public string Dir { get; private set; } = "";
    public string Ext { get; private set; } = "";
    public string SizeText => Format.Size(SizeBytes);
    public string DurationText => Format.Duration(DurationMs);
    public string ResolutionText => Width == 0 ? "" : $"{Width}×{Height}";
    public string Problem => Status switch { FileStatus.Failed => Error ?? "לא נפתח", FileStatus.CloudOnly => "נמצא רק בענן", _ => "" };
    public string Details => string.Join("\n", new[] { Name, SizeText, ResolutionText, Taken.ToString("d.M.yyyy HH:mm"), Dir, Problem }.Where(s => s != ""));

    public void Update(FileRow r)
    {
        Id = r.Id; Path = r.Path; Status = r.Status; Error = r.Error; Hash = r.Hash; SizeBytes = r.Size; IsVideo = r.IsVideo; Width = r.Width; Height = r.Height;
        Taken = new DateTime(r.Taken, DateTimeKind.Utc).ToLocalTime(); DurationMs = r.DurationMs; _liked = r.Liked;
        Name = System.IO.Path.GetFileName(Path); Dir = System.IO.Path.GetDirectoryName(Path) ?? ""; Ext = System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    }
    /// <summary>Tells bindings that everything may have changed.</summary>
    public void RaiseAll() => Raise("");

    bool _liked, _selected, _current;
    public bool Liked { get => _liked; set => Set(ref _liked, value); }
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    /// <summary>Where the keyboard is.</summary>
    public bool IsCurrent { get => _current; set => Set(ref _current, value); }

    ImageSource? _thumb; volatile bool _asked;
    public ImageSource? Thumb
    {
        get
        {
            if (_thumb is null && !_asked) { _asked = true; loader.Request(this); }
            return _thumb;
        }
    }
    public void SetThumb(ImageSource? img) { _thumb = img; Raise(nameof(Thumb)); }
    /// <summary>Frees memory quietly; the picture loads again when the tile is next shown.</summary>
    public void ForgetThumb() { _thumb = null; _asked = false; }
}

public sealed class PersonItem(PersonRow row, int count) : Observable
{
    public long Id => row.Id;
    public string? Name => row.Name;
    public string Title => row.Name ?? "ללא שם";
    public bool HasName => row.Name is not null;
    public int Count => count;
    public ImageSource? Cover { get; } = Pictures.FromBytes(row.Cover);
    bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
    public override string ToString() => $"{Title}, {Count} קבצים";
}

/// <summary>A face shown beside the open photo or video.</summary>
public sealed class FaceItem(FaceRow row, PersonRow? person, ImageSource? crop)
{
    public FaceRow Row => row;
    public PersonRow? Person => person;
    public ImageSource? Crop => crop;
    public string Name => person?.Name ?? "";
    public bool InGroup => person is not null;
    public bool HasTime => row.TsMs is not null;
    public string TimeText => row.TsMs is long t ? $"מופיע ב־{Format.Duration(t)}" : "";
}

public sealed record HeaderRow(string Text, string Count);
public sealed record TileRow(IReadOnlyList<MediaItem> Items, double Tile);
public sealed record Choice<T>(string Text, T Value) { public override string ToString() => Text; }
