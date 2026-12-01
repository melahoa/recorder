using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Recorder.Media;
using Recorder.Util;

namespace Recorder.UI;

public sealed class ClipItem : INotifyPropertyChanged
{
    public string Path { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Title { get; init; } = "";
    public string Meta { get; init; } = "";
    public DateTime Modified { get; init; }
    public long Bytes { get; init; }

    private BitmapSource? _thumbnail;
    public BitmapSource? Thumbnail { get => _thumbnail; set { _thumbnail = value; Raise(); } }

    private string _durationText = "";
    public string DurationText { get => _durationText; set { _durationText = value; Raise(); } }

    internal int Visible;        // tiles currently showing this item
    internal bool Loading;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class ClipsView : UserControl
{
    private const double TileWidth = 258 + 12;
    private IAppController _app = null!;
    private List<ClipItem> _shown = new();
    private List<ClipItem> _all = new();
    private bool _loadingFilter;
    private int _refreshToken;
    private int _columns;

    public event Action<string>? OpenRequested;

    public ClipsView()
    {
        InitializeComponent();
    }

    public void Init(IAppController app) => _app = app;

    public void OnClipSaved(string path)
    {
        if (IsVisible) Refresh();
    }

    public void Refresh()
    {
        if (_app == null) return;
        int token = ++_refreshToken;
        string root = _app.Engine.Settings.SaveFolder;
        string? selected = (GameFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        Task.Run(() => Scan(root)).ContinueWith(t =>
        {
            if (token != _refreshToken) return;
            _all = t.IsCompletedSuccessfully ? t.Result : new List<ClipItem>();
            _loadingFilter = true;
            GameFilter.Items.Clear();
            GameFilter.Items.Add(new ComboBoxItem { Content = "All games", Tag = "" });
            foreach (var g in _all.GroupBy(c => c.Folder).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                GameFilter.Items.Add(new ComboBoxItem { Content = $"{g.Key}  ({g.Count()})", Tag = g.Key });
            GameFilter.SelectedItem = GameFilter.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (selected ?? "")) ?? GameFilter.Items[0];
            _loadingFilter = false;
            ApplyFilter();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static List<ClipItem> Scan(string root)
    {
        var list = new List<ClipItem>();
        if (!Directory.Exists(root)) return list;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.mp4", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateDirectories(root).SelectMany(d =>
                {
                    try { return Directory.EnumerateFiles(d, "*.mp4", SearchOption.TopDirectoryOnly).ToList(); }
                    catch { return new List<string>(); }
                }));
        }
        catch { return list; }

        foreach (var f in files)
        {
            if (!f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var fi = new FileInfo(f);
                string folder = string.Equals(fi.DirectoryName?.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "Other" : fi.Directory!.Name;
                list.Add(new ClipItem
                {
                    Path = f,
                    Folder = folder,
                    Title = Path.GetFileNameWithoutExtension(f),
                    Modified = fi.LastWriteTime,
                    Bytes = fi.Length,
                    Meta = $"{MainWindow.FormatBytes(fi.Length)}  ·  {fi.LastWriteTime:MMM d, HH:mm}",
                });
            }
            catch { }
        }
        return list.OrderByDescending(c => c.Modified).ToList();
    }

    private void ApplyFilter()
    {
        string tag = (GameFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _shown = tag.Length == 0 ? _all : _all.Where(c => c.Folder == tag).ToList();
        BuildRows(force: true);
        UpdateSummary();
        string hotkey = _app.Engine.Settings.HotkeyClip;
        Empty.Text = _all.Count == 0
            ? (hotkey.Length > 0 ? $"No clips yet. Press {hotkey} to save one." : "No clips yet.")
            : "";
        Empty.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSummary() =>
        Summary.Text = _shown.Count == 0 ? "" : $"{_shown.Count} clip{(_shown.Count == 1 ? "" : "s")}  ·  {MainWindow.FormatBytes(_shown.Sum(c => c.Bytes))}";

    private void Rows_SizeChanged(object sender, SizeChangedEventArgs e) => BuildRows(force: false);

    /// <summary>Group clips into rows that fit the current width.</summary>
    private void BuildRows(bool force)
    {
        double width = Rows.ActualWidth - 28 - 16 - 10;
        int cols = Math.Max(1, (int)((width + 12) / TileWidth));
        if (!force && cols == _columns) return;
        _columns = cols;
        var rows = new List<List<ClipItem>>();
        for (int i = 0; i < _shown.Count; i += cols) rows.Add(_shown.GetRange(i, Math.Min(cols, _shown.Count - i)));
        Rows.ItemsSource = rows;
    }

    // Thumbnails are loaded when a tile scrolls into view and released when it leaves, so memory
    // stays flat no matter how many clips there are. The disk cache makes reloading cheap.
    private async void Tile_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipItem item) return;
        item.Visible++;
        if (item.Thumbnail != null || item.Loading) return;
        item.Loading = true;
        try
        {
            var (img, dur) = await Thumbnails.GetAsync(item.Path, () => item.Visible > 0);
            if (item.Visible > 0) item.Thumbnail = img;
            if (dur > 0) item.DurationText = MainWindow.FormatDuration(dur);
        }
        finally { item.Loading = false; }
    }

    private void Tile_Unloaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ClipItem item) return;
        item.Visible = Math.Max(0, item.Visible - 1);
        if (item.Visible == 0) item.Thumbnail = null;
    }

    private void GameFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingFilter) ApplyFilter();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        string root = _app.Engine.Settings.SaveFolder;
        string tag = (GameFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        Shell.OpenFolder(tag.Length > 0 && tag != "Other" ? Path.Combine(root, tag) : root);
    }

    private static ClipItem? ItemOf(object sender) => sender switch
    {
        FrameworkElement { Tag: ClipItem c } => c,
        MenuItem m when m.Parent is ContextMenu { PlacementTarget: FrameworkElement { Tag: ClipItem c2 } } => c2,
        _ => null,
    };

    private void Tile_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemOf(sender) is { } c) OpenRequested?.Invoke(c.Path);
    }

    private void MenuEdit_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } c) OpenRequested?.Invoke(c.Path); }
    private void MenuPlay_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } c) Shell.OpenFile(c.Path); }
    private void MenuReveal_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } c) Shell.RevealFile(c.Path); }

    private void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } c) return;
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Delete clip", "Move this clip to the Recycle Bin?", Path.GetFileName(c.Path), "Delete")) return;
        try
        {
            Shell.Recycle(c.Path);
            Log.Info($"Moved to Recycle Bin: {c.Path}");
            _all.Remove(c);
            if (!ReferenceEquals(_shown, _all)) _shown.Remove(c);
            BuildRows(force: true);
            UpdateSummary();
        }
        catch (Exception ex) { _app.Notify("Couldn't delete the clip: " + ex.Message, true); }
    }
}
