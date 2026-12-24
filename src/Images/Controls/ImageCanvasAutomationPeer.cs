using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media.Imaging;
using Images.Localization;

namespace Images.Controls;

/// <summary>
/// A-01: custom UI Automation peer for <see cref="ZoomPanImage"/>. Screen readers (Narrator,
/// JAWS, NVDA) see the canvas as an <c>Image</c> control with a descriptive name + help text
/// pulled live from the current source. No OSS Windows image viewer publishes this tree;
/// shipping it is free positioning against competitors.
///
/// Name = the element's AutomationProperties.Name (for the open photo its alt text, title or file
/// name) followed by the size in pixels. HelpText = AutomationProperties.HelpText (the photo's
/// extended description), or how to use the canvas when there is none.
/// </summary>
public sealed class ImageCanvasAutomationPeer : FrameworkElementAutomationPeer
{
    public ImageCanvasAutomationPeer(ZoomPanImage owner) : base(owner) { }

    private new ZoomPanImage Owner => (ZoomPanImage)base.Owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    protected override string GetClassNameCore() => "ZoomPanImage";

    protected override string GetNameCore()
    {
        int width, height;
        if (Owner.TilePyramid is { } pyramid)
            (width, height) = (pyramid.SourceWidth, pyramid.SourceHeight);
        else if (Owner.Source is BitmapSource bitmap)
            (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
        else
            return Strings.ImageAutomationNoImageName;

        var label = AutomationProperties.GetName(Owner);
        return string.IsNullOrWhiteSpace(label)
            ? Strings.Format("ImageAutomationLoadedNameFormat", width, height)
            : Strings.Format(nameof(Strings.ImageAutomationDescribedNameFormat), label, width, height);
    }

    protected override string GetHelpTextCore()
        => AutomationProperties.GetHelpText(Owner) is { Length: > 0 } description
            ? description
            : Strings.ImageAutomationHelpText;

    protected override bool IsContentElementCore() => true;
    protected override bool IsControlElementCore() => true;
}
