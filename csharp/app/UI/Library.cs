using System.Globalization;
using System.IO;
using FaceGallery.Core;

namespace FaceGallery.UI;

public enum Kind { All, Photos, Videos }
public enum Show { All, Liked, Selected, Duplicates, Unknown, Failed }
public enum Order { Newest, Oldest, Largest, Smallest, Name }

/// <summary>The open folder: its files, people, filters and selection. The window only draws what this exposes.</summary>
public sealed class Library(Db db) : Observable
{
    static readonly CultureInfo He = new("he-IL");
    readonly ThumbLoader _loader = new(db);
    Dictionary<long, MediaItem> _items = [];
    HashSet<string> _duplicates = [];
    Dictionary<long, PersonRow> _persons = [];
    int _reload;
    /// <summary>Replacing a list makes its ComboBox write back an empty choice; that must not clear the filter.</summary>
    bool _loading;

    public string Root { get; private set; } = "";
    public List<MediaItem> Shown { get; private set; } = [];
    public List<object> Rows { get; private set; } = [];
    public List<PersonItem> People { get; private set; } = [];
    public IEnumerable<string> KnownNames => _persons.Values.Where(p => p.Name is not null).Select(p => p.Name!).Order();

    // ---- filters ----
    Kind _kind; public Kind Kind { get => _kind; set { if (Set(ref _kind, value)) Refresh(); } }
    public List<Choice<Show>> ShowChoices { get; } = [new("הכל", Show.All), new("לייקים", Show.Liked), new("מסומנים לייצוא", Show.Selected), new("קבצים כפולים", Show.Duplicates), new("עם פנים לא מזוהות", Show.Unknown), new("קבצים שלא נפתחו", Show.Failed)];
    Show _show; public Show Show { get => _show; set { if (Set(ref _show, value)) Refresh(); } }
    public List<Choice<Order>> OrderChoices { get; } = [new("מהחדש לישן", Order.Newest), new("מהישן לחדש", Order.Oldest), new("מהגדול לקטן", Order.Largest), new("מהקטן לגדול", Order.Smallest), new("לפי שם", Order.Name)];
    Order _order; public Order Order { get => _order; set { if (Set(ref _order, value)) Refresh(); } }
    public List<Choice<int>> CrowdChoices { get; } = [new("כל כמות", -1), new("בלי אנשים", 0), new("אדם אחד", 1), new("שניים", 2), new("3 ומעלה", 3)];
    int _crowd = -1; public int Crowd { get => _crowd; set { if (Set(ref _crowd, value)) Refresh(); } }
    public List<Choice<int>> QualityChoices { get; } = [new("כל איכות", 0), new("HD ומעלה", 720), new("Full HD ומעלה", 1080), new("4K ומעלה", 2160), new("רק מוקטנות", -720)];
    int _quality; public int Quality { get => _quality; set { if (Set(ref _quality, value)) Refresh(); } }
    public List<Choice<string>> ExtChoices { get; private set; } = [new("כל הסוגים", "")];
    string _ext = ""; public string Ext { get => _ext; set { if (!_loading && Set(ref _ext, value ?? "")) Refresh(); } }
    public List<Choice<string>> FolderChoices { get; private set; } = [new("כל התיקיות", "")];
    string _folder = ""; public string Folder { get => _folder; set { if (!_loading && Set(ref _folder, value ?? "")) Refresh(); } }
    DateTime? _from; public DateTime? From { get => _from; set { if (Set(ref _from, value)) Refresh(); } }
    DateTime? _to; public DateTime? To { get => _to; set { if (Set(ref _to, value)) Refresh(); } }
    string _minMb = ""; public string MinMb { get => _minMb; set { if (Set(ref _minMb, value)) Refresh(); } }
    string _maxMb = ""; public string MaxMb { get => _maxMb; set { if (Set(ref _maxMb, value)) Refresh(); } }

    public void ClearFilters()
    {
        (_kind, _show, _crowd, _quality, _ext, _folder, _from, _to, _minMb, _maxMb) = (Kind.All, Show.All, -1, 0, "", "", null, null, "", "");
        foreach (var p in People) p.IsSelected = false;
        Raise("");
        Refresh();
    }

    // ---- loading ----

