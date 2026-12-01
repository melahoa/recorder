using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Recorder.Audio;
using Recorder.Core;
using Recorder.Platform;
using Recorder.Util;

namespace Recorder.UI;

public partial class MainWindow : Window
{
    private readonly IAppController _app;
    private Settings _s;
    private bool _loading;
    private readonly DispatcherTimer _timer;
    private readonly ObservableCollection<GameEntry> _games = new();
    private int _logLines = -1;

    public MainWindow(IAppController app)
    {
        _app = app;
        _s = app.Engine.Settings;
        InitializeComponent();
        SourceInitialized += (_, _) => Chrome.ApplyDark(this);

        ClipsPage.Init(app);
        ClipsPage.OpenRequested += path => OpenEditor(path);
        EditorPage.Init(app);
        EditorPage.CloseRequested += () => { ShowPage("Clips"); ClipsPage.Refresh(); };

        GamesList.ItemsSource = _games;
        Populate();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        RefreshStatus();
        Closed += (_, _) => { _timer.Stop(); EditorPage.Unload(); };
    }

    // ------------------------------------------------------------------ navigation

    public void ShowPage(string name)
    {
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Content == name) { Nav.SelectedItem = item; break; }
        if (name == "Clips") ClipsPage.Refresh();
    }

    private void OpenEditor(string path)
    {
        Nav.SelectedItem = null;
        SetVisible(EditorPage);
        EditorPage.Open(path);
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Fires once during InitializeComponent (IsSelected in XAML) before the pages exist.
        if (Nav.SelectedItem is not ListBoxItem item || EditorPage == null || PageLog == null) return;
        string page = (string)item.Content;
        if (EditorPage.Visibility == Visibility.Visible) EditorPage.Unload();
        switch (page)
        {
            case "Clips": SetVisible(ClipsPage); ClipsPage.Refresh(); break;
            case "Log": SetVisible(PageLog); _logLines = -1; RefreshLog(); break;
            default:
                SetVisible(PageScroll);
                PageGeneral.Visibility = page == "General" ? Visibility.Visible : Visibility.Collapsed;
                PageVideo.Visibility = page == "Video" ? Visibility.Visible : Visibility.Collapsed;
                PageAudio.Visibility = page == "Audio" ? Visibility.Visible : Visibility.Collapsed;
                PageHotkeys.Visibility = page == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
                PageGames.Visibility = page == "Games" ? Visibility.Visible : Visibility.Collapsed;
                PageScroll.ScrollToTop();
                if (page == "Audio") FillMicDevices();
                break;
        }
    }

    private void SetVisible(UIElement page)
    {
        foreach (var p in new UIElement[] { ClipsPage, EditorPage, PageScroll, PageLog })
            p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ populate

    private static void Fill<T>(ComboBox box, IEnumerable<(string label, T value)> items, T selected)
    {
        box.Items.Clear();
        ComboBoxItem? match = null;
        foreach (var (label, value) in items)
        {
            var it = new ComboBoxItem { Content = label, Tag = value };
            box.Items.Add(it);
            if (Equals(value, selected)) match = it;
        }
        box.SelectedItem = match ?? (box.Items.Count > 0 ? box.Items[0] : null);
    }

    private static T Get<T>(ComboBox box, T fallback) => box.SelectedItem is ComboBoxItem { Tag: T v } ? v : fallback;

    private static IEnumerable<(string, int)> WithCurrent(IEnumerable<(string, int)> items, int current, Func<int, string> label)
    {
        var list = items.ToList();
        if (!list.Any(i => i.Item2 == current)) list.Add((label(current), current));
        return list.OrderBy(i => i.Item2);
    }

    private void Populate()
    {
        _loading = true;
        var s = _s;

        SourceDisplay.IsChecked = s.Source == CaptureSource.Display;
        SourceWindow.IsChecked = s.Source == CaptureSource.GameWindow;
        var displays = Displays.List();
        Fill(DisplayBox, displays.Select(d => (d.Label, d.Primary ? "" : d.DeviceName)), s.Monitor);
        CursorBox.IsChecked = s.CaptureCursor;

        ReplayBox.IsChecked = s.ReplayEnabled;
        ReplayLengthSlider.Value = s.ReplaySeconds;
        ReplayLengthText.Text = FormatDuration(s.ReplaySeconds);
        ResetAfterClipBox.IsChecked = s.ResetBufferAfterClip;
        FolderBox.Text = s.SaveFolder;
        StartupBox.IsChecked = s.StartWithWindows;
        SoundBox.IsChecked = s.ClipSound;

        var mon = displays.FirstOrDefault(d => s.Monitor.Length > 0 ? d.DeviceName == s.Monitor : d.Primary) ?? displays.FirstOrDefault();
        int nativeH = mon?.Height ?? 1080;
        var res = new List<(string, int)> { ($"Native ({mon?.Width ?? 1920}×{nativeH})", 0) };
        foreach (int h in new[] { 2160, 1440, 1080, 720 }) if (h < nativeH) res.Add(($"{h}p", h));
        Fill(ResolutionBox, res, s.OutputHeight);
        Fill(FpsBox, new[] { 30, 60, 90, 120, 144 }.Select(v => ($"{v} fps", v)), s.Fps);
        Fill(CodecBox, new[] { ("H.264", VideoCodec.H264), ("HEVC", VideoCodec.Hevc) }, s.Codec);
        Fill(EncoderBox, new[]
        {
            ("Automatic", EncoderChoice.Auto), ("NVIDIA NVENC", EncoderChoice.Nvenc), ("AMD AMF", EncoderChoice.Amf),
            ("Intel Quick Sync", EncoderChoice.Qsv), ("Software (OpenH264)", EncoderChoice.Software),
        }, s.Encoder);
        var rates = new[] { 10, 15, 20, 25, 30, 40, 50, 60, 80, 100, 120, 150, 200 };
        Fill(BitrateBox, WithCurrent(rates.Select(v => ($"{v} Mbps", v)), s.BitrateMbps, v => $"{v} Mbps"), s.BitrateMbps);
        Fill(MaxBitrateBox, WithCurrent(rates.Select(v => ($"{v} Mbps", v)), s.MaxBitrateMbps, v => $"{v} Mbps"), s.MaxBitrateMbps);

        SystemAudioBox.IsChecked = s.SystemAudioEnabled;
        AudioAll.IsChecked = s.SystemAudio == SystemAudioMode.AllApps;
        AudioGame.IsChecked = s.SystemAudio == SystemAudioMode.GameOnly;
        MicBox.IsChecked = s.MicEnabled;
        FillMicDevices();
        Fill(MicVolumeBox, WithCurrent(new[] { 25, 50, 75, 100, 125, 150, 200 }.Select(v => ($"{v}%", v)), s.MicVolume, v => $"{v}%"), s.MicVolume);
        SeparateBox.IsChecked = s.SeparateAudioTracks;
        Fill(AudioBitrateBox, WithCurrent(new[] { 128, 160, 192, 256, 320 }.Select(v => ($"{v} kbps", v)), s.AudioBitrateKbps, v => $"{v} kbps"), s.AudioBitrateKbps);

        HotkeyRecordBox.Text = KeyLabel(s.HotkeyRecord);
        HotkeyClipBox.Text = KeyLabel(s.HotkeyClip);
        HotkeySwitchBox.Text = KeyLabel(s.HotkeySwitchSource);

        _games.Clear();
        foreach (var g in s.Games) _games.Add(new GameEntry { Exe = g.Exe, Name = g.Name });
        GamesEmpty.Visibility = _games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateDerived();
        _loading = false;
    }

    private void FillMicDevices()
    {
        bool was = _loading;
        _loading = true;
        var devices = AudioDevices.ListInputs();
        Fill(MicDeviceBox, new[] { ("Default", "") }.Concat(devices.Select(d => (d.Name, d.Id))), _s.MicDevice);
        _loading = was;
    }

    private DispatcherTimer? _sliderApply;

    private void ReplayLength_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ReplayLengthText == null) return;
        int seconds = (int)Math.Round(e.NewValue / 5) * 5;
        if (Math.Abs(ReplayLengthSlider.Value - seconds) > 0.01) { ReplayLengthSlider.Value = seconds; return; }
        ReplayLengthText.Text = FormatDuration(seconds);
        if (_loading || !IsLoaded) return;
        _s.ReplaySeconds = seconds;
        UpdateDerived();
        // Apply once the slider settles rather than on every 5 s step while dragging.
        _sliderApply ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _sliderApply.Stop();
        _sliderApply.Tick -= SliderApply_Tick;
        _sliderApply.Tick += SliderApply_Tick;
        _sliderApply.Start();
    }

    private void SliderApply_Tick(object? sender, EventArgs e)
    {
        _sliderApply!.Stop();
        Collect();
        Apply();
    }

    private static string KeyLabel(string combo) => string.IsNullOrEmpty(combo) ? "None" : combo;

    private void UpdateDerived()
    {
        int tracks = !_s.SystemAudioEnabled && !_s.MicEnabled ? 0
            : _s.SystemAudioEnabled && _s.MicEnabled && _s.SeparateAudioTracks ? 3 : 1;
        double bytes = (_s.MaxBitrateMbps * 1e6 + tracks * _s.AudioBitrateKbps * 1000.0) * _s.ReplaySeconds / 8;
        ClipSizeText.Text = $"up to {FormatBytes((long)bytes)}";
    }

    public static string FormatBytes(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):F2} GB" : $"{bytes / (double)(1 << 20):F0} MB";

    // ------------------------------------------------------------------ collect and apply

    private void Any_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsLoaded) return;
        Collect();
        Apply();
    }

    private void Collect()
    {
        var s = _s.Clone();
        s.Source = SourceWindow.IsChecked == true ? CaptureSource.GameWindow : CaptureSource.Display;
        s.Monitor = Get(DisplayBox, "");
        s.CaptureCursor = CursorBox.IsChecked == true;
        s.ReplayEnabled = ReplayBox.IsChecked == true;
        s.ReplaySeconds = (int)Math.Round(ReplayLengthSlider.Value);
        s.ResetBufferAfterClip = ResetAfterClipBox.IsChecked == true;
        s.SaveFolder = FolderBox.Text.Trim();
        s.StartWithWindows = StartupBox.IsChecked == true;
        s.ClipSound = SoundBox.IsChecked == true;
        s.OutputHeight = Get(ResolutionBox, 0);
        s.Fps = Get(FpsBox, 60);
        s.Codec = Get(CodecBox, VideoCodec.H264);
        s.Encoder = Get(EncoderBox, EncoderChoice.Auto);
        s.BitrateMbps = Get(BitrateBox, s.BitrateMbps);
        s.MaxBitrateMbps = Get(MaxBitrateBox, s.MaxBitrateMbps);
        if (s.MaxBitrateMbps < s.BitrateMbps)
        {
            s.MaxBitrateMbps = s.BitrateMbps;
            _loading = true;
            foreach (ComboBoxItem it in MaxBitrateBox.Items) if (it.Tag is int v && v == s.BitrateMbps) MaxBitrateBox.SelectedItem = it;
            _loading = false;
        }
        s.SystemAudioEnabled = SystemAudioBox.IsChecked == true;
        s.SystemAudio = AudioGame.IsChecked == true ? SystemAudioMode.GameOnly : SystemAudioMode.AllApps;
        s.MicEnabled = MicBox.IsChecked == true;
        s.MicDevice = Get(MicDeviceBox, "");
        s.MicVolume = Get(MicVolumeBox, 100);
        s.SeparateAudioTracks = SeparateBox.IsChecked == true;
        s.AudioBitrateKbps = Get(AudioBitrateBox, 192);
        s.HotkeyRecord = HotkeyValue(HotkeyRecordBox);
        s.HotkeyClip = HotkeyValue(HotkeyClipBox);
        s.HotkeySwitchSource = HotkeyValue(HotkeySwitchBox);
        s.Games = _games.Where(g => g.Exe.Length > 0).Select(g => new GameEntry { Exe = g.Exe, Name = g.Name.Trim() }).ToList();
        _s = s;
    }

    private static string HotkeyValue(TextBox box) => box.Text == "None" ? "" : box.Text;

    private void Apply()
    {
        _app.Apply(_s.Clone());
        _s = _app.Engine.Settings;
        UpdateDerived();
        GamesEmpty.Visibility = _games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshStatus();
    }

    /// <summary>Called when settings change elsewhere (tray menu).</summary>
    public void ReloadSettings()
    {
        _s = _app.Engine.Settings;
        Populate();
    }

    // ------------------------------------------------------------------ output folder

    private void Folder_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (FolderBox.Text.Trim() == _s.SaveFolder) return;
        Any_Changed(sender, e);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Save clips to", InitialDirectory = Directory.Exists(_s.SaveFolder) ? _s.SaveFolder : "" };
        if (dlg.ShowDialog(this) == true)
        {
            FolderBox.Text = dlg.FolderName;
            Any_Changed(sender, e);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(_s.SaveFolder);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Shell.OpenFolder(Log.Directory);

    // ------------------------------------------------------------------ hotkeys

    private void Hotkey_GotFocus(object sender, KeyboardFocusChangedEventArgs e) => _app.SuspendHotkeys(true);

    private void Hotkey_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _app.SuspendHotkeys(false);
        var box = (TextBox)sender;
        if (box.Text.EndsWith("+")) box.Text = KeyLabel(box.Tag switch { "Record" => _s.HotkeyRecord, "Clip" => _s.HotkeyClip, _ => _s.HotkeySwitchSource });
    }

    private void Hotkey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var box = (TextBox)sender;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.Escape) { Keyboard.ClearFocus(); FocusManager.SetFocusedElement(this, null); return; }
        if (key is Key.Back or Key.Delete) { box.Text = "None"; Any_Changed(sender, e); return; }
        if (key == Key.Tab) { e.Handled = false; return; }
        if (HotkeyText.IsModifier(key)) { box.Text = HotkeyText.Format(mods, Key.None) + "+"; return; }
        if (mods == ModifierKeys.None && !HotkeyText.AllowedAlone(key)) return;
        box.Text = HotkeyText.Format(mods, key);
        Any_Changed(sender, e);
    }

    // ------------------------------------------------------------------ games

    private void AddCurrent_Click(object sender, RoutedEventArgs e)
    {
        var g = _app.Engine.Games.Current;
        if (g == null || _games.Any(x => string.Equals(x.Exe, g.Exe, StringComparison.OrdinalIgnoreCase))) return;
        _games.Add(new GameEntry { Exe = g.Exe, Name = g.Name });
        Collect();
        Apply();
    }

    private void AddExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Programs (*.exe)|*.exe", Title = "Add game" };
        if (dlg.ShowDialog(this) != true) return;
        string exe = Path.GetFileName(dlg.FileName);
        if (_games.Any(x => string.Equals(x.Exe, exe, StringComparison.OrdinalIgnoreCase))) return;
        string name;
        try { name = FileVersionInfo.GetVersionInfo(dlg.FileName).ProductName?.Trim() ?? ""; } catch { name = ""; }
        if (name.Length == 0) name = Path.GetFileNameWithoutExtension(exe);
        _games.Add(new GameEntry { Exe = exe, Name = name });
        Collect();
        Apply();
    }

    private void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is GameEntry g) _games.Remove(g);
        Collect();
        Apply();
    }

    private void GameName_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        Collect();
        if (_s.Games.Select(g => g.Name).SequenceEqual(_app.Engine.Settings.Games.Select(g => g.Name))) return;
        Apply();
    }

    // ------------------------------------------------------------------ status

    private void RefreshStatus()
    {
        var st = _app.Engine.GetStatus();
        string left = st.State switch
        {
            EngineState.Off => "OFF",
            EngineState.Error => "CAPTURE ERROR",
            _ => string.Join("   ", new[]
            {
                st.State == EngineState.Recording ? "RECORDING" : "REPLAY",
                $"{st.Resolution} @ {st.Fps}",
                EncoderLabel(st.Encoder),
                _s.ReplayEnabled ? $"{FormatDuration(st.BufferedSeconds)} buffered · {FormatBytes(st.BufferedBytes)}" : "",
            }.Where(x => x.Length > 0)),
        };
        StatusLeft.Text = left;
        StatusLeft.Foreground = st.State == EngineState.Error ? (System.Windows.Media.Brush)FindResource("Danger") : (System.Windows.Media.Brush)FindResource("TextSecondary");

        if (st.State == EngineState.Recording)
        {
            StatusRight.Text = "REC " + st.RecordingElapsed.ToString(@"hh\:mm\:ss");
            StatusRight.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        }
        else if (st.State == EngineState.Error)
        {
            StatusRight.Text = st.LastError ?? "";
            StatusRight.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
        }
        else
        {
            StatusRight.Text = st.Game ?? "";
            StatusRight.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondary");
        }

        EncoderInUse.Text = st.Encoder.Length > 0 ? $"{EncoderLabel(st.Encoder)}  ({st.Encoder})" : "—";
        VideoPending.Visibility = _app.Engine.RestartPending ? Visibility.Visible : Visibility.Collapsed;

        var errors = _app.HotkeyErrors;
        HotkeyRecordError.Text = errors.GetValueOrDefault("Record") ?? "";
        HotkeyClipError.Text = errors.GetValueOrDefault("Clip") ?? "";
        HotkeySwitchError.Text = errors.GetValueOrDefault("Switch") ?? "";

        var game = _app.Engine.Games.Current;
        CurrentGameText.Text = game != null ? $"{game.Name}  ·  {game.Exe}" : "None";
        AddCurrentButton.Visibility = game != null && !_games.Any(x => string.Equals(x.Exe, game.Exe, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible : Visibility.Collapsed;

        if (PageLog.Visibility == Visibility.Visible) RefreshLog();
    }

    private void RefreshLog()
    {
        var lines = Log.GetTail();
        if (lines.Length == _logLines && lines.Length < 500) return;
        _logLines = lines.Length;
        bool atEnd = LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 4;
        LogBox.Text = string.Join(Environment.NewLine, lines);
        if (atEnd) LogBox.ScrollToEnd();
    }

    public static string EncoderLabel(string name) => name switch
    {
        "h264_nvenc" => "NVENC H.264",
        "hevc_nvenc" => "NVENC HEVC",
        "h264_amf" => "AMF H.264",
        "hevc_amf" => "AMF HEVC",
        "h264_qsv" => "Quick Sync H.264",
        "hevc_qsv" => "Quick Sync HEVC",
        "libopenh264" => "OpenH264",
        _ => name,
    };

    public static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }
}
