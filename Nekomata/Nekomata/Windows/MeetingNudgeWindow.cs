using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Nekomata.UI.Windows;

// "You're due in…": a small silent card in the bottom-right corner, over whatever the user is working in. It never takes
// focus, has Join (online meetings) or Open, and Dismiss, and closes itself after a few minutes.
public sealed class MeetingNudgeWindow : Window
{
    private static readonly Color Lightning = Color.FromRgb(0x42, 0xD9, 0xFF);
    private static readonly Color Amber = Color.FromRgb(0xFF, 0xC8, 0x57);

    public MeetingNudgeWindow(string label, string headline, string detail, string hint, string? joinUrl, string? openUrl, bool late, TimeSpan lifetime)
    {
        Title = "Guardian · meeting";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 400;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var accent = late ? Amber : Lightning;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 10, Foreground = new SolidColorBrush(accent), Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(new TextBlock { Text = headline, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xEA, 0xF4, 0xFF)) });
        if (detail.Length > 0)
            panel.Children.Add(new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x8C, 0x96, 0xB0)) });
        if (hint.Length > 0)
            panel.Children.Add(new TextBlock { Text = hint, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xD6, 0xE8)) });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        void Add(string text, Action act)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
            b.Click += (_, _) => { try { act(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Meeting nudge action failed: {ex.Message}"); } Close(); };
            buttons.Children.Add(b);
        }
        if (!string.IsNullOrWhiteSpace(joinUrl)) Add("Join", () => Open(joinUrl!));
        else if (!string.IsNullOrWhiteSpace(openUrl)) Add("Open", () => Open(openUrl!));
        Add("Dismiss", () => { });
        panel.Children.Add(buttons);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x10, 0x1B, 0x2A)), CornerRadius = new CornerRadius(12), Padding = new Thickness(16),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, accent.R, accent.G, accent.B)), BorderThickness = new Thickness(1), Margin = new Thickness(12),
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

    private static void Open(string url) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
}
