using System.Globalization;
using System.Windows.Data;

namespace Nekomata.UI.Controls.Home;

/// <summary>Capitals for the HUD's mono labels and buttons. A parameter formats the value first (e.g. "dddd · d MMM").</summary>
public sealed class UpperCaseConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var text = parameter is string format && value is IFormattable f ? f.ToString(format, CultureInfo.GetCultureInfo("en-GB")) : value?.ToString() ?? "";
        return text.ToUpperInvariant();
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>A list position as a two-digit number from 01, for numbered HUD cards (bind to ItemsControl.AlternationIndex).</summary>
public sealed class IndexLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int index ? (index + 1).ToString("00", CultureInfo.InvariantCulture) : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>True when both bound values are the same object (a row and the selected item).</summary>
public sealed class SameItemConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0] is not null && ReferenceEquals(values[0], values[1]);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => [];
}

/// <summary>A number plus a fixed offset (a width less its margins), never below zero.</summary>
public sealed class OffsetConverter : IValueConverter
{
    public double Offset { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double d ? Math.Max(0, d + Offset) : 0d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
