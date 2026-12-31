using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Recorder.Media;
using Recorder.Output;
using Recorder.Util;

namespace Recorder.UI;

public partial class EditorView : UserControl
{
    private static readonly Geometry PlayGeometry = Geometry.Parse("M0,0 L10,6 L0,12 Z");
    private static readonly Geometry PauseGeometry = Geometry.Parse("M0,0 H3.5 V12 H0 Z M6.5,0 H10 V12 H6.5 Z");

    private IAppController _app = null!;
    private string? _path;
    private MediaInfo? _info;
    private double _frame = 1 / 60.0;
    private bool _playing;
    private bool _opened;
    private bool _stopAtOut = true;
    private readonly DispatcherTimer _tick;
    private CancellationTokenSource? _exportCts;

    public event Action? CloseRequested;

    public EditorView()
    {
        InitializeComponent();
        _tick = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _tick.Tick += (_, _) => OnTick();
        // Clicking the bar seeks and keeps playing. Past the end marker, playback runs on to the
        // end of the file instead of stopping at the marker.
        TimelineBar.Scrubbed += t =>
        {
            SeekTo(t);
            _stopAtOut = t < TimelineBar.Out - _frame;
        };
        TimelineBar.HandleDragged += t => { if (_playing) Pause(); SeekTo(t); };
        TimelineBar.RangeChanged += UpdateRangeText;
        Crop.CropChanged += UpdateRangeText;
    }

    public void Init(IAppController app) => _app = app;

    // ------------------------------------------------------------------ open / close

    public void Open(string path)
    {
        Unload();
        _path = path;
        _opened = false;
        FileName.Text = Path.GetFileNameWithoutExtension(path);
        FileMeta.Text = "";
        PreviewError.Visibility = Visibility.Collapsed;
        ExportStatus.Text = "";
        CropOff.IsChecked = true;
        ModeLossless.IsChecked = true;
        TimelineBar.Reset(0);
        try
        {
            _info = ClipExporter.Probe(path);
            _frame = 1 / Math.Max(1, _info.Fps);
            TimelineBar.FrameDuration = _frame;
            FileMeta.Text = $"{_info.Width}×{_info.Height}  ·  {_info.Fps:0.##} fps  ·  {_info.VideoCodec.ToUpperInvariant()}  ·  {MainWindow.FormatBytes(_info.Bytes)}";
            Crop.Configure(_info.Width, _info.Height);
        }
        catch (Exception ex)
        {
            _info = null;
            ShowPreviewError("This file can't be read: " + ex.Message);
            return;
        }
        Player.Source = new Uri(path);
        Player.Pause();      // opens the media and shows the first frame
        _tick.Start();
        Dispatcher.BeginInvoke(() => Focus(), DispatcherPriority.Input);
    }

    public void Unload()
    {
        _tick.Stop();
        _playing = false;
        PlayIcon.Data = PlayGeometry;
        try { Player.Stop(); Player.Close(); } catch { }
        Player.Source = null;
        _opened = false;
    }

    private void ShowPreviewError(string text)
    {
        PreviewError.Text = text;
        PreviewError.Visibility = Visibility.Visible;
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        _opened = true;
        double dur = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : _info?.Duration ?? 0;
        if (_info != null && _info.Duration > 0) dur = _info.Duration;
        TimelineBar.Reset(dur);
        UpdateVideoRect();
        SeekTo(0);
        UpdateRangeText();
    }

