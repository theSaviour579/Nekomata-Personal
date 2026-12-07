using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Nekomata.UI.Windows;

// A small card in the bottom-right corner that never takes focus: a label, a headline, a few lines and some buttons.
// Used for Guardian's decision cards. Closes itself after its lifetime.
public sealed class GuardianCardWindow : Window
{
    public GuardianCardWindow(string label, string headline, IEnumerable<(string Caption, string Text)> lines,
        IEnumerable<(string Text, Action Act)> buttons, TimeSpan lifetime, Color? accent = null)
    {
        Title = "Guardian";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 430;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var colour = accent ?? Color.FromRgb(0x9C, 0x85, 0xFF);
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 10, Foreground = new SolidColorBrush(colour), Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(new TextBlock { Text = headline, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xEA, 0xF4, 0xFF)) });
        foreach (var (caption, text) in lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)))
        {
            var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 6, 0, 0) };
            if (caption.Length > 0) block.Inlines.Add(new System.Windows.Documents.Run(caption + " ") { Foreground = new SolidColorBrush(Color.FromRgb(0x8C, 0x96, 0xB0)) });
            block.Inlines.Add(new System.Windows.Documents.Run(text) { Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xD6, 0xE8)) });
            panel.Children.Add(block);
        }
        var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (text, act) in buttons)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(12, 6, 12, 6) };
            b.Click += (_, _) => { Close(); try { act(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Card action failed: {ex.Message}"); } };
            row.Children.Add(b);
        }
        panel.Children.Add(row);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x10, 0x1B, 0x2A)), CornerRadius = new CornerRadius(12), Padding = new Thickness(16),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, colour.R, colour.G, colour.B)), BorderThickness = new Thickness(1), Margin = new Thickness(12),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 0, Opacity = 0.6, Color = Colors.Black },
            Child = panel
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 8;
            Top = area.Bottom - ActualHeight - 8;
        };
        var expiry = new System.Windows.Threading.DispatcherTimer { Interval = lifetime };
        expiry.Tick += (_, _) => { expiry.Stop(); Close(); };
        expiry.Start();
    }
}
