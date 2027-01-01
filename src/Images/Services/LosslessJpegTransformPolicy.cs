using Images.Localization;

namespace Images.Services;

public enum LosslessJpegRotation
{
    Rotate90 = 90,
    Rotate180 = 180,
    Rotate270 = 270,
}

public readonly record struct JpegMcuSize(int Width, int Height)
{
    public static JpegMcuSize Conservative420 { get; } = new(16, 16);

    public bool IsValid => Width > 0 && Height > 0;

    public override string ToString() => Strings.Format(nameof(Strings.ImageCompactDimensionsFormat), Width, Height);
}

public sealed record LosslessJpegCropPlan(
    PixelSelection RequestedSelection,
    PixelSelection? AlignedSelection,
    JpegMcuSize McuSize,
    int TrimLeft,
    int TrimTop,
    int TrimRight,
    int TrimBottom,
    string UserMessage)
{
    public bool CanApplyLosslessly => AlignedSelection.HasValue;
    public bool RequiresTrimConfirmation => TrimLeft > 0 || TrimTop > 0 || TrimRight > 0 || TrimBottom > 0;
    public bool IsExact => CanApplyLosslessly && !RequiresTrimConfirmation;
}

public sealed record LosslessJpegRotationPlan(
    int ImageWidth,
    int ImageHeight,
    LosslessJpegRotation Rotation,
    JpegMcuSize McuSize,
    PixelSelection? PreservedSourceBounds,
    int TrimRight,
    int TrimBottom,
    string UserMessage)
{
    public bool CanApplyLosslessly => PreservedSourceBounds.HasValue;
    public bool RequiresTrimConfirmation => TrimRight > 0 || TrimBottom > 0;
    public bool IsExact => CanApplyLosslessly && !RequiresTrimConfirmation;
}

public static class LosslessJpegTransformPolicy
{
    public static LosslessJpegCropPlan PlanCrop(
        PixelSelection requestedSelection,
        int imageWidth,
        int imageHeight,
        JpegMcuSize? mcuSize = null)
    {
        var mcu = NormalizeMcuSize(mcuSize);
        var normalized = CropSelectionService.Normalize(requestedSelection, imageWidth, imageHeight);
        if (normalized is not { } requested || !mcu.IsValid)
        {
            return new LosslessJpegCropPlan(
                requestedSelection,
                AlignedSelection: null,
                mcu,
                TrimLeft: 0,
                TrimTop: 0,
                TrimRight: 0,
                TrimBottom: 0,
                UserMessage: Strings.LosslessJpegInvalidCrop);
        }

        var requestedRight = requested.X + requested.Width;
        var requestedBottom = requested.Y + requested.Height;

        var left = AlignStartInward(requested.X, mcu.Width);
        var top = AlignStartInward(requested.Y, mcu.Height);
        var right = AlignEndInward(requestedRight, imageWidth, mcu.Width);
        var bottom = AlignEndInward(requestedBottom, imageHeight, mcu.Height);

        var trimLeft = left - requested.X;
        var trimTop = top - requested.Y;
        var trimRight = requestedRight - right;
        var trimBottom = requestedBottom - bottom;

        if (right <= left || bottom <= top)
        {
            return new LosslessJpegCropPlan(
                requested,
                AlignedSelection: null,
                mcu,
                trimLeft,
                trimTop,
                Math.Max(0, trimRight),
                Math.Max(0, trimBottom),
                Strings.Format(nameof(Strings.LosslessJpegCropTooSmallFormat), mcu));
        }

        var aligned = new PixelSelection(left, top, right - left, bottom - top);
        var userMessage = trimLeft == 0 && trimTop == 0 && trimRight == 0 && trimBottom == 0
            ? Strings.Format(nameof(Strings.LosslessJpegCropAlignedFormat), mcu)
            : Strings.Format(nameof(Strings.LosslessJpegCropTrimFormat), FormatTrim(trimLeft, trimTop, trimRight, trimBottom));

        return new LosslessJpegCropPlan(
            requested,
            aligned,
            mcu,
            trimLeft,
            trimTop,
            trimRight,
            trimBottom,
            userMessage);
    }