    private void Player_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        Log.Warn($"Preview failed: {e.ErrorException?.Message}");
        bool hevc = _info?.VideoCodec == "hevc";
        ShowPreviewError(hevc ? "Preview needs the HEVC Video Extensions from the Microsoft Store.\nTrim and crop still work." : "Preview unavailable: " + e.ErrorException?.Message);
        if (_info != null) { TimelineBar.Reset(_info.Duration); UpdateVideoRect(); UpdateRangeText(); }
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e) => Pause();

    private void VideoHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateVideoRect();

    private void UpdateVideoRect()
    {
        if (_info == null) return;
        double w = VideoHost.ActualWidth, h = VideoHost.ActualHeight;
        double scale = Math.Min(w / _info.Width, h / _info.Height);
        double vw = _info.Width * scale, vh = _info.Height * scale;
        Crop.VideoRect = new Rect((w - vw) / 2, (h - vh) / 2, vw, vh);
        Crop.InvalidateVisual();
    }

    // ------------------------------------------------------------------ playback

    private double Now => _opened ? Player.Position.TotalSeconds : TimelineBar.Position;

    private void OnTick()
    {
        if (!_playing || TimelineBar.IsDragging) return;
        double t = Now;
        if (_stopAtOut && t >= TimelineBar.Out - _frame / 2)
        {
            Pause();
            SeekTo(Math.Max(TimelineBar.In, TimelineBar.Out - _frame));
            return;
        }
        TimelineBar.SetPosition(t);
        UpdateTimeText(t);
    }

    private void Play()
    {
        if (!_opened) return;
        double t = Now;
        if (t < TimelineBar.In || t >= TimelineBar.Out - _frame * 1.5) SeekTo(TimelineBar.In);
        _stopAtOut = true;
        Player.Play();
        _playing = true;
        PlayIcon.Data = PauseGeometry;
    }

    private void Pause()
    {
        if (_opened) Player.Pause();
        _playing = false;
        PlayIcon.Data = PlayGeometry;
    }

    private void SeekTo(double t)
    {
        t = Math.Clamp(Snap(t), 0, Math.Max(0, TimelineBar.Duration - _frame));
        if (_opened) Player.Position = TimeSpan.FromSeconds(t);
        TimelineBar.SetPosition(t);
        UpdateTimeText(t);
    }

    private double Snap(double t) => Math.Round(t / _frame) * _frame;

    private void Step(int frames)
    {
        Pause();
        SeekTo(TimelineBar.Position + frames * _frame);
    }

    private void UpdateTimeText(double t) => TimeText.Text = $"{Fmt(t)} / {Fmt(TimelineBar.Duration)}";

    private void UpdateRangeText()
    {
        double len = TimelineBar.Out - TimelineBar.In;
        string text = $"Start {Fmt(TimelineBar.In)}   End {Fmt(TimelineBar.Out)}   Length {len.ToString("0.000", CultureInfo.InvariantCulture)} s";
        if (Crop.Active) text += $"   Crop {Crop.Crop.W}×{Crop.Crop.H}";
        RangeText.Text = text;
    }

    private static string Fmt(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss\.fff") : $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    // ------------------------------------------------------------------ input

    private void OnAnyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not TextBox) Focus();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_info == null) return;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        int big = (int)Math.Round(1 / _frame);
        switch (e.Key)
        {
            case Key.Space: if (_playing) Pause(); else Play(); break;
            case Key.Left: Step(shift ? -big : -1); break;
            case Key.Right: Step(shift ? big : 1); break;
            case Key.I: SetIn(); break;
            case Key.O: SetOut(); break;
            case Key.Home: Pause(); SeekTo(TimelineBar.In); break;
            case Key.End: Pause(); SeekTo(TimelineBar.Out - _frame); break;
            default: return;
        }
        e.Handled = true;
    }

    private void SetIn() => TimelineBar.SetIn(Snap(TimelineBar.Position));
    private void SetOut() => TimelineBar.SetOut(Snap(TimelineBar.Position) + _frame);   // keep the frame on screen

    private void Play_Click(object sender, RoutedEventArgs e) { if (_playing) Pause(); else Play(); }
    private void StepBack_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void StepForward_Click(object sender, RoutedEventArgs e) => Step(1);
    private void SetIn_Click(object sender, RoutedEventArgs e) => SetIn();
    private void SetOut_Click(object sender, RoutedEventArgs e) => SetOut();

    private void CropMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _info == null) return;
        var tag = (sender as FrameworkElement)?.Tag as string;
        if (tag == null) Crop.SetMode(false, null);
        else Crop.SetMode(true, tag == "free" ? null : double.Parse(tag, CultureInfo.InvariantCulture));
        Crop.IsHitTestVisible = Crop.Active;
        // Windows' own player ignores a header crop on HEVC and shows the full frame, so suggest
        // re-encoding there. Lossless can still be picked.
        if (Crop.Active && _info.VideoCodec == "hevc") ModeReencode.IsChecked = true;
        UpdateVideoRect();
    }

    private void Mode_Checked(object sender, RoutedEventArgs e) { }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Unload();
        CloseRequested?.Invoke();
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (_path != null) Shell.RevealFile(_path);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_path == null) return;
        string path = _path;
        if (_playing) Pause();
        if (!ConfirmDialog.Ask(Window.GetWindow(this), "Delete clip", "Move this clip to the Recycle Bin?", Path.GetFileName(path), "Delete")) return;
        Unload();
        try
        {
            Shell.Recycle(path);
            Log.Info($"Moved to Recycle Bin: {path}");
            CloseRequested?.Invoke();
        }
        catch (Exception ex)
        {
            _app.Notify("Couldn't delete the clip: " + ex.Message, true);
            Open(path);
        }
    }

    // ------------------------------------------------------------------ export

    private void SaveCopy_Click(object sender, RoutedEventArgs e) => Export(replace: false);
    private void Replace_Click(object sender, RoutedEventArgs e) => Export(replace: true);
    private void Cancel_Click(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private async void Export(bool replace)
    {
        if (_path == null || _info == null || _exportCts != null) return;
        double start = TimelineBar.In, end = TimelineBar.Out;
        bool trimmed = start > _frame / 2 || end < TimelineBar.Duration - _frame / 2;
        if (end >= TimelineBar.Duration - _frame / 2) end = TimelineBar.Duration + 1;   // keep everything to the end
        CropRect? crop = Crop.Active && !Crop.Crop.IsFull(_info.Width, _info.Height) ? Crop.Crop : null;
        bool reencode = ModeReencode.IsChecked == true;
        if (!trimmed && crop == null && !reencode)
        {
            ExportStatus.Text = "Nothing to change";
            return;
        }

        string source = _path;
        string dir = Path.GetDirectoryName(source)!;
        string stem = Path.GetFileNameWithoutExtension(source);
        string output = replace ? Path.Combine(dir, stem + ".edit.mp4") : OutputPaths.UniqueSibling(Path.Combine(dir, stem + " (edit).mp4"));

        Pause();
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;
        SetBusy(true);
        ExportStatus.Text = "Saving 0%";
        var sw = Stopwatch.StartNew();
        var opts = new ExportOptions(source, output, start, end, crop, reencode);
        var progress = new Progress<double>(p => ExportStatus.Text = $"Saving {p * 100:0}%");
        IProgress<double> report = progress;
        try
        {
            await Task.Run(() => ClipExporter.Export(opts, p => report.Report(p), ct), ct);
            if (replace)
            {
                Unload();
                Shell.Recycle(source);
                File.Move(output, source);
                output = source;
            }
            Log.Info($"Exported {output} ({(reencode ? "re-encoded" : "lossless")}, {sw.ElapsedMilliseconds} ms)");
            ExportStatus.Text = replace ? $"Saved  ·  original moved to Recycle Bin" : $"Saved {Path.GetFileName(output)}";
            if (replace) Open(source);
        }
        catch (OperationCanceledException)
        {
            ExportStatus.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            Log.Error("Export failed", ex);
            ExportStatus.Text = "Export failed: " + ex.Message;
            try { if (replace && File.Exists(output)) File.Delete(output); } catch { }
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        SaveButton.IsEnabled = !busy;
        ReplaceButton.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
