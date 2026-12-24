#nullable enable
using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace PkgMergeGui.ViewModel;

/// <summary>Inverts a boolean value for XAML bindings.</summary>
public sealed class BoolNegConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b) return !b;
        return value;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b) return !b;
        return value;
    }
}