    public static LosslessJpegRotationPlan PlanRotation(
        int imageWidth,
        int imageHeight,
        LosslessJpegRotation rotation,
        JpegMcuSize? mcuSize = null)
    {
        var mcu = NormalizeMcuSize(mcuSize);
        if (imageWidth <= 0 || imageHeight <= 0 || !mcu.IsValid)
        {
            return new LosslessJpegRotationPlan(
                imageWidth,
                imageHeight,
                rotation,
                mcu,
                PreservedSourceBounds: null,
                TrimRight: 0,
                TrimBottom: 0,
                UserMessage: Strings.LosslessJpegInvalidRotationImage);
        }

        // Only the edges that end up on the left or on top need whole blocks.
        var trimRight = rotation == LosslessJpegRotation.Rotate90 ? 0 : imageWidth % mcu.Width;
        var trimBottom = rotation == LosslessJpegRotation.Rotate270 ? 0 : imageHeight % mcu.Height;
        var preservedWidth = imageWidth - trimRight;
        var preservedHeight = imageHeight - trimBottom;

        if (preservedWidth <= 0 || preservedHeight <= 0)
        {
            return new LosslessJpegRotationPlan(
                imageWidth,
                imageHeight,
                rotation,
                mcu,
                PreservedSourceBounds: null,
                trimRight,
                trimBottom,
                Strings.Format(nameof(Strings.LosslessJpegRotationTooSmallFormat), mcu));
        }

        var preserved = new PixelSelection(0, 0, preservedWidth, preservedHeight);
        var userMessage = trimRight == 0 && trimBottom == 0
            ? Strings.Format(nameof(Strings.LosslessJpegRotationAlignedFormat), mcu)
            : Strings.Format(nameof(Strings.LosslessJpegRotationTrimFormat), FormatTrim(0, 0, trimRight, trimBottom), RotationLabel(rotation));

        return new LosslessJpegRotationPlan(
            imageWidth,
            imageHeight,
            rotation,
            mcu,
            preserved,
            trimRight,
            trimBottom,
            userMessage);
    }

    private static JpegMcuSize NormalizeMcuSize(JpegMcuSize? mcuSize)
    {
        var value = mcuSize ?? JpegMcuSize.Conservative420;
        return value.IsValid ? value : new JpegMcuSize(0, 0);
    }

    private static int AlignStartInward(int value, int mcu)
    {
        if (value <= 0) return 0;
        return RoundUp(value, mcu);
    }

    private static int AlignEndInward(int value, int imageSize, int mcu)
    {
        if (value >= imageSize) return imageSize;
        return RoundDown(value, mcu);
    }

    private static int RoundDown(int value, int multiple)
    {
        if (multiple <= 0) return value;
        return value - (value % multiple);
    }

    private static int RoundUp(int value, int multiple)
    {
        if (multiple <= 0) return value;
        var remainder = value % multiple;
        return remainder == 0 ? value : value + multiple - remainder;
    }

    private static string FormatTrim(int left, int top, int right, int bottom)
    {
        var parts = new List<string>(4);
        if (left > 0) parts.Add(Strings.Format(nameof(Strings.LosslessJpegTrimLeftFormat), left));
        if (top > 0) parts.Add(Strings.Format(nameof(Strings.LosslessJpegTrimTopFormat), top));
        if (right > 0) parts.Add(Strings.Format(nameof(Strings.LosslessJpegTrimRightFormat), right));
        if (bottom > 0) parts.Add(Strings.Format(nameof(Strings.LosslessJpegTrimBottomFormat), bottom));
        return parts.Count == 0 ? Strings.LosslessJpegNoTrim : string.Join(", ", parts);
    }

    private static string RotationLabel(LosslessJpegRotation rotation) => rotation switch
    {
        LosslessJpegRotation.Rotate90 => Strings.FormatPlural("LosslessJpegRotationDegreesFormat", 90),
        LosslessJpegRotation.Rotate180 => Strings.FormatPlural("LosslessJpegRotationDegreesFormat", 180),
        LosslessJpegRotation.Rotate270 => Strings.FormatPlural("LosslessJpegRotationDegreesFormat", 270),
        _ => Strings.FormatPlural("LosslessJpegRotationDegreesFormat", (int)rotation),
    };
}
