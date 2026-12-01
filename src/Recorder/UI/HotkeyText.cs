using System.Windows.Input;

namespace Recorder.UI;

public static class HotkeyText
{
    public static bool TryParse(string text, out ModifierKeys mods, out Key key)
    {
        mods = ModifierKeys.None;
        key = Key.None;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": mods |= ModifierKeys.Windows; break;
                default: return false;
            }
        }
        string k = parts[^1];
        if (k.Length == 1 && char.IsDigit(k[0])) { key = Key.D0 + (k[0] - '0'); return true; }
        if (k.StartsWith("Num ", StringComparison.OrdinalIgnoreCase) && k.Length == 5 && char.IsDigit(k[4])) { key = Key.NumPad0 + (k[4] - '0'); return true; }
        return Enum.TryParse(k, true, out key) && key != Key.None;
    }

    public static string Format(ModifierKeys mods, Key key)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (key != Key.None) parts.Add(KeyName(key));
        return string.Join("+", parts);
    }

    public static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (key - Key.NumPad0),
        _ => key.ToString(),
    };

    public static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>Keys that are fine as a hotkey without a modifier (they don't type text).</summary>
    public static bool AllowedAlone(Key key) => key is >= Key.F1 and <= Key.F24
        or Key.Pause or Key.Scroll or Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown;
}
