using System.Windows.Input;
using System.Windows.Interop;
using Recorder.Platform;

namespace Recorder.UI;

/// <summary>System-wide hotkeys via RegisterHotKey. No keyboard hooks: works while a game has
/// focus and isn't the kind of input interception anti-cheat looks for.</summary>
public sealed class HotkeyManager : IDisposable
{
    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _actions = new();
    private readonly List<(int id, uint mods, uint vk)> _registered = new();
    private int _nextId = 1;
    private bool _suspended;

    public HotkeyManager()
    {
        _source = new HwndSource(new HwndSourceParameters("RecorderHotkeys") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _source.AddHook(WndProc);
    }

    /// <summary>Registers the given hotkeys, replacing previous ones. Returns an error per name that failed.</summary>
    public Dictionary<string, string?> Register(Dictionary<string, (string combo, Action action)> keys)
    {
        UnregisterAll();
        _actions.Clear();
        var result = new Dictionary<string, string?>();
        foreach (var (name, (combo, action)) in keys)
        {
            result[name] = null;
            if (string.IsNullOrWhiteSpace(combo)) continue;
            if (!HotkeyText.TryParse(combo, out var mods, out var key)) { result[name] = "Not a valid key"; continue; }
            uint m = Native.MOD_NOREPEAT;
            if (mods.HasFlag(ModifierKeys.Alt)) m |= Native.MOD_ALT;
            if (mods.HasFlag(ModifierKeys.Control)) m |= Native.MOD_CONTROL;
            if (mods.HasFlag(ModifierKeys.Shift)) m |= Native.MOD_SHIFT;
            if (mods.HasFlag(ModifierKeys.Windows)) m |= Native.MOD_WIN;
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            int id = _nextId++;
            if (!Native.RegisterHotKey(_source.Handle, id, m, vk))
            {
                result[name] = "In use by another app";
                continue;
            }
            _registered.Add((id, m, vk));
            _actions[id] = action;
        }
        return result;
    }

    /// <summary>Temporarily release the keys so a hotkey field can capture them.</summary>
    public void Suspend(bool suspend)
    {
        if (suspend == _suspended) return;
        _suspended = suspend;
        foreach (var (id, mods, vk) in _registered)
        {
            if (suspend) Native.UnregisterHotKey(_source.Handle, id);
            else Native.RegisterHotKey(_source.Handle, id, mods, vk);
        }
    }

    private void UnregisterAll()
    {
        foreach (var (id, _, _) in _registered) Native.UnregisterHotKey(_source.Handle, id);
        _registered.Clear();
        _suspended = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && _actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            try { action(); }
            catch (Exception ex) { Util.Log.Error("Hotkey action failed", ex); }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.Dispose();
    }
}
