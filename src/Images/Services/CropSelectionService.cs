using System.Globalization;
using Images.Localization;

namespace Images.Services;

public sealed record CropAspectPreset(
    string Id,
    string Label,
    string Description,
    int WidthRatio,
    int HeightRatio)
{
    public bool IsFree => WidthRatio <= 0 || HeightRatio <= 0;
    public double Ratio => IsFree ? 0 : WidthRatio / (double)HeightRatio;
}

/// <summary>One number field of a crop or pixel selection.</summary>
public enum RegionField
{
    Left,
    Top,
    Width,
    Height,
}

public static class CropSelectionService
{
    public const string FreeAspectPresetId = "free";
    public const string CustomAspectPresetId = "custom";

    // Built on each read so the labels follow a language picked in Settings; the records compare by value.
    public static CropAspectPreset FreeAspectPreset => new(
        FreeAspectPresetId,
        Strings.Get("MainUiFree"),
        Strings.CropFreeHelp,
        0,
        0);

    public static CropAspectPreset CustomAspectPreset => new(
        CustomAspectPresetId,
        Strings.CropCustomLabel,
        Strings.CropCustomHelp,
        0,
        0);

    public static IReadOnlyList<CropAspectPreset> AspectPresets =>
    [
        FreeAspectPreset,
        new("square", "1:1", Strings.CropSquareHelp, 1, 1),
        new("3x2", "3:2", Strings.CropPhotoPrintHelp, 3, 2),
        new("4x3", "4:3", Strings.CropStandardCameraHelp, 4, 3),
        new("16x9", "16:9", Strings.CropWideScreenHelp, 16, 9),
        CustomAspectPreset
    ];

    public static CropAspectPreset? FindAspectPreset(string? id)
        => AspectPresets.FirstOrDefault(preset => preset.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static PixelSelection? CreateSelection(
        PixelCoordinate anchor,
        PixelCoordinate current,
        CropAspectPreset aspect,
        int pixelWidth,
        int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;

        if (aspect.IsFree)
            return Normalize(PixelInspectorService.CalculateSelection(anchor, current), pixelWidth, pixelHeight);

        var xDirection = current.X >= anchor.X ? 1 : -1;
        var yDirection = current.Y >= anchor.Y ? 1 : -1;
        var dragWidth = Math.Abs(current.X - anchor.X) + 1;
        var dragHeight = Math.Abs(current.Y - anchor.Y) + 1;
        var maxWidth = xDirection > 0 ? pixelWidth - anchor.X : anchor.X + 1;
        var maxHeight = yDirection > 0 ? pixelHeight - anchor.Y : anchor.Y + 1;

        var (width, height) = FitAspectInsideDrag(dragWidth, dragHeight, maxWidth, maxHeight, aspect.Ratio);
        var endX = anchor.X + (width - 1) * xDirection;
        var endY = anchor.Y + (height - 1) * yDirection;
        return Normalize(PixelInspectorService.CalculateSelection(anchor, new PixelCoordinate(endX, endY)), pixelWidth, pixelHeight);
    }

    public static PixelSelection? Normalize(PixelSelection? selection, int pixelWidth, int pixelHeight)
    {
        if (selection is not { } value ||
            value.Width <= 0 ||
            value.Height <= 0 ||
            pixelWidth <= 0 ||
            pixelHeight <= 0)
        {
            return null;
        }

        var left = Math.Clamp(value.X, 0, pixelWidth - 1);
        var top = Math.Clamp(value.Y, 0, pixelHeight - 1);
        var right = Math.Clamp(value.X + value.Width - 1, 0, pixelWidth - 1);
        var bottom = Math.Clamp(value.Y + value.Height - 1, 0, pixelHeight - 1);

        if (right < left || bottom < top)
            return null;

        return new PixelSelection(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>
    /// Changes one edge or size of a region typed into a number field, so a crop or selection
    /// can be made without dragging. Moving keeps the size and stops at the picture's edge;
    /// resizing stops at the edge too. With a fixed aspect the other side follows.
    /// </summary>
    public static PixelSelection? WithField(
        PixelSelection? current,
        RegionField field,
        int value,
        int pixelWidth,
        int pixelHeight,
        double ratio)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;

        var region = Normalize(current, pixelWidth, pixelHeight) ?? Largest(ratio, pixelWidth, pixelHeight)!.Value;
        region = field switch
        {
            RegionField.Left => region with { X = Math.Clamp(value, 0, pixelWidth - region.Width) },
            RegionField.Top => region with { Y = Math.Clamp(value, 0, pixelHeight - region.Height) },
            RegionField.Width => region with { Width = Math.Clamp(value, 1, pixelWidth - region.X) },
            _ => region with { Height = Math.Clamp(value, 1, pixelHeight - region.Y) },
        };

        if (ratio > 0 && field is RegionField.Width or RegionField.Height)
        {
            var maxWidth = pixelWidth - region.X;
            var maxHeight = pixelHeight - region.Y;
            var (width, height) = field == RegionField.Width
                ? FitAspectInsideDrag(region.Width, int.MaxValue / 2, maxWidth, maxHeight, ratio)
                : FitAspectInsideDrag(int.MaxValue / 2, region.Height, maxWidth, maxHeight, ratio);
            region = region with { Width = width, Height = height };
        }

        return Normalize(region, pixelWidth, pixelHeight);
    }

    /// <summary>The biggest region at the aspect, centered; the whole picture when the aspect is free.</summary>
    public static PixelSelection? Largest(double ratio, int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;
        if (ratio <= 0)
            return new PixelSelection(0, 0, pixelWidth, pixelHeight);

        var (width, height) = FitAspectInsideDrag(pixelWidth, pixelHeight, pixelWidth, pixelHeight, ratio);
        return new PixelSelection((pixelWidth - width) / 2, (pixelHeight - height) / 2, width, height);
    }

    public static IReadOnlyDictionary<string, string> ToEditParameters(PixelSelection selection)
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x"] = selection.X.ToString(CultureInfo.InvariantCulture),
            ["y"] = selection.Y.ToString(CultureInfo.InvariantCulture),
            ["width"] = selection.Width.ToString(CultureInfo.InvariantCulture),
            ["height"] = selection.Height.ToString(CultureInfo.InvariantCulture)
        };

    private static (int Width, int Height) FitAspectInsideDrag(
        int dragWidth,
        int dragHeight,
        int maxWidth,
        int maxHeight,
        double ratio)
    {
        if (ratio <= 0 || maxWidth <= 0 || maxHeight <= 0)
            return (0, 0);

        var width = Math.Max(1, dragWidth);
        var height = Math.Max(1, dragHeight);
        if (width / (double)height > ratio)
            width = Math.Max(1, (int)Math.Round(height * ratio, MidpointRounding.AwayFromZero));
        else
            height = Math.Max(1, (int)Math.Round(width / ratio, MidpointRounding.AwayFromZero));

        for (var i = 0; i < 4; i++)
        {
            if (width > maxWidth)
            {
                width = maxWidth;
                height = Math.Max(1, (int)Math.Round(width / ratio, MidpointRounding.AwayFromZero));
            }

            if (height > maxHeight)
            {
                height = maxHeight;
                width = Math.Max(1, (int)Math.Round(height * ratio, MidpointRounding.AwayFromZero));
            }

            width = Math.Clamp(width, 1, maxWidth);
            height = Math.Clamp(height, 1, maxHeight);
        }

        return (width, height);
    }
}