    /// <summary>Reads the index again while keeping selection, filters and loaded pictures.</summary>
    public async Task ReloadAsync(string root)
    {
        int turn = ++_reload;
        bool other = root != Root;
        var (files, faces, persons) = await Task.Run(() => (db.Files(root), db.Faces(root), db.Persons()));
        if (turn != _reload) return; // a newer reload is on its way
        var old = other ? [] : _items;
        var items = new Dictionary<long, MediaItem>(files.Count);
        foreach (var f in files)
        {
            if (!old.TryGetValue(f.Id, out var m)) m = new(_loader);
            m.Update(f);
            m.Faces = [];
            m.People = [];
            items[f.Id] = m;
        }
        var counts = new Dictionary<long, HashSet<long>>();
        foreach (var f in faces)
        {
            if (!items.TryGetValue(f.FileId, out var m)) continue;
            m.Faces.Add(f);
            if (f.PersonId is not long p) continue;
            m.People.Add(p);
            if (!counts.TryGetValue(p, out var set)) counts[p] = set = [];
            set.Add(m.Id);
        }
        _items = items;
        _persons = persons.ToDictionary(p => p.Id);
        _duplicates = [.. files.Where(f => f.Hash is not null).GroupBy(f => f.Hash!).Where(g => g.Count() > 1).Select(g => g.Key)];
        Root = root;

        var chosen = People.Where(p => p.IsSelected).Select(p => p.Id).ToHashSet();
        People = [.. persons.Where(p => counts.ContainsKey(p.Id)).Select(p => new PersonItem(p, counts[p.Id].Count) { IsSelected = !other && chosen.Contains(p.Id) }).OrderByDescending(p => p.Count).ThenBy(p => p.Id)];
        ExtChoices = [new("כל הסוגים", ""), .. items.Values.GroupBy(m => m.Ext).OrderByDescending(g => g.Count()).Select(g => new Choice<string>($"{g.Key} ({g.Count()})", g.Key))];
        FolderChoices = [new("כל התיקיות", ""), .. AllFolders(items.Values, root).Select(d => new Choice<string>(Path.GetRelativePath(root, d), d))];
        if (ExtChoices.All(c => c.Value != _ext)) _ext = "";
        if (FolderChoices.All(c => c.Value != _folder)) _folder = "";
        foreach (var m in items.Values) m.RaiseAll();
        _loading = true;
        Raise("");
        _loading = false;
        Raise(nameof(Ext)); Raise(nameof(Folder));
        Refresh();
    }

