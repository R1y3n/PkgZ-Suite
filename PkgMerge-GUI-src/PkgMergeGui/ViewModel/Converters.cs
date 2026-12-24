#nullable enable
using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace PkgMergeGui.ViewModel;

/// <summary>Tells the colour converters which theme is active (they cannot use DynamicResource).</summary>
public static class Palette { public static bool IsDark; }

/// <summary>
/// Turns the raw validation tags the view model keeps for its logic ("OK", "Missing", "Writable", ...)
/// into plain-language labels and a colour. The label always carries the meaning, so colour is never the only cue.
/// ConverterParameter: "text" (default) or "brush".
/// </summary>
public sealed class TagConverter : IValueConverter
{
    static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));
    static readonly IBrush OkL = B("#176030"), BadL = B("#A3231B"), IdleL = B("#5A564C");
    static readonly IBrush OkD = B("#7BD99A"), BadD = B("#FF8F85"), IdleD = B("#A29C88");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var (kind, label) = Classify(value as string ?? "");
        if ((parameter as string) == "brush")
        {
            bool d = Palette.IsDark;
            return kind switch { "ok" => d ? OkD : OkL, "bad" => d ? BadD : BadL, _ => d ? IdleD : IdleL };
        }
        return label;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => null;

    static (string kind, string label) Classify(string tag) => tag switch
    {
        "OK" or "Writable" => ("ok", "Ready"),
        "" or "—" or "Empty" => ("idle", "Not chosen yet"),
        "Missing" => ("bad", "Not found"),
        "Not an input" => ("bad", "Wrong file type"),
        "Bad file" => ("bad", "Not a valid game package"),
        "Error" => ("bad", "Can't read this file"),
        "Not writable" => ("bad", "Can't save here"),
        _ => ("bad", tag),
    };
}

/// <summary>Maps a message kind ("info" | "ok" | "warn" | "bad") to a background or edge colour.</summary>
public sealed class KindConverter : IValueConverter
{
    static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));
    static readonly IBrush InfoBg = B("#FDFCF7"), OkBg = B("#DCE9D3"), WarnBg = B("#F2E3B8"), BadBg = B("#F1D5CF");
    static readonly IBrush InfoEdge = B("#1E3A6E"), OkEdge = B("#1F6B34"), WarnEdge = B("#8A5200"), BadEdge = B("#A3231B");
    static readonly IBrush InfoBgD = B("#1B1A16"), OkBgD = B("#1F3A27"), WarnBgD = B("#43361A"), BadBgD = B("#4A2220");
    static readonly IBrush InfoEdgeD = B("#7C9EE0"), OkEdgeD = B("#7BD99A"), WarnEdgeD = B("#E8B04A"), BadEdgeD = B("#FF8F85");

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool edge = (parameter as string) == "edge", d = Palette.IsDark;
        return (value as string) switch
        {
            "ok" => edge ? (d ? OkEdgeD : OkEdge) : (d ? OkBgD : OkBg),
            "warn" => edge ? (d ? WarnEdgeD : WarnEdge) : (d ? WarnBgD : WarnBg),
            "bad" => edge ? (d ? BadEdgeD : BadEdge) : (d ? BadBgD : BadBg),
            _ => edge ? (d ? InfoEdgeD : InfoEdge) : (d ? InfoBgD : InfoBg),
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => null;
}
