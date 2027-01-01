using System.Globalization;
using Images.Localization;

namespace Images.Services;

public enum ResizeDimensionMode
{
    Percent,
    Pixels,
    LongEdge,
    ShortEdge,
}

public sealed record ResizeDimensionModeOption(
    ResizeDimensionMode Mode,
    string Label,
    string Description)
{
    public override string ToString() => Label;
}

public sealed record ResizeFilterPreset(
    string Id,
    string Label,
    string Description)
{
    public override string ToString() => Label;
}

public sealed record ResizePlanRequest(
    int SourceWidth,
    int SourceHeight,
    ResizeDimensionMode Mode,
    double Percent,
    int Width,
    int Height,
    int Edge,
    bool AspectLocked,
    ResizeFilterPreset Filter);

public sealed record ResizePlan(
    bool IsValid,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    ResizeDimensionMode Mode,
    bool AspectLocked,
    ResizeFilterPreset Filter,
    string Summary,
    string Error)
{
    public string Label => IsValid
        ? Strings.Format("ResizePlanLabelFormat", OutputWidth, OutputHeight, Filter.Label)
        : Strings.ResizePlanLabel;

    public IReadOnlyDictionary<string, string> ToEditParameters()
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["width"] = OutputWidth.ToString(CultureInfo.InvariantCulture),
            ["height"] = OutputHeight.ToString(CultureInfo.InvariantCulture),
            ["ignoreAspectRatio"] = (!AspectLocked).ToString(CultureInfo.InvariantCulture).ToLowerInvariant(),
            ["filter"] = Filter.Id,
            ["mode"] = Mode.ToString(),
            ["sourceWidth"] = SourceWidth.ToString(CultureInfo.InvariantCulture),
            ["sourceHeight"] = SourceHeight.ToString(CultureInfo.InvariantCulture)
        };
}

public static class ResizePlanService
{
    public const int MaxDimension = 30000;

    // These lists are built on each read so their labels follow a language picked in Settings;
    // the records compare by value, so a dialog's selection still matches.
    public static ResizeFilterPreset Lanczos3Filter => new(
        "lanczos3",
        Strings.ResizeFilterLanczos3Label,
        Strings.ResizeFilterLanczos3Description);

    public static IReadOnlyList<ResizeFilterPreset> FilterPresets =>
    [
        Lanczos3Filter,
        new("mitchell", Strings.ResizeFilterMitchellLabel, Strings.ResizeFilterMitchellDescription),
        new("bicubic", Strings.ResizeFilterBicubicLabel, Strings.ResizeFilterBicubicDescription)
    ];

    public static IReadOnlyList<ResizeDimensionModeOption> ModeOptions =>
    [
        new(ResizeDimensionMode.Percent, Strings.ResizePercent, Strings.ResizeModePercentDescription),
        new(ResizeDimensionMode.Pixels, Strings.ResizePixelSize, Strings.ResizeModePixelsDescription),
        new(ResizeDimensionMode.LongEdge, Strings.ResizeLongEdge, Strings.ResizeModeLongEdgeDescription),
        new(ResizeDimensionMode.ShortEdge, Strings.ResizeShortEdge, Strings.ResizeModeShortEdgeDescription)
    ];

