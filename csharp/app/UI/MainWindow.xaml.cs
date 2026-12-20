using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FaceGallery.Core;
using Microsoft.Win32;

namespace FaceGallery.UI;

public partial class MainWindow : Window
{
    static readonly string LastFolder = Path.Combine(App.DataDir, "last-folder.txt");
    readonly Db _db;
    readonly Library _lib;
    readonly DispatcherTimer _scanTick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    FaceEngine? _engine;
    Scanner? _scanner;
    CancellationTokenSource? _scan, _export;
    Task _scanTask = Task.CompletedTask;
    volatile ScanProgress? _progress;
    int _ticks;
    MediaItem? _current;
    Action? _noticeAction;

    public MainWindow(Db db)
    {
        _db = db;
        _lib = new(db);
        InitializeComponent();
        DataContext = _lib;
        Viewer.Attach(_lib, ShowNotice);
        Viewer.Closed += m => { SetCurrent(m, true); Gallery.Focus(); };
        _lib.Refreshed += () =>
        {
            Welcome.Visibility = _lib.HasFiles ? Visibility.Collapsed : Visibility.Visible;
            (_lib.Kind switch { Kind.Photos => KindPhotos, Kind.Videos => KindVideos, _ => KindAll }).IsChecked = true;
            if (_current is not null && !_lib.Shown.Contains(_current)) SetCurrent(null);
        };
        _scanTick.Tick += (_, _) => ShowProgress();
        Loaded += async (_, _) =>
        {
            if (!File.Exists(LastFolder)) return;
            PathBox.Text = File.ReadAllText(LastFolder);
            await _lib.ReloadAsync(PathBox.Text);
        };
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_scan is null && _export is null) return;
        // Let running work finish its current file and save before the process ends.
        e.Cancel = true;
        IsEnabled = false;
        _scan?.Cancel();
        _export?.Cancel();
        while (_scan is not null || _export is not null) await Task.Delay(50);
        Close();
    }

    // ---- scanning ----

    async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "בחר תיקייה עם תמונות וסרטונים" };
        if (Directory.Exists(PathBox.Text)) d.InitialDirectory = PathBox.Text;
        if (d.ShowDialog(this) != true) return;
        PathBox.Text = d.FolderName;
        await ScanAsync();
    }
    async void Scan_Click(object sender, RoutedEventArgs e) => await ScanAsync();
    async void PathBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await ScanAsync(); }

    async Task ScanAsync()
    {
        if (_scan is not null) return;
        var typed = PathBox.Text.Trim().Trim('"');
        if (typed.Length == 0 || !Directory.Exists(typed)) { ShowNotice("התיקייה לא נמצאה. בדוק את הנתיב או לחץ על ״בחר תיקייה״."); return; }
        using var cts = _scan = new();
        Busy(true);
        try
        {
            var root = await Task.Run(() => Scanner.Canonical(typed));
            PathBox.Text = root;
            File.WriteAllText(LastFolder, root);
            _engine ??= await Task.Run(() => FaceEngine.Create(Path.Combine(AppContext.BaseDirectory, "models"), App.Log));
            _scanner = new Scanner(_db, _engine, App.Log);
            _scanner.Updated += () => Dispatcher.InvokeAsync(() => _lib.ReloadAsync(root));
            await _scanner.ScanAsync(root, new Direct<ScanProgress>(p => _progress = p), cts.Token);
            await _lib.ReloadAsync(root);
            int bad = _lib.FailedCount;
            if (!_lib.HasFiles) { WelcomeText.Text = "בתיקייה הזאת אין תמונות או סרטונים. בחר תיקייה אחרת."; }
            else if (_engine.Name != "insightface") ShowNotice($"הסריקה הסתיימה עם מנוע הגיבוי ({_engine.DisplayName}), שפחות מדויק.");
            else if (bad > 0) ShowNotice($"הסריקה הסתיימה. {bad} קבצים לא נפתחו.", "הצג אותם", () => _lib.Show = UI.Show.Failed);
        }
        catch (OperationCanceledException) { await _lib.ReloadAsync(PathBox.Text); }
        catch (Exception x) { App.Log(x.ToString()); ShowNotice($"הסריקה נעצרה: {x.Message}"); }
        finally { _scan = null; _scanner = null; Busy(false); }
    }

    /// <summary>Unlike Progress&lt;T&gt;, does not post to the UI per file; the window polls the latest value instead.</summary>
    sealed class Direct<T>(Action<T> to) : IProgress<T> { public void Report(T value) => to(value); }

    void Busy(bool on)
    {
        _progress = null;
        ProgressPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ScanButton.IsEnabled = BrowseButton.IsEnabled = PathBox.IsEnabled = !on;
        PauseButton.Content = "השהה";
        StopButton.IsEnabled = PauseButton.IsEnabled = true;
        if (on) { ShowProgress(); _scanTick.Start(); } else _scanTick.Stop();
    }

    void ShowProgress()
    {
        if (++_ticks % 6 == 0) _lib.RetryThumbs();
        var p = _progress;
        ProgressBar.IsIndeterminate = p is null || p.Total == 0;
        if (p is null || p.Total == 0) { ProgressText.Text = p?.Phase ?? "מכין את הסריקה"; return; }
        ProgressBar.Maximum = p.Total;
        ProgressBar.Value = p.Done;
        var text = $"{p.Phase}: {p.Done:N0} מתוך {p.Total:N0} ({100.0 * p.Done / p.Total:0}%)";
        if (_scanner?.Gate.IsPaused == true) text += ", מושהה";
        else if (p.Eta is { } eta && p.Done < p.Total) text += eta.TotalMinutes < 1 ? ", נותרה פחות מדקה" : eta.TotalMinutes < 90 ? $", נותרו בערך {Math.Round(eta.TotalMinutes):0} דקות" : $", נותרו בערך {eta.TotalHours:0.#} שעות";
        ProgressText.Text = text;
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_scanner?.Gate is not { } g) return;
        if (g.IsPaused) g.Resume(); else g.Pause();
        PauseButton.Content = g.IsPaused ? "המשך" : "השהה";
    }
    void Stop_Click(object sender, RoutedEventArgs e) { StopButton.IsEnabled = PauseButton.IsEnabled = false; _scan?.Cancel(); }

    // ---- filters and tiles ----

    void Kind_Click(object sender, RoutedEventArgs e) => _lib.Kind = Enum.Parse<Kind>((string)((RadioButton)sender).Tag);
    void ClearFilters_Click(object sender, RoutedEventArgs e) => _lib.ClearFilters();
    void Person_Click(object sender, RoutedEventArgs e) => _lib.Refresh();
    void Gallery_SizeChanged(object sender, SizeChangedEventArgs e) { if (e.WidthChanged) _lib.Layout(Gallery.ActualWidth - 26); }
    void SelectShown_Click(object sender, RoutedEventArgs e) => _lib.SelectShown();
    void SelectLiked_Click(object sender, RoutedEventArgs e) => _lib.SelectLiked();
    void ClearSelection_Click(object sender, RoutedEventArgs e) => _lib.ClearSelection();

    static MediaItem Item(object sender) => (MediaItem)((FrameworkElement)sender).DataContext;
    void Tile_Open(object sender, RoutedEventArgs e) => Viewer.Open(Item(sender));
    void Tile_Like(object sender, RoutedEventArgs e) => _lib.ToggleLike(Item(sender));
    void Tile_Select(object sender, RoutedEventArgs e) => ToggleSelect(Item(sender));
    void ToggleSelect(MediaItem m) { m.IsSelected = !m.IsSelected; _lib.SelectionChanged(); }

    void People_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Find<ScrollViewer>((DependencyObject)sender) is { } s) { s.ScrollToHorizontalOffset(s.HorizontalOffset - e.Delta); e.Handled = true; }
    }
    static T? Find<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if ((c as T ?? Find<T>(c)) is { } hit) return hit;
        }
        return null;
    }

    // ---- keyboard ----

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem or DatePicker or Calendar or CalendarDayButton || Keyboard.Modifiers != ModifierKeys.None) return;
        if (Viewer.IsVisible) { e.Handled = Viewer.HandleKey(e.Key); return; }
        // On a focused button, Space and Enter belong to that button.
        if (e.Key is Key.Space or Key.Enter && Keyboard.FocusedElement is ButtonBase) return;
        e.Handled = e.Key switch
        {
            Key.Right => Move(-1), Key.Left => Move(1), Key.Up => Move(-_lib.Columns), Key.Down => Move(_lib.Columns),
            Key.L => WithCurrent(_lib.ToggleLike), Key.Space => WithCurrent(ToggleSelect), Key.Enter => WithCurrent(Viewer.Open),
            _ => false
        };
    }
    bool WithCurrent(Action<MediaItem> act) { if (_current is null) return false; act(_current); return true; }
    bool Move(int by)
    {
        if (_lib.Shown.Count == 0) return false;
        int i = _current is null ? 0 : Math.Clamp(_lib.Shown.IndexOf(_current) + by, 0, _lib.Shown.Count - 1);
        SetCurrent(_lib.Shown[i], true);
        return true;
    }
    void SetCurrent(MediaItem? m, bool scroll = false)
    {
        if (_current is not null) _current.IsCurrent = false;
        _current = m;
        if (m is null) return;
        m.IsCurrent = true;
        if (scroll && _lib.Rows.Find(r => r is TileRow t && t.Items.Contains(m)) is { } row) Gallery.ScrollIntoView(row);
    }

    // ---- people ----

    void Person_Rename(object sender, MouseButtonEventArgs e)
    {
        var p = (PersonItem)((FrameworkElement)sender).DataContext;
        foreach (var x in _lib.People) x.IsSelected = x == p;
        _lib.Refresh();
        Dispatcher.InvokeAsync(() => { NameBox.Focus(); NameBox.SelectAll(); }, DispatcherPriority.Input);
    }
    async void NameBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await SaveNameAsync(); }
    async void SaveName_Click(object sender, RoutedEventArgs e) => await SaveNameAsync();
    async Task SaveNameAsync()
    {
        if (_lib.OnePerson is not { } p) return;
        await RenameAsync(_lib, p.Id, NameBox.Text);
        Gallery.Focus();
    }

    /// <summary>Names a person; a name that is already taken means the two groups are probably one person.</summary>
    public static async Task RenameAsync(Library lib, long person, string name)
    {
        if (lib.Named(name) is { } same && same.Id != person)
        {
            var answer = MessageBox.Show($"כבר יש אדם בשם {same.Name}. למזג את שתי הקבוצות לאדם אחד?", "גלריית פנים", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
            if (answer == MessageBoxResult.Yes) await lib.ChangeAsync(d => d.Merge(person, same.Id));
            return;
        }
        await lib.ChangeAsync(d => d.Rename(person, name));
    }

    async void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (_lib.OnePerson is not { } me) return;
        var button = (Button)sender;
        var others = await _lib.MergeCandidatesAsync(me.Id);
        if (others.Count == 0) { ShowNotice("אין עדיין אדם נוסף למזג איתו."); return; }
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom, MaxHeight = 420, FlowDirection = FlowDirection.RightToLeft };
        menu.Items.Add(new MenuItem { Header = "הדומים ביותר ראשונים", IsEnabled = false });
        foreach (var o in others.Take(40))
        {
            var item = new MenuItem { Header = o.ToString(), Icon = new Image { Source = o.Cover, Width = 32, Height = 32, FlowDirection = FlowDirection.LeftToRight } };
            // Keep the named one, so the name people already know survives.
            item.Click += async (_, _) =>
            {
                var (from, into) = me.HasName && !o.HasName ? (o.Id, me.Id) : (me.Id, o.Id);
                await _lib.ChangeAsync(d => d.Merge(from, into));
                foreach (var x in _lib.People) x.IsSelected = x.Id == into;
                _lib.Refresh();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    async void RemoveFromPerson_Click(object sender, RoutedEventArgs e)
    {
        if (_lib.OnePerson is not { } p) return;
        var faces = _lib.Selected.SelectMany(m => m.Faces).Where(f => f.PersonId == p.Id).Select(f => f.Id).ToList();
        _lib.ClearSelection();
        await _lib.ChangeAsync(d => d.Reject(faces));
        ShowNotice(faces.Count == 1 ? "הפנים הוסרו מהאדם הזה." : $"{faces.Count} פנים הוסרו מהאדם הזה.");
    }

    // ---- export ----

    async void Export_Click(object sender, RoutedEventArgs e)
    {
        var items = _lib.Selected.OrderBy(m => m.Path, StringComparer.Ordinal).Select(m => new ExportItem(m.Path, m.SizeBytes, m.Liked, _lib.PeopleNames(m))).ToList();
        var cloud = _lib.Selected.Count(m => m.Status == FileStatus.CloudOnly);
        if (cloud > 0 && MessageBox.Show($"{cloud} מהקבצים נמצאים רק בענן, והייצוא יוריד אותם מהאינטרנט. להמשיך?", "גלריית פנים", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign) != MessageBoxResult.Yes) return;
        var d = new SaveFileDialog { Title = "היכן לשמור את ה־ZIP", Filter = "ZIP|*.zip", FileName = $"{_lib.OnePerson?.Name ?? "תמונות נבחרות"}.zip", OverwritePrompt = false, AddExtension = true };
        if (d.ShowDialog(this) != true) return;
        var (root, tree, report) = (_lib.Root, KeepTree.IsChecked == true, WithReport.IsChecked == true);
        using var cts = _export = new();
        ExportOptions.Visibility = Visibility.Collapsed;
        ExportBusy.Visibility = Visibility.Visible;
        double latest = 0;
        var tick = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => ExportProgress.Value = Volatile.Read(ref latest), Dispatcher);
        try
        {
            var (zip, skipped) = await Task.Run(() => ZipExporter.Export(d.FileName, root, items, tree, report, new Direct<double>(v => Volatile.Write(ref latest, v)), cts.Token));
            foreach (var s in skipped) App.Log($"export skipped {s}");
            var text = $"נוצר {Path.GetFileName(zip)} עם {items.Count - skipped.Count:N0} קבצים." + (skipped.Count > 0 ? $" {skipped.Count} קבצים לא נקראו ודולגו." : "");
            ShowNotice(text, "הצג בתיקייה", () => Reveal(zip));
        }
        catch (OperationCanceledException) { ShowNotice("הייצוא בוטל ולא נשאר קובץ חלקי."); }
        catch (Exception x) { App.Log(x.ToString()); ShowNotice($"ה־ZIP לא נוצר: {x.Message}"); }
        finally
        {
            tick.Stop();
            _export = null;
            ExportProgress.Value = 0;
            ExportOptions.Visibility = Visibility.Visible;
            ExportBusy.Visibility = Visibility.Collapsed;
        }
    }
    void CancelExport_Click(object sender, RoutedEventArgs e) => _export?.Cancel();

    public static void Reveal(string file) => Process.Start("explorer.exe", $"/select,\"{file}\"");

    // ---- notices ----

    void ShowNotice(string text, string? action = null, Action? act = null)
    {
        NoticeText.Text = text;
        _noticeAction = act;
        NoticeAction.Content = action;
        NoticeAction.Visibility = act is null ? Visibility.Collapsed : Visibility.Visible;
        Notice.Visibility = Visibility.Visible;
    }
    void NoticeAction_Click(object sender, RoutedEventArgs e) { Notice.Visibility = Visibility.Collapsed; _noticeAction?.Invoke(); }
    void NoticeClose_Click(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;
}
