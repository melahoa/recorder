using System.Drawing;
using System.Windows.Forms;
using Recorder.Core;
using Recorder.Util;

namespace Recorder.UI;

/// <summary>Notification area icon and its menu.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly RecorderApp _app;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _clip, _record, _sourceDisplay, _sourceWindow, _replay;
    private readonly System.Windows.Threading.DispatcherTimer _tooltipTimer;

    public TrayIcon(RecorderApp app)
    {
        _app = app;
        var menu = new ContextMenuStrip
        {
            Renderer = new FlatRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9f),
            Padding = new Padding(0, 4, 0, 4),
        };
        _clip = Item("Save clip", (_, _) => _app.Engine.SaveClip());
        _record = Item("Start recording", (_, _) => _app.Engine.ToggleRecording());
        _sourceDisplay = Item("Capture display", (_, _) => SetSource(CaptureSource.Display));
        _sourceWindow = Item("Capture game window", (_, _) => SetSource(CaptureSource.GameWindow));
        _replay = Item("Replay buffer", (_, _) =>
        {
            var s = _app.Engine.Settings;
            s.ReplayEnabled = !s.ReplayEnabled;
            _app.ApplyFromTray(s);
        });

        menu.Items.AddRange(new ToolStripItem[]
        {
            _clip, _record,
            new ToolStripSeparator(),
            _sourceDisplay, _sourceWindow, _replay,
            new ToolStripSeparator(),
            Item("Clips", (_, _) => _app.ShowWindow("Clips")),
            Item("Open folder", (_, _) => Shell.OpenFolder(_app.Engine.Settings.SaveFolder)),
            Item("Settings", (_, _) => _app.ShowWindow("General")),
            new ToolStripSeparator(),
            Item("Exit", (_, _) => _app.ExitApp()),
        });
        menu.Opening += (_, _) => Update();

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true, Text = "Recorder" };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) _app.ShowWindow("Clips"); };

        _tooltipTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _tooltipTimer.Tick += (_, _) => UpdateTooltip();
        _tooltipTimer.Start();
    }

    private static ToolStripMenuItem Item(string text, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text) { Padding = new Padding(0, 3, 0, 3) };
        item.Click += onClick;
        return item;
    }

    private void SetSource(CaptureSource source)
    {
        var s = _app.Engine.Settings;
        s.Source = source;
        _app.ApplyFromTray(s);
    }

    public void Update()
    {
        var s = _app.Engine.Settings;
        var st = _app.Engine.GetStatus();
        _clip.ShortcutKeyDisplayString = s.HotkeyClip;
        _clip.Enabled = s.ReplayEnabled;
        _record.Text = st.State == EngineState.Recording ? "Stop recording" : "Start recording";
        _record.ShortcutKeyDisplayString = s.HotkeyRecord;
        _sourceDisplay.Checked = s.Source == CaptureSource.Display;
        _sourceWindow.Checked = s.Source == CaptureSource.GameWindow;
        _sourceDisplay.ShortcutKeyDisplayString = s.Source == CaptureSource.GameWindow ? s.HotkeySwitchSource : "";
        _sourceWindow.ShortcutKeyDisplayString = s.Source == CaptureSource.Display ? s.HotkeySwitchSource : "";
        _replay.Checked = s.ReplayEnabled;

        var state = st.State switch
        {
            EngineState.Recording => TrayState.Recording,
            EngineState.Replay => TrayState.Replay,
            EngineState.Error => TrayState.Error,
            _ => TrayState.Off,
        };
        _icon.Icon = Icons.Tray(state, SystemInformation.SmallIconSize.Width);
        UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        var st = _app.Engine.GetStatus();
        string text = st.State switch
        {
            EngineState.Recording => $"Recorder: recording {st.RecordingElapsed:hh\\:mm\\:ss}",
            EngineState.Replay => $"Recorder: replay {MainWindow.FormatDuration(st.BufferedSeconds)}",
            EngineState.Error => "Recorder: capture error",
            _ => "Recorder: off",
        };
        if (st.Game != null) text += $" · {st.Game}";
        _icon.Text = text.Length > 120 ? text[..120] : text;
    }

    public void Balloon(string message, bool error)
    {
        _icon.ShowBalloonTip(4000, "Recorder", message, error ? ToolTipIcon.Warning : ToolTipIcon.None);
    }

    public void Dispose()
    {
        _tooltipTimer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }

    /// <summary>Flat dark menu: square edges, no gradients.</summary>
    private sealed class FlatRenderer : ToolStripProfessionalRenderer
    {
        private static readonly Color Bg = Color.FromArgb(30, 30, 34);
        private static readonly Color Hover = Color.FromArgb(46, 46, 52);
        private static readonly Color Border = Color.FromArgb(74, 74, 82);
        private static readonly Color Text = Color.FromArgb(231, 231, 234);
        private static readonly Color Muted = Color.FromArgb(120, 120, 128);

        public FlatRenderer() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            bool shortcut = e.Item is ToolStripMenuItem mi && e.Text == mi.ShortcutKeyDisplayString;
            e.TextColor = !e.Item.Enabled ? Muted : shortcut ? Muted : Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            using var pen = new Pen(Text, 1.6f);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float x = r.Left + r.Width * 0.2f, y = r.Top + r.Height * 0.5f;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(x, y), new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f), new PointF(r.Left + r.Width * 0.8f, r.Top + r.Height * 0.28f),
            });
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(50, 50, 56));
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }

        private sealed class Colors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Bg;
            public override Color MenuBorder => Border;
            public override Color MenuItemBorder => Hover;
            public override Color MenuItemSelected => Hover;
            public override Color MenuItemSelectedGradientBegin => Hover;
            public override Color MenuItemSelectedGradientEnd => Hover;
            public override Color MenuItemPressedGradientBegin => Hover;
            public override Color MenuItemPressedGradientEnd => Hover;
            public override Color ImageMarginGradientBegin => Bg;
            public override Color ImageMarginGradientMiddle => Bg;
            public override Color ImageMarginGradientEnd => Bg;
            public override Color CheckBackground => Bg;
            public override Color CheckSelectedBackground => Hover;
            public override Color CheckPressedBackground => Hover;
            public override Color SeparatorDark => Color.FromArgb(50, 50, 56);
            public override Color SeparatorLight => Color.FromArgb(50, 50, 56);
        }
    }
}
