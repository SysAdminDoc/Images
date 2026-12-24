using System.Globalization;
using System.Reflection;
using System.Windows;

namespace Images.Localization;

/// <summary>
/// I-03: right-to-left chrome for RTL UI cultures and the mirrored pseudo-locale
/// (<c>qps-plocm</c>). Windows mirror (context menus and tooltips follow their owner);
/// picture surfaces (<see cref="Controls.ZoomPanImage"/>, the editing overlays, every
/// <see cref="System.Windows.Controls.Image"/> through the implicit style in App.xaml, and the
/// motion-photo player) pin themselves to LeftToRight so photos and the marks drawn over them
/// are never flipped.
/// </summary>
public static class LayoutDirection
{
    public const string MirroredPseudoLocale = "qps-plocm";

    /// <summary>Environment override for the UI language, checked before the saved setting.</summary>
    public const string LocaleOverrideVariable = "IMAGES_LOCALE";

    public static bool IsRightToLeft(CultureInfo? culture)
        => culture is not null &&
           (culture.TextInfo.IsRightToLeft ||
            string.Equals(culture.Name, MirroredPseudoLocale, StringComparison.OrdinalIgnoreCase));

    public static FlowDirection For(CultureInfo? culture)
        => IsRightToLeft(culture) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    /// <summary>
    /// Adds an implicit style per window type in <paramref name="assembly"/> that sets
    /// RightToLeft. A style value, unlike an overridden metadata default, is stored on the
    /// window and so flows down to everything inside it. Window types that already have an
    /// implicit style in <paramref name="resources"/> are left alone.
    /// </summary>
    public static int MirrorChrome(ResourceDictionary resources, Assembly assembly)
    {
        var count = 0;
        foreach (var type in LoadableTypes(assembly))
        {
            if (type.IsAbstract || !typeof(Window).IsAssignableFrom(type) || resources.Contains(type))
                continue;

            var style = new Style(type);
            style.Setters.Add(new Setter(FrameworkElement.FlowDirectionProperty, FlowDirection.RightToLeft));
            resources[type] = style;
            count++;
        }
        return count;
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            // Optional dependencies (a missing native codec wrapper) leave holes; keep the rest.
            return ex.Types.OfType<Type>();
        }
    }
}
