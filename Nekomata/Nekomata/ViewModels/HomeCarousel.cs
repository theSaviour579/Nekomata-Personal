using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Nekomata.UI.ViewModels;

/// <summary>One dot under a home carousel: wider and coloured for the item showing.</summary>
public sealed record HomeCarouselDot(double Width, Brush Fill, ICommand Pick, string Label);

/// <summary>
/// Shows one item of a home list at a time (Needs you, Slipping), with previous/next, "01 / 04" and a row of dots.
/// Follows the list as it changes and keeps the position in range. The item's colour comes from its Dot brush.
/// </summary>
public sealed partial class HomeCarousel : ObservableObject
{
    private static readonly Brush Idle = Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0x2B, 0x55)));
    private readonly IList<object> _source;
    private int _index;

    public HomeCarousel(INotifyCollectionChanged source)
    {
        _source = ((System.Collections.IEnumerable)source).Cast<object>().ToList();
        source.CollectionChanged += (s, _) =>
        {
            _source.Clear();
            foreach (var item in (System.Collections.IEnumerable)s!) _source.Add(item);
            if (_index >= _source.Count) _index = Math.Max(0, _source.Count - 1);
            Update();
        };
        Update();
    }

    [ObservableProperty] private object? current;
    [ObservableProperty] private string position = "";
    [ObservableProperty] private string currentNumber = "";
    [ObservableProperty] private bool hasMany;
    [ObservableProperty] private bool isEmpty = true;
    public ObservableCollection<HomeCarouselDot> Dots { get; } = [];

    [RelayCommand] private void Previous() { if (_source.Count > 1) { _index = (_index + _source.Count - 1) % _source.Count; Update(); } }
    [RelayCommand] private void Next() { if (_source.Count > 1) { _index = (_index + 1) % _source.Count; Update(); } }

    private void Update()
    {
        Current = _source.Count == 0 ? null : _source[_index];
        Position = _source.Count == 0 ? "" : $"{_index + 1:00} / {_source.Count:00}";
        CurrentNumber = _source.Count == 0 ? "" : $"{_index + 1:00}";
        HasMany = _source.Count > 1;
        IsEmpty = _source.Count == 0;
        Dots.Clear();
        if (_source.Count < 2) return;
        for (var i = 0; i < _source.Count; i++)
        {
            var at = i;
            var tone = _source[i].GetType().GetProperty("Dot")?.GetValue(_source[i]) as Brush ?? Idle;
            Dots.Add(new HomeCarouselDot(i == _index ? 28 : 14, i == _index ? tone : Idle, new RelayCommand(() => { _index = at; Update(); }), $"Item {i + 1}"));
        }
    }

    private static Brush Freeze(Brush brush) { brush.Freeze(); return brush; }
}
