using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Recorder.UI;

/// <summary>Off-screen window used by --smoke-ui to exercise the themed controls.</summary>
internal sealed class SmokeWindow : Window
{
    public SmokeWindow()
    {
        Width = 400;
        Height = 300;
        Left = -20000;
        Top = -20000;
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowActivated = false;
        ShowInTaskbar = false;
        Background = (Brush)FindResource("Bg");
        var panel = new StackPanel();
        panel.Children.Add(new ComboBox { Items = { "a", "b" }, SelectedIndex = 0 });
        panel.Children.Add(new Slider { Minimum = 5, Maximum = 600, Value = 60 });
        panel.Children.Add(new CheckBox { IsChecked = true });
        panel.Children.Add(new Button { Content = "Save copy", Style = (Style)FindResource("Primary") });
        panel.Children.Add(new TextBox { Text = "x" });
        panel.Children.Add(new MediaElement());
        panel.Children.Add(new Timeline());
        Content = panel;
        SourceInitialized += (_, _) => Chrome.ApplyDark(this);
    }
}
