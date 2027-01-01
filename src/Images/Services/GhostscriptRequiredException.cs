using Images.Localization;

namespace Images.Services;

/// <summary>
/// A PDF, PostScript, EPS or AI preview was asked for while no Ghostscript runtime is available.
/// The viewer shows its Ghostscript card for this type, so the check works in every language.
/// </summary>
public sealed class GhostscriptRequiredException : InvalidOperationException
{
    public GhostscriptRequiredException(string extension)
        : base(Strings.Format(nameof(Strings.ImageLoaderGhostscriptRequiredFormat), extension))
    {
    }
}
