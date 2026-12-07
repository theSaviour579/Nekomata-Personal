using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nekomata.UI.ViewModels;

namespace Nekomata.UI.Windows;

// Heads-up overlay (Ctrl+Alt+H): a small always-on-top panel that keeps Guardian present over whatever the user is working
// in. Laid out in GuardianHudWindow.xaml, bound to the same home-page state. Drag to move; double-click to bring
// Nekomata forward; right-click or ✕ to hide. It doesn't take focus when it appears, only when you click in it.
public sealed partial class GuardianHudWindow : Window
{
    private readonly MainViewModel _viewModel;

    public GuardianHudWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && (FindParent<TextBox>(source) is not null || FindParent<Button>(source) is not null)) return;
            if (e.ClickCount == 2) { BringMainForward(); return; }
            try { DragMove(); } catch (InvalidOperationException) { /* button released before the drag began */ }
        };
        LocationChanged += (_, _) => viewModel.RememberHudPosition(Left, Top);
        // A position saved for the old slim strip may leave the taller panel hanging off the screen: pull it back in.
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (Left + ActualWidth > area.Right) Left = Math.Max(area.Left, area.Right - ActualWidth);
            if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        };
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => _viewModel.SetHudVisible(false);

    private void Open_Click(object sender, RoutedEventArgs e) => BringMainForward();

    private static void BringMainForward()
    {
        var main = Application.Current.MainWindow;
        if (main is null) return;
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        main.Show();
        main.Activate();
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var node = child; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
            if (node is T match) return match;
        return null;
    }
}
