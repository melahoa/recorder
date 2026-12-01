using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Recorder.UI;

/// <summary>Small themed confirmation dialog. Escape or Cancel declines.</summary>
public sealed class ConfirmDialog : Window
{
    private ConfirmDialog(string title, string message, string detail, string confirmText)
    {
        Title = title;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)FindResource("Bg");
        Foreground = (Brush)FindResource("Text");
        FontFamily = (FontFamily)FindResource("UiFont");
        FontSize = 13;
        UseLayoutRounding = true;
        SourceInitialized += (_, _) => Chrome.ApplyDark(this);

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20), MinWidth = 360, MaxWidth = 520 };
        root.Children.Add(new TextBlock { Text = message, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (detail.Length > 0)
            root.Children.Add(new TextBlock
            {
                Text = detail,
                Style = (Style)FindResource("Mono"),
                Margin = new Thickness(0, 8, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };
        var confirm = new Button { Content = confirmText, Style = (Style)FindResource("DangerButton"), MinWidth = 84, Margin = new Thickness(8, 0, 0, 0) };
        confirm.Click += (_, _) => { DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => cancel.Focus();
    }

    public static bool Ask(Window? owner, string title, string message, string detail, string confirmText)
    {
        var dlg = new ConfirmDialog(title, message, detail, confirmText);
        if (owner != null && owner.IsVisible) dlg.Owner = owner;
        return dlg.ShowDialog() == true;
    }
}
