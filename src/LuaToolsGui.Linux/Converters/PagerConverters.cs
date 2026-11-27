using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace LuaToolsGui.Converters;

/// <summary>
/// Renders one pager entry. The shared view model marks the gap between page ranges with the sentinel
/// 0; Avalonia has no DataTriggers to swap the content, so it becomes an ellipsis here.
/// </summary>
public sealed class PageDisplayConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int page && page == 0 ? "…" : value?.ToString();

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Fill for a pager entry: tinted when it is the page currently shown. Takes (page number, current page)
/// in that order, so the binding re-evaluates when either side changes.
/// </summary>
public sealed class PageActiveFillConverter : IMultiValueConverter
{
    private static readonly IBrush Active = new SolidColorBrush(Color.Parse("#26528BCE"));
    private static readonly IBrush Idle = Brushes.Transparent;

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Count == 2 && values[0] is int page && values[1] is int current && page == current
            ? Active
            : Idle;
}