    static IEnumerable<string> AllFolders(IEnumerable<MediaItem> items, string root)
    {
        var all = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var d in items.Select(m => m.Dir).Distinct())
            for (var x = d; x is not null && x.Length > root.Length && all.Add(x); x = Path.GetDirectoryName(x)) { }
        return all;
    }

    public void RetryThumbs() => _loader.RetryNotReady();

    // ---- filtering ----

    public event Action? Refreshed;

    public void Refresh()
    {
        var people = People.Where(p => p.IsSelected).Select(p => p.Id).ToArray();
        double? min = Mb(_minMb), max = Mb(_maxMb);
        var under = _folder.Length == 0 ? "" : _folder.TrimEnd('\\') + "\\";
        var q = _items.Values.Where(m =>
            (_kind == Kind.All || m.IsVideo == (_kind == Kind.Videos))
            && people.All(m.People.Contains)
            && _show switch
            {
                Show.Liked => m.Liked,
                Show.Selected => m.IsSelected,
                Show.Duplicates => m.Hash is not null && _duplicates.Contains(m.Hash),
                Show.Unknown => m.Faces.Exists(f => f.PersonId is null),
                Show.Failed => m.Status is FileStatus.Failed or FileStatus.CloudOnly,
                _ => true
            }
            && (_crowd < 0 || (_crowd == 3 ? m.Faces.Count >= 3 : m.Faces.Count == _crowd))
            && _quality switch { 0 => true, > 0 => Math.Min(m.Width, m.Height) >= _quality, _ => m.Width > 0 && Math.Min(m.Width, m.Height) < -_quality }
            && (_ext.Length == 0 || m.Ext == _ext)
            && (under.Length == 0 || m.Path.StartsWith(under, StringComparison.Ordinal))
            && (_from is null || m.Taken >= _from) && (_to is null || m.Taken < _to.Value.AddDays(1))
            && (min is null || m.SizeBytes >= min) && (max is null || m.SizeBytes <= max));
        Shown = [.. _show == Show.Duplicates ? q.OrderByDescending(m => m.SizeBytes).ThenBy(m => m.Hash).ThenBy(m => m.Path) : _order switch
        {
            Order.Newest => q.OrderByDescending(m => m.Taken).ThenBy(m => m.Path),
            Order.Oldest => q.OrderBy(m => m.Taken).ThenBy(m => m.Path),
            Order.Largest => q.OrderByDescending(m => m.SizeBytes),
            Order.Smallest => q.OrderBy(m => m.SizeBytes),
            _ => q.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
        }];
        Layout(_width);
        Raise(nameof(CountText)); Raise(nameof(AllCount)); Raise(nameof(PhotoCount)); Raise(nameof(VideoCount));
        Raise(nameof(OnePerson)); Raise(nameof(HasOnePerson)); Raise(nameof(IsFiltered)); Raise(nameof(HasPeople)); Raise(nameof(IsEmpty)); Raise(nameof(HasFiles));
        SelectionChanged();
        Refreshed?.Invoke();
    }

    static double? Mb(string s) => double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v * (1 << 20) : null;

    double _width;
    /// <summary>Cuts the filtered list into rows that fit the width, so the list control can recycle whole rows.</summary>
    public void Layout(double width)
    {
        _width = width;
        if (width < 50) return;
        int cols = Math.Max(2, (int)Math.Round(width / 190));
        double tile = Math.Floor(width / cols);
        var rows = new List<object>();
        bool months = _order is Order.Newest or Order.Oldest && _show != Show.Duplicates;
        for (int i = 0; i < Shown.Count;)
        {
            int end = Shown.Count;
            if (months)
            {
                var (y, mo) = (Shown[i].Taken.Year, Shown[i].Taken.Month);
                for (end = i; end < Shown.Count && Shown[end].Taken.Year == y && Shown[end].Taken.Month == mo; end++) { }
                rows.Add(new HeaderRow(Shown[i].Taken.ToString("MMMM yyyy", He), Files(end - i)));
            }
            for (; i < end; i += cols) rows.Add(new TileRow(Shown.GetRange(i, Math.Min(cols, end - i)), tile));
            i = end;
        }
        Columns = cols;
        Rows = rows;
        Raise(nameof(Rows));
    }
    public int Columns { get; private set; } = 1;

    static string Files(int n) => n == 1 ? "קובץ אחד" : $"{n:N0} קבצים";
    public string CountText => Files(Shown.Count);
    public string AllCount => $"הכל  {_items.Count:N0}";
    public string PhotoCount => $"תמונות  {_items.Values.Count(m => !m.IsVideo):N0}";
    public string VideoCount => $"סרטונים  {_items.Values.Count(m => m.IsVideo):N0}";
    public int FailedCount => _items.Values.Count(m => m.Status == FileStatus.Failed);
    public bool HasFiles => _items.Count > 0;
    public bool HasPeople => People.Count > 0;
    public bool IsEmpty => _items.Count > 0 && Shown.Count == 0;
    public bool IsFiltered => _items.Count != Shown.Count;
    public PersonItem? OnePerson => People.Where(p => p.IsSelected).Take(2).ToArray() is [var p] ? p : null;
    public bool HasOnePerson => OnePerson is not null;

    // ---- likes and selection ----

    public void ToggleLike(MediaItem m)
    {
        m.Liked = !m.Liked;
        var (id, liked) = (m.Id, m.Liked);
        Task.Run(() => db.SetLiked([id], liked)).ContinueWith(t => App.Log(t.Exception!.ToString()), TaskContinuationOptions.OnlyOnFaulted);
    }

    public List<MediaItem> Selected => [.. _items.Values.Where(m => m.IsSelected)];
    public bool HasSelection => _items.Values.Any(m => m.IsSelected);
    public string SelectionText { get { var s = Selected; return $"{(s.Count == 1 ? "נבחר קובץ אחד" : $"נבחרו {s.Count:N0} קבצים")}, {Format.Size(s.Sum(m => m.SizeBytes))}"; } }
    public void SelectionChanged() { Raise(nameof(HasSelection)); Raise(nameof(SelectionText)); }
    public void SelectShown() { foreach (var m in Shown) m.IsSelected = true; SelectionChanged(); }
    public void SelectLiked() { foreach (var m in _items.Values) if (m.Liked) m.IsSelected = true; SelectionChanged(); }
    public void ClearSelection() { foreach (var m in _items.Values) m.IsSelected = false; SelectionChanged(); if (_show == Show.Selected) Refresh(); }

    // ---- people ----

    public PersonRow? Person(long? id) => id is long i ? _persons.GetValueOrDefault(i) : null;
    public PersonRow? Named(string name) => _persons.Values.FirstOrDefault(p => p.Name == name.Trim());
    public string PeopleNames(MediaItem m) => string.Join("; ", m.People.Select(p => Person(p)?.Name ?? $"אדם {p}"));

    public async Task ChangeAsync(Action<Db> change) { await Task.Run(() => change(db)); await ReloadAsync(Root); }
    public Task<List<PersonItem>> MergeCandidatesAsync(long person) => Task.Run(() => db.MostSimilar(person))
        .ContinueWith(t => { var by = People.ToDictionary(p => p.Id); return t.Result.Where(by.ContainsKey).Select(i => by[i]).ToList(); }, TaskScheduler.FromCurrentSynchronizationContext());
    public Task<System.Windows.Media.ImageSource?> CropAsync(long face) => Task.Run(() => Pictures.FromBytes(db.FaceCrop(face)));
}
