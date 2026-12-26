using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Images.Services;

namespace Images.ViewModels;

/// <summary>
/// Overrides the built-in BooleanToVisibilityConverter with an "Inverse" parameter.
/// Registered in Themes/DarkTheme.xaml under the key "BoolToVis" so every view
/// can reference it as {StaticResource BoolToVis} without a per-view declaration.
/// </summary>
public sealed class BooleanToVisibilityConverter : IValueConverter
{
    public static readonly BooleanToVisibilityConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value switch
        {
            bool x => x,
            int n => n != 0,
            string s => !string.IsNullOrEmpty(s),
            var x when ReferenceEquals(x, DependencyProperty.UnsetValue) => false,
            null => false,
            _ => true
        };
        var inverse = parameter is string p && p.Equals("Inverse", StringComparison.OrdinalIgnoreCase);
        return (b ^ inverse) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PathToFileNameConverter : IValueConverter
{
    public static readonly PathToFileNameConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrEmpty(s) ? Path.GetFileName(s) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PathToParentConverter : IValueConverter
{
    public static readonly PathToParentConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || string.IsNullOrWhiteSpace(s)) return "";
        var parent = Directory.GetParent(s)?.FullName;
        return string.IsNullOrWhiteSpace(parent) ? s : parent;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DropAcceptedIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? "\uE8B7" : "\uE783";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Formats the bound value with the format string in ConverterParameter. Binding.StringFormat only
/// applies when the target property is a string, so a ToolTip (typed object) needs this instead.
/// </summary>
public sealed class FormatConverter : IValueConverter
{
    public static FormatConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => parameter is string format ? string.Format(culture, format, value) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DirectorySortModeMatchesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DirectorySortMode current)
            return false;

        return DirectorySortModeInfo.TryParseCommandParameter(parameter, out var expected) &&
               current == expected;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
