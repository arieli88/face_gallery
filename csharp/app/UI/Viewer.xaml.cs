using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FaceGallery.Core;

namespace FaceGallery.UI;

/// <summary>One photo or video on the whole window, with the people in it beside it.</summary>
public partial class Viewer : UserControl
{
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(200) };
    Library _lib = null!;
    Action<string, string?, Action?> _notice = null!;
    List<MediaItem> _list = [];
    MediaItem? _item;
    int _turn;
    bool _playing, _moving;
    TimeSpan? _startAt;

    public event Action<MediaItem?>? Closed;
    public static readonly DependencyProperty NamesProperty = DependencyProperty.Register(nameof(Names), typeof(List<string>), typeof(Viewer));
    public List<string> Names { get => (List<string>)GetValue(NamesProperty); set => SetValue(NamesProperty, value); }

    public Viewer()
    {
        InitializeComponent();
        _clock.Tick += (_, _) => ShowTime();
    }

    public void Attach(Library lib, Action<string, string?, Action?> notice)
    {
        _lib = lib;
        _notice = notice;
        // A finished scan or a rename may change who is in the open file.
        lib.Refreshed += () => { if (IsVisible) _ = ShowFacesAsync(); };
    }

    public void Open(MediaItem m)
    {
        _list = _lib.Shown; // a snapshot: un-liking while browsing likes must not make the list jump
        Visibility = Visibility.Visible;
        Focusable = true;
        Focus();
        _ = ShowAsync(m);
    }

    void Close()
    {
        _turn++;
        StopVideo();
        Photo.Source = null;
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(_item);
    }

    async Task ShowAsync(MediaItem m)
    {
        int turn = ++_turn;
        StopVideo();
        _item = m;
        DataContext = m;
        Message.Text = m.Problem;
        int i = _list.IndexOf(m);
        Position.Text = $"{i + 1:N0} מתוך {_list.Count:N0}";
        PrevButton.IsEnabled = i > 0;
        NextButton.IsEnabled = i < _list.Count - 1;
        NameText.Text = m.Name;
        DirText.Text = m.Dir;
        InfoText.Text = string.Join("\n", new[] { m.SizeText, m.ResolutionText, m.Taken.ToString("d.M.yyyy, HH:mm"), m.IsVideo ? m.DurationText : "" }.Where(s => s != ""));
        Controls.Visibility = Video.Visibility = m.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        Photo.Visibility = m.IsVideo ? Visibility.Collapsed : Visibility.Visible;
        Photo.Source = m.IsVideo ? null : m.Thumb; // something to look at until the full picture is ready
        var faces = ShowFacesAsync();
        if (m.Status == FileStatus.CloudOnly) { Controls.Visibility = Visibility.Collapsed; }
        else if (m.IsVideo)
        {
            Video.Source = new Uri(m.Path);
            Play();
        }
        else
        {
            try
            {
                var img = await Task.Run(async () => Pictures.FromPixels((await Imaging.LoadAsync(m.Path, 2560)).Pixels));
                if (turn == _turn) { Photo.Source = img; Message.Text = ""; }
            }
            catch (Exception e)
            {
                App.Log($"view {m.Path}: {e.Message}");
                if (turn == _turn) Message.Text = File.Exists(m.Path) ? "Windows לא הצליח לפתוח את התמונה הזאת." : "הקובץ כבר לא נמצא במקום הזה. סרוק שוב את התיקייה.";
            }
        }
        await faces;
    }

    async Task ShowFacesAsync()
    {
        if (_item is not { } m) return;
        int turn = _turn;
        var list = new List<FaceItem>();
        foreach (var f in m.Faces.OrderBy(f => f.TsMs ?? 0).ThenByDescending(f => f.X)) list.Add(new(f, _lib.Person(f.PersonId), await _lib.CropAsync(f.Id)));
        if (turn != _turn) return;
        Names = [.. _lib.KnownNames];
        FaceList.ItemsSource = list;
        FacesTitle.Text = list.Count == 0 ? (m.Status == FileStatus.Pending ? "הקובץ עוד לא נסרק" : "לא נמצאו כאן פנים") : "מי כאן?";
    }

    public bool HandleKey(Key key)
    {
        if (_item is not { } m) return false;
        switch (key)
        {
            case Key.Escape: Close(); return true;
            case Key.Left: Step(1); return true;
            case Key.Right: Step(-1); return true;
            case Key.L: _lib.ToggleLike(m); return true;
            case Key.Space when Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase: ToggleSelect(); return true;
            default: return false;
        }
    }

    void Step(int by) { int i = _list.IndexOf(_item!) + by; if (i >= 0 && i < _list.Count) _ = ShowAsync(_list[i]); }
    void ToggleSelect() { _item!.IsSelected = !_item.IsSelected; _lib.SelectionChanged(); }

    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Next_Click(object s, RoutedEventArgs e) => Step(1);
    void Prev_Click(object s, RoutedEventArgs e) => Step(-1);
    void Like_Click(object s, RoutedEventArgs e) => _lib.ToggleLike(_item!);
    void Select_Click(object s, RoutedEventArgs e) => ToggleSelect();
    void Reveal_Click(object s, RoutedEventArgs e) => MainWindow.Reveal(_item!.Path);
    void OpenOutside_Click(object s, RoutedEventArgs e)
    {
        StopPlaying();
        try { Process.Start(new ProcessStartInfo(_item!.Path) { UseShellExecute = true }); }
        catch (Exception x) when (x is System.ComponentModel.Win32Exception or FileNotFoundException) { _notice($"אין ב־Windows תוכנה שפותחת את הקובץ הזה: {x.Message}", null, null); }
    }

    // ---- faces ----

    static FaceItem Face(object s) => (FaceItem)((FrameworkElement)s).DataContext;
    async void FaceName_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await SaveFaceAsync(Face(s), ((ComboBox)s).Text); Focus(); } }
    async void FaceName_Picked(object? s, EventArgs e) { if (s is ComboBox { SelectedItem: string name } c && name != Face(c).Name) await SaveFaceAsync(Face(c), name); }
    async void FaceSave_Click(object s, RoutedEventArgs e)
    {
        var panel = (StackPanel)((FrameworkElement)((FrameworkElement)s).Parent).Parent;
        await SaveFaceAsync(Face(s), panel.Children.OfType<ComboBox>().Single().Text);
        Focus();
    }
    /// <summary>A face that belongs to a group names the whole group; a lone face is put under that name.</summary>
    Task SaveFaceAsync(FaceItem f, string name) =>
        f.Person is { } p ? MainWindow.RenameAsync(_lib, p.Id, name) : _lib.ChangeAsync(d => d.AssignByName(f.Row.Id, name));
    async void FaceReject_Click(object s, RoutedEventArgs e) { var id = Face(s).Row.Id; await _lib.ChangeAsync(d => d.Reject([id])); Focus(); }
    void FaceTime_Click(object s, RoutedEventArgs e)
    {
        var t = TimeSpan.FromMilliseconds(Face(s).Row.TsMs!.Value);
        if (Video.NaturalDuration.HasTimeSpan) { Video.Position = t; Play(); } else _startAt = t;
    }

    // ---- video ----

    void Play() { Video.Play(); _playing = true; PlayButton.Content = "השהה"; _clock.Start(); }
    void StopPlaying() { if (!_playing) return; Video.Pause(); _playing = false; PlayButton.Content = "נגן"; _clock.Stop(); }
    void StopVideo() { _clock.Stop(); _playing = false; _startAt = null; Video.Stop(); Video.Close(); Video.Source = null; }
    void Play_Click(object s, RoutedEventArgs e) { if (_playing) StopPlaying(); else Play(); }
    void Video_Click(object s, MouseButtonEventArgs e) { if (_playing) StopPlaying(); else Play(); }
    void Video_Opened(object s, RoutedEventArgs e)
    {
        Message.Text = "";
        Seek.Maximum = Video.NaturalDuration.HasTimeSpan ? Video.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (_startAt is { } t) { Video.Position = t; _startAt = null; }
        ShowTime();
    }
    void Video_Ended(object s, RoutedEventArgs e) { StopPlaying(); Video.Position = TimeSpan.Zero; ShowTime(); }
    void Video_Failed(object? s, ExceptionRoutedEventArgs e)
    {
        App.Log($"play {_item?.Path}: {e.ErrorException.Message}");
        _clock.Stop();
        Controls.Visibility = Visibility.Collapsed;
        Message.Text = "הנגן הפנימי לא תומך בפורמט הזה. לחץ על ״פתח בתוכנה של Windows״.";
    }
    void ShowTime()
    {
        _moving = true;
        Seek.Value = Video.Position.TotalSeconds;
        _moving = false;
        TimeText.Text = $"{Format.Duration((long)Video.Position.TotalMilliseconds)} / {Format.Duration((long)(Seek.Maximum * 1000))}";
    }
    void Seek_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!_moving) Video.Position = TimeSpan.FromSeconds(e.NewValue); }
}