    public static ResizeFilterPreset FindFilter(string? id)
        => FilterPresets.FirstOrDefault(filter => filter.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
           ?? Lanczos3Filter;

    public static ResizePlan CreatePlan(ResizePlanRequest request)
    {
        if (request.SourceWidth <= 0 || request.SourceHeight <= 0)
            return Invalid(request, Strings.ResizeOpenValidImageError);

        if (request.Filter is null)
            return Invalid(request, Strings.ResizePlanChooseFilterError);

        var dimensions = request.Mode switch
        {
            ResizeDimensionMode.Percent => FromPercent(request),
            ResizeDimensionMode.Pixels => FromPixels(request),
            ResizeDimensionMode.LongEdge => FromEdge(request, useLongEdge: true),
            ResizeDimensionMode.ShortEdge => FromEdge(request, useLongEdge: false),
            _ => null
        };

        if (dimensions is not { } target)
            return Invalid(request, Strings.ResizePlanEnterPositiveValuesError);

        if (target.Width <= 0 || target.Height <= 0)
            return Invalid(request, Strings.ResizeOutputMinimumError);

        if (target.Width > MaxDimension || target.Height > MaxDimension)
            return Invalid(request, Strings.Format("ResizeOutputTooLargeFormat", MaxDimension));

        var scaleX = target.Width / (double)request.SourceWidth;
        var scaleY = target.Height / (double)request.SourceHeight;
        var summary = Strings.Format(
            "ResizePlanSummaryFormat",
            request.SourceWidth,
            request.SourceHeight,
            target.Width,
            target.Height,
            FormatPercent(scaleX),
            FormatPercent(scaleY),
            request.Filter.Label);

        return new ResizePlan(
            IsValid: true,
            request.SourceWidth,
            request.SourceHeight,
            target.Width,
            target.Height,
            request.Mode,
            request.AspectLocked,
            request.Filter,
            summary,
            Error: "");
    }

    private static (int Width, int Height)? FromPercent(ResizePlanRequest request)
    {
        if (request.Percent <= 0 || double.IsNaN(request.Percent) || double.IsInfinity(request.Percent))
            return null;

        var scale = request.Percent / 100.0;
        return (
            ClampPositive((int)Math.Round(request.SourceWidth * scale, MidpointRounding.AwayFromZero)),
            ClampPositive((int)Math.Round(request.SourceHeight * scale, MidpointRounding.AwayFromZero)));
    }

    private static (int Width, int Height)? FromPixels(ResizePlanRequest request)
    {
        var width = request.Width;
        var height = request.Height;

        if (width <= 0 && height <= 0)
            return null;

        if (!request.AspectLocked)
            return (width > 0 ? width : request.SourceWidth, height > 0 ? height : request.SourceHeight);

        var aspect = request.SourceWidth / (double)request.SourceHeight;
        if (width > 0 && height > 0)
            return FitInside(width, height, aspect);

        if (width > 0)
            return (width, ClampPositive((int)Math.Round(width / aspect, MidpointRounding.AwayFromZero)));

        return (ClampPositive((int)Math.Round(height * aspect, MidpointRounding.AwayFromZero)), height);
    }

    private static (int Width, int Height)? FromEdge(ResizePlanRequest request, bool useLongEdge)
    {
        if (request.Edge <= 0)
            return null;

        var sourceIsLandscape = request.SourceWidth >= request.SourceHeight;
        var targetWidthUsesEdge = useLongEdge ? sourceIsLandscape : !sourceIsLandscape;
        var aspect = request.SourceWidth / (double)request.SourceHeight;

        if (targetWidthUsesEdge)
            return (request.Edge, ClampPositive((int)Math.Round(request.Edge / aspect, MidpointRounding.AwayFromZero)));

        return (ClampPositive((int)Math.Round(request.Edge * aspect, MidpointRounding.AwayFromZero)), request.Edge);
    }

    private static (int Width, int Height) FitInside(int width, int height, double aspect)
    {
        var candidateHeight = ClampPositive((int)Math.Round(width / aspect, MidpointRounding.AwayFromZero));
        if (candidateHeight <= height)
            return (width, candidateHeight);

        var candidateWidth = ClampPositive((int)Math.Round(height * aspect, MidpointRounding.AwayFromZero));
        return (candidateWidth, height);
    }

    private static ResizePlan Invalid(ResizePlanRequest request, string error)
        => new(
            IsValid: false,
            request.SourceWidth,
            request.SourceHeight,
            OutputWidth: 0,
            OutputHeight: 0,
            request.Mode,
            request.AspectLocked,
            request.Filter ?? Lanczos3Filter,
            Summary: error,
            Error: error);

    private static int ClampPositive(int value) => Math.Max(1, value);

    private static string FormatPercent(double scale)
        => (scale * 100.0).ToString("0.#", CultureInfo.InvariantCulture) + "%";
}
