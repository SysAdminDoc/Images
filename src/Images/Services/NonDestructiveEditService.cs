using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record EditOperation(
    string Id,
    string Kind,
    DateTimeOffset CreatedUtc,
    bool Enabled,
    IReadOnlyDictionary<string, string> Parameters,
    string? Label = null);

public sealed record VirtualEditCopy(
    string Id,
    string Name,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<EditOperation> Operations);

public sealed record EditStackSnapshot(
    int SchemaVersion,
    string SidecarPath,
    string SourceFileName,
    DateTimeOffset UpdatedUtc,
    IReadOnlyList<EditOperation> Operations,
    IReadOnlyList<VirtualEditCopy> VirtualCopies)
{
    public int EnabledOperationCount => Operations.Count(operation => operation.Enabled);
}

public sealed record EditStackMutationResult(
    bool Success,
    string SidecarPath,
    string Message,
    EditOperation? Operation = null,
    VirtualEditCopy? VirtualCopy = null);

public sealed record EditExportResult(
    bool Success,
    string OutputPath,
    string ProvenanceSidecarPath,
    int AppliedOperationCount,
    string Message,
    C2paExportHandoff? C2paHandoff = null);

/// <summary>
/// An edit stack asks for more than any real edit does. A sidecar is untrusted input, and replaying
/// such a stack could take very long or run out of memory, so none of it is applied.
/// </summary>
public sealed class EditStackLimitException(string message) : InvalidOperationException(message);

public sealed class NonDestructiveEditService
{
    public const string MasterCopyId = "master";

    /// <summary>The largest picture a resize step may make, unless the picture is already larger.</summary>
    public const long MaxResizePixels = 64_000_000;

    /// <summary>The most turned-on steps one stack may replay.</summary>
    public const int MaxEnabledSteps = 256;

    // Version 1 measured edits on the picture as stored, version 2 on the picture turned upright.
    private const int CurrentSchemaVersion = 2;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(NonDestructiveEditService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly XNamespace Xmp = "adobe:ns:meta/";
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace ImagesEdit = "https://github.com/SysAdminDoc/Images/ns/edit/1.0/";

    /// <summary>Raised with the name a damaged sidecar was kept under when a new one took its place.</summary>
    public event Action<string>? DamagedSidecarKept;

    public EditStackSnapshot LoadSnapshot(string imagePath)
    {
        var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: false);
        var sidecarPath = ReadSidecarPath(normalizedPath);
        var document = LoadDocumentOrDefault(normalizedPath);
        return ToSnapshot(document, sidecarPath, normalizedPath);
    }

    /// <summary>
    /// A short token for the enabled edits a picture is shown with, or "" when it has none. A
    /// thumbnail is keyed on it, so an edited picture never shares one with its plain file, and the
    /// plain one is there again the moment the edits are gone.
    /// </summary>
    public static string DisplayToken(string imagePath)
    {
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: false);
            // Most pictures have no sidecar, and they cost a few file checks here.
            if (!File.Exists(ReadSidecarPath(normalizedPath)))
                return "";

            var operations = ToSnapshot(LoadDocumentOrDefault(normalizedPath), "", normalizedPath).Operations
                .Where(operation => operation.Enabled)
                .ToList();
            if (operations.Count == 0)
                return "";

            var text = new StringBuilder();
            foreach (var operation in operations)
            {
                text.Append(NormalizeKind(operation.Kind)).Append('\n');
                foreach (var parameter in operation.Parameters.OrderBy(parameter => parameter.Key, StringComparer.OrdinalIgnoreCase))
                    text.Append(parameter.Key.ToLowerInvariant()).Append('=').Append(parameter.Value).Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16].ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException or JsonException or System.Xml.XmlException)
        {
            Log.LogDebug(ex, "Could not read the edits of {Path} for its thumbnail", imagePath);
            return "";
        }
    }

    /// <summary>
    /// V140-319: true when the picture's enabled edits hold a step that annotations added after it
    /// can't follow (a perspective fix, or a straighten that turns the picture), so they are drawn
    /// where they were placed on the picture before that step.
    /// </summary>
    public static bool HasStepAnnotationsCannotFollow(string imagePath)
    {
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: false);
            if (!File.Exists(ReadSidecarPath(normalizedPath)))
                return false;

            return ToSnapshot(LoadDocumentOrDefault(normalizedPath), "", normalizedPath).Operations.Any(operation =>
                operation.Enabled && NormalizeKind(operation.Kind) switch
                {
                    "perspective" => true,
                    "straighten" => StraightenGeometry.Snap(ParseDouble(operation.Parameters, "degrees", 0)) != 0,
                    _ => false
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException or JsonException or System.Xml.XmlException)
        {
            Log.LogDebug(ex, "Could not read the edits of {Path} for the Annotations window", imagePath);
            return false;
        }
    }

    public bool HasEnabledOperations(string imagePath, string? virtualCopyId = null)
    {
        var snapshot = LoadSnapshot(imagePath);
        return GetOperations(snapshot, virtualCopyId).Any(operation => operation.Enabled);
    }

    public EditStackMutationResult AppendOperation(
        string imagePath,
        string kind,
        IReadOnlyDictionary<string, string>? parameters = null,
        string? label = null,
        string? virtualCopyId = null)
    {
        if (!TryNormalizeKind(kind, out var normalizedKind, out var kindError))
            return new EditStackMutationResult(false, "", kindError);
        if (RawDevelopService.IsDevelopKind(normalizedKind))
        {
            return SetDevelopStep(
                imagePath,
                ImageAdjustmentService.DevelopFromParameters(parameters ?? new Dictionary<string, string>()),
                virtualCopyId);
        }

        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            var operation = new EditOperation(
                Guid.NewGuid().ToString("N"),
                normalizedKind,
                DateTimeOffset.UtcNow,
                Enabled: true,
                NormalizeParameters(parameters),
                string.IsNullOrWhiteSpace(label) ? DefaultOperationLabel(normalizedKind) : label.Trim());

            var document = LoadDocumentForEdit(normalizedPath);
            if (IsMasterCopy(virtualCopyId))
            {
                document.Operations.Add(ToDocument(operation));
            }
            else if (FindVirtualCopy(document, virtualCopyId!) is { } copy)
            {
                copy.Operations.Add(ToDocument(operation));
            }
            else
            {
                return new EditStackMutationResult(false, ReadSidecarPath(normalizedPath), Strings.EditVirtualCopyNotFound);
            }

            var kept = Persist(normalizedPath, document);
            return new EditStackMutationResult(
                true,
                ReadSidecarPath(normalizedPath),
                Strings.Format(nameof(Strings.EditOperationAddedFormat), operation.Kind) + DescribeKeptSidecar(kept),
                operation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            Log.LogWarning(ex, "Could not append edit operation for {Path}", imagePath);
            return new EditStackMutationResult(false, "", ex.Message);
        }
    }

    /// <summary>
    /// Sets how a camera RAW is developed. A RAW has one develop step, first in the stack, and it
    /// replaces the one before it; the neutral plan removes it, so the RAW decodes as it always has.
    /// Only the sidecar is written, never the RAW.
    /// </summary>
    public EditStackMutationResult SetDevelopStep(
        string imagePath,
        RawDevelopPlan plan,
        string? virtualCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            if (!RawDevelopService.CanDevelop(normalizedPath))
                return new EditStackMutationResult(false, ReadSidecarPath(normalizedPath), Strings.EditRawDevelopRawOnly);

            var document = LoadDocumentForEdit(normalizedPath);
            var operations = IsMasterCopy(virtualCopyId)
                ? document.Operations
                : FindVirtualCopy(document, virtualCopyId!)?.Operations;
            if (operations is null)
                return new EditStackMutationResult(false, ReadSidecarPath(normalizedPath), Strings.EditVirtualCopyNotFound);

            var normalizedPlan = ImageAdjustmentService.Normalize(plan);
            var removed = operations.RemoveAll(operation => RawDevelopService.IsDevelopKind(operation.Kind));
            EditOperation? develop = null;
            if (!normalizedPlan.IsIdentity)
            {
                develop = new EditOperation(
                    Guid.NewGuid().ToString("N"),
                    RawDevelopService.OperationKind,
                    DateTimeOffset.UtcNow,
                    Enabled: true,
                    NormalizeParameters(normalizedPlan.ToEditParameters()),
                    normalizedPlan.Label);
                operations.Insert(0, ToDocument(develop));
            }
            else if (removed == 0)
            {
                return new EditStackMutationResult(true, ReadSidecarPath(normalizedPath), Strings.EditRawDevelopedAsShot);
            }

            var kept = Persist(normalizedPath, document);
            return new EditStackMutationResult(
                true,
                ReadSidecarPath(normalizedPath),
                (develop is null ? Strings.EditRawDevelopRemoved : Strings.Format(nameof(Strings.EditRawDevelopSetFormat), develop.Label)) + DescribeKeptSidecar(kept),
                develop);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            Log.LogWarning(ex, "Could not set the RAW develop step for {Path}", imagePath);
            return new EditStackMutationResult(false, "", ex.Message);
        }
    }

    public EditStackMutationResult SetOperationEnabled(
        string imagePath,
        string operationId,
        bool enabled,
        string? virtualCopyId = null)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            return new EditStackMutationResult(false, "", Strings.EditSelectEditOperationFirst);

        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            var document = LoadDocumentForEdit(normalizedPath);
            var operations = IsMasterCopy(virtualCopyId)
                ? document.Operations
                : FindVirtualCopy(document, virtualCopyId!)?.Operations;

            var operation = operations?.FirstOrDefault(item =>
                string.Equals(item.Id, operationId, StringComparison.OrdinalIgnoreCase));
            if (operation is null)
                return new EditStackMutationResult(false, ReadSidecarPath(normalizedPath), Strings.EditOperationNotFound);

            operation.Enabled = enabled;
            var kept = Persist(normalizedPath, document);
            return new EditStackMutationResult(
                true,
                ReadSidecarPath(normalizedPath),
                (enabled ? Strings.EditOperationEnabledMessage : Strings.EditOperationDisabledMessage) + DescribeKeptSidecar(kept),
                FromDocument(operation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            Log.LogWarning(ex, "Could not update edit operation for {Path}", imagePath);
            return new EditStackMutationResult(false, "", ex.Message);
        }
    }

    public EditStackMutationResult CreateVirtualCopy(string imagePath, string? name = null, string? seedCopyId = null)
    {
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            var document = LoadDocumentForEdit(normalizedPath);
            var sourceOperations = GetOperationDocuments(document, seedCopyId).Select(CloneOperation).ToList();
            var copyName = string.IsNullOrWhiteSpace(name)
                ? Strings.Format(nameof(Strings.EditVirtualCopyNameFormat), document.VirtualCopies.Count + 1)
                : name.Trim();
            var copy = new VirtualEditCopyDocument
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = copyName,
                CreatedUtc = DateTimeOffset.UtcNow,
                Operations = sourceOperations
            };

            document.VirtualCopies.Add(copy);
            var kept = Persist(normalizedPath, document);
            return new EditStackMutationResult(
                true,
                ReadSidecarPath(normalizedPath),
                Strings.Format(nameof(Strings.EditVirtualCopyCreatedFormat), copyName) + DescribeKeptSidecar(kept),
                VirtualCopy: FromDocument(copy));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            Log.LogWarning(ex, "Could not create virtual copy for {Path}", imagePath);
            return new EditStackMutationResult(false, "", ex.Message);
        }
    }

    public EditStackMutationResult ClearMasterOperations(string imagePath)
    {
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            var document = LoadDocumentForEdit(normalizedPath);
            var removedCount = document.Operations.Count;
            if (removedCount == 0)
                return new EditStackMutationResult(true, ReadSidecarPath(normalizedPath), Strings.EditNoOperationsToClear);

            document.Operations.Clear();
            var kept = Persist(normalizedPath, document);
            return new EditStackMutationResult(
                true,
                ReadSidecarPath(normalizedPath),
                Strings.FormatPlural("EditClearedBakedOperationsFormat", removedCount) + DescribeKeptSidecar(kept));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException)
        {
            Log.LogWarning(ex, "Could not clear edit operations for {Path}", imagePath);
            return new EditStackMutationResult(false, "", ex.Message);
        }
    }

    public EditExportResult Export(
        string imagePath,
        string targetPath,
        string? virtualCopyId = null,
        CancellationToken cancellationToken = default,
        int pageIndex = 0)
    {
        try
        {
            var normalizedPath = NormalizeImagePath(imagePath, requireExistingImage: true);
            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = LoadSnapshot(normalizedPath);
            var operations = GetOperations(snapshot, virtualCopyId)
                .Where(operation => operation.Enabled)
                .ToList();

            cancellationToken.ThrowIfCancellationRequested();
            var exportResult = ImageExportService.SaveWithC2paHandoff(normalizedPath, targetPath, operations, pageIndex);
            var outputPath = exportResult.OutputPath;

            cancellationToken.ThrowIfCancellationRequested();
            var sidecarPath = WriteExportProvenance(outputPath, CreateProvenance(normalizedPath, snapshot, operations, virtualCopyId));
            var message = operations.Count == 0
                ? Strings.EditSavedCopyWithProvenance
                : Strings.FormatPlural("EditAppliedOperationsWithProvenanceFormat", operations.Count);
            return new EditExportResult(
                true,
                outputPath,
                sidecarPath,
                operations.Count,
                $"{message} {exportResult.C2paHandoff.Summary}",
                exportResult.C2paHandoff);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or System.Xml.XmlException or MagickException)
        {
            Log.LogWarning(ex, "Could not export edit stack for {Path}", imagePath);
            return new EditExportResult(false, "", "", 0, ex.Message);
        }
    }

    /// <summary>Returns where the edit moved the picture's points, for saved face and object regions.</summary>
    internal static RegionMap ApplyOperations(MagickImage image, IEnumerable<EditOperation> operations)
    {
        // V140-342: a sidecar that came with a photo replays on open and for its thumbnail, so no
        // stack of steps may make the viewer allocate without bound.
        var enabled = operations.Where(operation => operation.Enabled).ToList();
        if (enabled.Count > MaxEnabledSteps)
            throw new EditStackLimitException(Strings.Format(nameof(Strings.EditStackTooManyStepsFormat), enabled.Count, MaxEnabledSteps));

        var regions = RegionMap.Start((int)image.Width, (int)image.Height, StoredOrientation(image));
        foreach (var operation in enabled)
        {

            switch (NormalizeKind(operation.Kind))
            {
                case RawDevelopService.OperationKind:
                    // Applied while the RAW is decoded: see RawDevelopService.ReadDeveloped.
                    continue;
                case "crop":
                    var (cropX, cropY) = ApplyCrop(image, operation.Parameters);
                    regions.Crop(cropX, cropY, (int)image.Width, (int)image.Height);
                    break;
                case "resize":
                    ApplyResize(image, operation.Parameters);
                    regions.Resize((int)image.Width, (int)image.Height);
                    break;
                case "adjust":
                    ImageAdjustmentService.Apply(image, ImageAdjustmentService.FromParameters(operation.Parameters));
                    break;
                case "effects":
                    ImageEffectsService.Apply(image, ImageEffectsService.FromParameters(operation.Parameters));
                    break;
                case "auto-enhance":
                    ImageAutoEnhanceService.Apply(image, ImageAutoEnhanceService.FromParameters(operation.Parameters));
                    break;
                case "annotation":
                    // The edits so far moved the picture the annotations were placed on (V140-319) and
                    // the source's compression grid that Redact boxes follow. After a step the map can't
                    // follow they stay where they were placed, which the Annotations window says.
                    var annotations = ImageAnnotationService.FromParameters(operation.Parameters);
                    if (regions.CanMap)
                        annotations = ImageAnnotationService.MapToEdited(annotations, regions);
                    ImageAnnotationService.Apply(image, annotations, regions);
                    break;
                case "perspective":
                    PerspectiveCorrectionService.Apply(
                        image,
                        PerspectiveCorrectionService.FromParameters(operation.Parameters, (int)image.Width, (int)image.Height));
                    regions.Lose();
                    break;
                case "local-exposure":
                    LocalExposureBrushService.Apply(image, LocalExposureBrushService.FromParameters(operation.Parameters));
                    break;
                case "red-eye":
                    RedEyeCorrectionService.Apply(image, RedEyeCorrectionService.FromParameters(operation.Parameters));
                    break;
                case "retouch":
                    RetouchBrushService.Apply(image, RetouchBrushService.FromParameters(operation.Parameters));
                    break;
                case "rotate":
                    if (ApplyRotate(image, operation.Parameters) is var degrees and not 0)
                        regions.Rotate(degrees, (int)image.Width, (int)image.Height);
                    break;
                case "straighten":
                    if (ApplyStraighten(image, operation.Parameters))
                        regions.Lose();
                    break;
                case "flip-horizontal":
                    image.Flop();
                    regions.FlipHorizontal();
                    break;
                case "flip-vertical":
                    image.Flip();
                    regions.FlipVertical();
                    break;
                case FilterPluginService.OperationKind:
                    FilterPluginService.Apply(image, operation.Parameters);
                    break;
                default:
                    Log.LogDebug("Skipping unsupported non-destructive edit operation {Kind}", operation.Kind);
                    break;
            }

            // Crop and rotate leave the old canvas size and offset behind. GIF, PNG, WebP and TIFF
            // store them, and other programs then show the picture shifted on a larger canvas.
            image.ResetPage();
        }

        return regions;
    }

    // V140-318: the reader turned the picture upright by its EXIF orientation, which the profile keeps
    // until the picture is written, so a Redact box can count blocks from the stored file's corner.
    private static int StoredOrientation(MagickImage image)
        => image.GetProfile("exif")?.ToByteArray() is { } exif ? EditedMetadata.ReadOrientation(exif) : 0;

    public static IReadOnlyList<EditOperation> GetOperations(EditStackSnapshot snapshot, string? virtualCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (IsMasterCopy(virtualCopyId))
            return snapshot.Operations;

        return snapshot.VirtualCopies.FirstOrDefault(copy =>
                string.Equals(copy.Id, virtualCopyId, StringComparison.OrdinalIgnoreCase))
            ?.Operations ?? [];
    }

    public static string FormatOperation(EditOperation operation)
    {
        var label = string.IsNullOrWhiteSpace(operation.Label) ? operation.Kind : operation.Label;
        var parameters = operation.Parameters.Count == 0
            ? ""
            : " · " + string.Join(", ", operation.Parameters.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => $"{item.Key}={item.Value}"));
        return Strings.Format(
            operation.Enabled ? nameof(Strings.EditOperationLineEnabledFormat) : nameof(Strings.EditOperationLineDisabledFormat),
            label,
            parameters);
    }

    private static (int X, int Y) ApplyCrop(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var x = ParseUInt(parameters, "x", 0);
        var y = ParseUInt(parameters, "y", 0);
        var width = ParseUInt(parameters, "width", image.Width);
        var height = ParseUInt(parameters, "height", image.Height);

        if (x >= image.Width || y >= image.Height || width == 0 || height == 0)
            throw new InvalidOperationException(Strings.EditCropOutsideImage);

        width = Math.Min(width, image.Width - x);
        height = Math.Min(height, image.Height - y);
        image.Crop(new MagickGeometry((int)x, (int)y, width, height));
        return ((int)x, (int)y);
    }

    private static void ApplyResize(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var width = ParseUInt(parameters, "width", 0);
        var height = ParseUInt(parameters, "height", 0);
        var maxWidth = ParseUInt(parameters, "maxWidth", 0);
        var maxHeight = ParseUInt(parameters, "maxHeight", 0);
        var filter = ParseResizeFilter(parameters);

        if (width > 0 || height > 0)
        {
            var geometry = new MagickGeometry(width == 0 ? image.Width : width, height == 0 ? image.Height : height)
            {
                IgnoreAspectRatio = ParseBool(parameters, "ignoreAspectRatio", false)
            };
            CheckResizeTarget(image, geometry);
            image.Resize(geometry, filter);
            return;
        }

        if (maxWidth > 0 || maxHeight > 0)
        {
            image.Resize(new MagickGeometry(maxWidth == 0 ? image.Width : maxWidth, maxHeight == 0 ? image.Height : maxHeight)
            {
                IgnoreAspectRatio = false,
                // "Max dimensions" is a bound, never an upscale target.
                Greater = true
            }, filter);
        }
    }

    // A bounded resize only shrinks, so only an exact size is checked. It keeps the aspect ratio
    // unless told not to, so the size it makes can be smaller than the one it was given.
    private static void CheckResizeTarget(MagickImage image, MagickGeometry geometry)
    {
        double width = geometry.Width;
        double height = geometry.Height;
        if (!geometry.IgnoreAspectRatio)
        {
            var scale = Math.Min(width / image.Width, height / image.Height);
            width = image.Width * scale;
            height = image.Height * scale;
        }

        if (width * height > MaxResizePixels && width * height > (double)image.Width * image.Height)
        {
            throw new EditStackLimitException(Strings.Format(
                nameof(Strings.EditStackResizeTooLargeFormat),
                Math.Round(width).ToString("N0", CultureInfo.CurrentCulture),
                Math.Round(height).ToString("N0", CultureInfo.CurrentCulture)));
        }
    }

    private static FilterType ParseResizeFilter(IReadOnlyDictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("filter", out var filter) || string.IsNullOrWhiteSpace(filter))
            return FilterType.Lanczos;

        return filter.Trim().ToLowerInvariant() switch
        {
            "lanczos" or "lanczos3" => FilterType.Lanczos,
            "mitchell" => FilterType.Mitchell,
            "bicubic" or "cubic" => FilterType.Cubic,
            _ => FilterType.Lanczos
        };
    }

    // Turns the picture and keeps the largest rectangle of its shape inside it, centered. The turn
    // is a distort about the exact center on the same canvas: Rotate grows the canvas by its own
    // rounding, which put the kept rectangle a pixel or two off and let a blank corner in.
    private static bool ApplyStraighten(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var degrees = StraightenGeometry.Snap(ParseDouble(parameters, "degrees", 0));
        if (degrees == 0)
            return false;

        var (canvasWidth, canvasHeight) = ((int)image.Width, (int)image.Height);
        var (width, height) = StraightenGeometry.KeptSize(canvasWidth, canvasHeight, degrees);
        image.VirtualPixelMethod = VirtualPixelMethod.Transparent;
        image.Distort(DistortMethod.ScaleRotateTranslate, degrees);
        image.Crop(new MagickGeometry((canvasWidth - width) / 2, (canvasHeight - height) / 2, (uint)width, (uint)height));
        image.ResetPage();
        return true;
    }

    private static double ApplyRotate(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var degrees = ParseDouble(parameters, "degrees", 0);
        if (Math.Abs(degrees) < double.Epsilon)
            return 0;
        // A turn that isn't a quarter grows the canvas to the turned picture's bounding box.
        var radians = degrees * Math.PI / 180;
        var (cos, sin) = (Math.Abs(Math.Cos(radians)), Math.Abs(Math.Sin(radians)));
        CheckStepTarget(image, image.Width * cos + image.Height * sin, image.Width * sin + image.Height * cos);
        image.Rotate(degrees);
        return degrees;
    }

    /// <summary>
    /// Refuses a step that would make the picture larger than <see cref="MaxResizePixels"/>, unless
    /// it's no larger than the picture already is.
    /// </summary>
    internal static void CheckStepTarget(MagickImage image, double width, double height)
    {
        var pixels = width * height;
        if (pixels > MaxResizePixels && pixels > (double)image.Width * image.Height)
        {
            throw new EditStackLimitException(Strings.Format(
                nameof(Strings.EditStackStepTooLargeFormat),
                Math.Round(width).ToString("N0", CultureInfo.CurrentCulture),
                Math.Round(height).ToString("N0", CultureInfo.CurrentCulture)));
        }
    }

    private static string WriteExportProvenance(string outputPath, ExportProvenanceDocument provenance)
    {
        var sidecarPath = PrimarySidecarPath(outputPath);
        var document = File.Exists(sidecarPath)
            ? BoundedXmlReader.Load(sidecarPath, LoadOptions.PreserveWhitespace)
            : CreateEmptySidecar();

        ReplaceJsonElement(document, "ExportProvenance", provenance);
        SaveAtomically(document, sidecarPath);
        return sidecarPath;
    }

    private static ExportProvenanceDocument CreateProvenance(
        string sourcePath,
        EditStackSnapshot snapshot,
        IReadOnlyList<EditOperation> operations,
        string? virtualCopyId)
    {
        var source = new FileInfo(sourcePath);
        var virtualCopy = IsMasterCopy(virtualCopyId)
            ? null
            : snapshot.VirtualCopies.FirstOrDefault(copy => string.Equals(copy.Id, virtualCopyId, StringComparison.OrdinalIgnoreCase));

        return new ExportProvenanceDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            App = "Images",
            AppVersion = AppInfo.Current.DisplayVersion,
            ExportedUtc = DateTimeOffset.UtcNow,
            SourceFileName = source.Name,
            SourceLength = source.Exists ? source.Length : 0,
            SourceLastWriteUtc = source.Exists ? source.LastWriteTimeUtc : null,
            SourceSha256 = source.Exists ? ComputeSha256(source.FullName) : "",
            VirtualCopyId = virtualCopy?.Id ?? MasterCopyId,
            VirtualCopyName = virtualCopy?.Name ?? "Master",
            Operations = operations.Select(ToProvenanceOperation).ToList()
        };
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static EditOperationProvenanceDocument ToProvenanceOperation(EditOperation operation)
        => new()
        {
            Id = operation.Id,
            Kind = operation.Kind,
            Label = operation.Label,
            CreatedUtc = operation.CreatedUtc,
            Parameters = new Dictionary<string, string>(operation.Parameters, StringComparer.OrdinalIgnoreCase)
        };

    /// <summary>For showing edits. A sidecar that can't be read right now counts as having none.</summary>
    private static EditStackDocument LoadDocumentOrDefault(string imagePath)
    {
        try
        {
            return LoadDocumentForEdit(imagePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.LogWarning(ex, "Could not open the edit sidecar of {Path}", imagePath);
            return CreateEmptyDocument(imagePath);
        }
    }

    /// <summary>
    /// For changing edits. Throws when the sidecar is locked, since saving over it would lose the
    /// edits in it. A damaged one counts as empty and is copied aside by <see cref="Persist"/>.
    /// </summary>
    private static EditStackDocument LoadDocumentForEdit(string imagePath)
    {
        var sidecarPath = ReadSidecarPath(imagePath);
        if (!File.Exists(sidecarPath))
            return CreateEmptyDocument(imagePath);

        try
        {
            var xmpDocument = LoadSidecar(sidecarPath);
            var stackJson = FindJsonElement(xmpDocument, "EditStack")?.Value;
            if (string.IsNullOrWhiteSpace(stackJson))
                return CreateEmptyDocument(imagePath);

            var loaded = JsonSerializer.Deserialize<EditStackDocument>(stackJson, JsonOptions);
            if (loaded is null)
                return CreateEmptyDocument(imagePath);

            MoveEditsToUprightPicture(loaded, imagePath);
            NormalizeDocument(loaded, imagePath);
            return loaded;
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            Log.LogWarning(ex, "Could not read edit sidecar {Path}", sidecarPath);
            return CreateEmptyDocument(imagePath);
        }
    }

    /// <summary>
    /// Edits saved by version 0.2.32 and older belong to the picture as the camera stored it. Turns
    /// the picture back for them, so a crop still cuts what was selected. The result is turned
    /// upright again unless the edits already include a turn of their own.
    /// </summary>
    private static void MoveEditsToUprightPicture(EditStackDocument document, string imagePath)
    {
        if (document.SchemaVersion >= CurrentSchemaVersion)
            return;

        var stacks = document.VirtualCopies.Select(copy => copy.Operations)
            .Prepend(document.Operations)
            .Where(operations => operations.Count > 0)
            .ToList();
        if (stacks.Count > 0)
        {
            Orientation orientation;
            try
            {
                orientation = ViewDecoder.Ping(imagePath, null, Path.GetExtension(imagePath)).Orientation;
            }
            catch (Exception ex) when (ex is MagickException or DecodeHostException { ChildStopped: false })
            {
                orientation = Orientation.Undefined;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecodeHostException)
            {
                // Stays at version 1, which Persist refuses to add to.
                Log.LogDebug(ex, "Could not read the orientation of {Path}", imagePath);
                return;
            }

            foreach (var operations in stacks)
                WrapInStoredDirection(operations, orientation);
        }

        document.SchemaVersion = CurrentSchemaVersion;
    }

    private static void WrapInStoredDirection(List<EditOperationDocument> operations, Orientation orientation)
    {
        // From upright to stored, in the order they are applied. Degrees of 0 mean a mirror image.
        int[] steps = orientation switch
        {
            Orientation.TopRight => [0],
            Orientation.BottomRight => [180],
            Orientation.BottomLeft => [180, 0],
            Orientation.LeftTop => [90, 0],
            Orientation.RightTop => [270],
            Orientation.RightBottom => [270, 0],
            Orientation.LeftBottom => [90],
            _ => []
        };
        if (steps.Length == 0)
            return;

        var enabled = operations.Any(operation => operation.Enabled);
        var createdUtc = operations[0].CreatedUtc;
        var turnedByHand = operations.Any(operation => operation.Enabled && IsTurn(operation));
        EditOperationDocument Step(string id, int degrees) => new()
        {
            Id = id,
            Kind = degrees == 0 ? "flip-horizontal" : "rotate",
            CreatedUtc = createdUtc,
            Enabled = enabled,
            Label = Strings.EditCameraOrientationLabel,
            Parameters = degrees == 0
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase) { ["degrees"] = degrees.ToString(CultureInfo.InvariantCulture) }
        };

        if (!turnedByHand)
            operations.AddRange(steps.Reverse().Select((degrees, index) => Step($"upright-{index + 1}", (360 - degrees) % 360)));
        operations.InsertRange(0, steps.Select((degrees, index) => Step($"as-stored-{index + 1}", degrees)));
    }

    // Straightening by a few degrees doesn't count: the photo is as sideways as before.
    private static bool IsTurn(EditOperationDocument operation)
        => NormalizeKind(operation.Kind) switch
        {
            "flip-horizontal" or "flip-vertical" => true,
            "rotate" => Math.Round(ParseDouble(operation.Parameters, "degrees", 0) / 90) % 4 != 0,
            _ => false
        };

    /// <summary>Returns where a damaged sidecar was kept, or null.</summary>
    private string? Persist(string imagePath, EditStackDocument editDocument)
    {
        if (editDocument.SchemaVersion < CurrentSchemaVersion)
            throw new IOException(Strings.EditImageUnreadable);

        NormalizeDocument(editDocument, imagePath);
        editDocument.UpdatedUtc = DateTimeOffset.UtcNow;

        var sidecarPath = ReadSidecarPath(imagePath);
        var xmpDocument = CreateEmptySidecar();
        string? keptPath = null;
        if (File.Exists(sidecarPath))
        {
            try
            {
                xmpDocument = LoadSidecar(sidecarPath);
                if (FindJsonElement(xmpDocument, "EditStack")?.Value is { } stackJson && !string.IsNullOrWhiteSpace(stackJson))
                    _ = JsonSerializer.Deserialize<EditStackDocument>(stackJson, JsonOptions);
            }
            catch (Exception ex) when (IsDamage(ex))
            {
                keptPath = KeepDamagedSidecar(sidecarPath);
                Log.LogWarning(ex, "Kept the damaged edit sidecar {Path} as {KeptPath}", sidecarPath, keptPath);
            }
        }

        ReplaceJsonElement(xmpDocument, "EditStack", editDocument);
        SaveAtomically(xmpDocument, sidecarPath);
        if (keptPath is not null)
            DamagedSidecarKept?.Invoke(Path.GetFileName(keptPath));
        return keptPath;
    }

    private static bool IsDamage(Exception ex)
        => ex is System.Xml.XmlException or JsonException or NotSupportedException or InvalidDataException;

    /// <summary>Sync clients and virus scanners hold a file for a moment, so this tries again before it gives up.</summary>
    private static XDocument LoadSidecar(string sidecarPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return BoundedXmlReader.Load(sidecarPath, LoadOptions.PreserveWhitespace);
            }
            catch (IOException ex) when (attempt < 3 && !IsDamage(ex))
            {
                Thread.Sleep(100);
            }
        }
    }

    private static string KeepDamagedSidecar(string sidecarPath)
    {
        for (var number = 1; ; number++)
        {
            var keptPath = sidecarPath + (number == 1 ? ".bak" : $".{number}.bak");
            if (File.Exists(keptPath))
                continue;

            File.Copy(sidecarPath, keptPath);
            return keptPath;
        }
    }

    private static string DescribeKeptSidecar(string? keptPath)
        => keptPath is null ? "" : Strings.Format(nameof(Strings.EditDamagedSidecarKeptFormat), Path.GetFileName(keptPath));

    private static void ReplaceJsonElement<T>(XDocument document, string localName, T value)
    {
        var description = EnsureDescription(document);
        description.Elements()
            .Where(element => element.Name.Namespace == ImagesEdit && element.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            .Remove();

        description.Add(new XElement(ImagesEdit + localName, JsonSerializer.Serialize(value, JsonOptions)));
    }

    private static XElement? FindJsonElement(XDocument document, string localName)
        => document.Descendants()
            .FirstOrDefault(element =>
                element.Name.Namespace == ImagesEdit &&
                element.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static XDocument CreateEmptySidecar()
        => new(
            new XElement(
                Xmp + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", Xmp.NamespaceName),
                new XElement(
                    Rdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
                    new XAttribute(XNamespace.Xmlns + "images", ImagesEdit.NamespaceName),
                    new XElement(Rdf + "Description"))));

    private static XElement EnsureDescription(XDocument document)
    {
        if (document.Root is null)
        {
            document.Add(CreateEmptySidecar().Root!);
        }

        var root = document.Root!;
        if (root.GetNamespaceOfPrefix("images") is null)
            root.Add(new XAttribute(XNamespace.Xmlns + "images", ImagesEdit.NamespaceName));

        var rdfRoot = document.Descendants().FirstOrDefault(
            element => element.Name.LocalName.Equals("RDF", StringComparison.OrdinalIgnoreCase));
        if (rdfRoot is null)
        {
            rdfRoot = new XElement(
                Rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName));
            root.Add(rdfRoot);
        }

        var description = rdfRoot.Elements().FirstOrDefault(
            element => element.Name.LocalName.Equals("Description", StringComparison.OrdinalIgnoreCase));
        if (description is null)
        {
            description = new XElement(Rdf + "Description");
            rdfRoot.Add(description);
        }

        return description;
    }

    private static void SaveAtomically(XDocument document, string sidecarPath)
    {
        var directory = Path.GetDirectoryName(sidecarPath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException(Strings.EditSidecarNoDirectory);

        Directory.CreateDirectory(directory);
        var tempPath = sidecarPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            document.Save(tempPath);
            AtomicFileReplace.Replace(tempPath, sidecarPath);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static EditStackSnapshot ToSnapshot(EditStackDocument document, string sidecarPath, string sourcePath)
    {
        NormalizeDocument(document, sourcePath);
        return new EditStackSnapshot(
            document.SchemaVersion,
            sidecarPath,
            document.SourceFileName,
            document.UpdatedUtc,
            document.Operations.Select(FromDocument).ToList(),
            document.VirtualCopies.Select(FromDocument).ToList());
    }

    private static EditStackDocument CreateEmptyDocument(string imagePath)
        => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            SourceFileName = Path.GetFileName(imagePath),
            UpdatedUtc = DateTimeOffset.UtcNow
        };

    private static void NormalizeDocument(EditStackDocument document, string imagePath)
    {
        document.SchemaVersion = document.SchemaVersion <= 0 ? CurrentSchemaVersion : document.SchemaVersion;
        document.SourceFileName = string.IsNullOrWhiteSpace(document.SourceFileName)
            ? Path.GetFileName(imagePath)
            : document.SourceFileName.Trim();
        if (document.UpdatedUtc == default)
            document.UpdatedUtc = DateTimeOffset.UtcNow;

        document.Operations = document.Operations
            .Where(operation => TryNormalizeKind(operation.Kind, out _, out _))
            .Select(NormalizeOperationDocument)
            .ToList();

        document.VirtualCopies = document.VirtualCopies
            .Where(copy => !string.IsNullOrWhiteSpace(copy.Id))
            .Select(copy =>
            {
                copy.Id = copy.Id.Trim();
                copy.Name = string.IsNullOrWhiteSpace(copy.Name) ? Strings.EditVirtualCopyDefaultName : copy.Name.Trim();
                if (copy.CreatedUtc == default)
                    copy.CreatedUtc = DateTimeOffset.UtcNow;
                copy.Operations = copy.Operations
                    .Where(operation => TryNormalizeKind(operation.Kind, out _, out _))
                    .Select(NormalizeOperationDocument)
                    .ToList();
                return copy;
            })
            .DistinctBy(copy => copy.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static EditOperationDocument NormalizeOperationDocument(EditOperationDocument operation)
    {
        operation.Id = string.IsNullOrWhiteSpace(operation.Id) ? Guid.NewGuid().ToString("N") : operation.Id.Trim();
        operation.Kind = NormalizeKind(operation.Kind);
        if (operation.CreatedUtc == default)
            operation.CreatedUtc = DateTimeOffset.UtcNow;
        operation.Parameters = operation.Parameters
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .ToDictionary(
                item => item.Key.Trim(),
                item => item.Value?.Trim() ?? "",
                StringComparer.OrdinalIgnoreCase);
        operation.Label = string.IsNullOrWhiteSpace(operation.Label) ? DefaultOperationLabel(operation.Kind) : operation.Label.Trim();
        return operation;
    }

    private static IReadOnlyList<EditOperationDocument> GetOperationDocuments(EditStackDocument document, string? copyId)
    {
        if (IsMasterCopy(copyId))
            return document.Operations;
        return FindVirtualCopy(document, copyId!)?.Operations ?? [];
    }

    private static VirtualEditCopyDocument? FindVirtualCopy(EditStackDocument document, string copyId)
        => document.VirtualCopies.FirstOrDefault(copy =>
            string.Equals(copy.Id, copyId, StringComparison.OrdinalIgnoreCase));

    private static EditOperationDocument ToDocument(EditOperation operation)
        => new()
        {
            Id = operation.Id,
            Kind = NormalizeKind(operation.Kind),
            CreatedUtc = operation.CreatedUtc,
            Enabled = operation.Enabled,
            Label = operation.Label,
            Parameters = new Dictionary<string, string>(operation.Parameters, StringComparer.OrdinalIgnoreCase)
        };

    private static EditOperation FromDocument(EditOperationDocument document)
        => new(
            document.Id,
            NormalizeKind(document.Kind),
            document.CreatedUtc,
            document.Enabled,
            new Dictionary<string, string>(document.Parameters, StringComparer.OrdinalIgnoreCase),
            document.Label);

    private static VirtualEditCopy FromDocument(VirtualEditCopyDocument document)
        => new(
            document.Id,
            document.Name,
            document.CreatedUtc,
            document.Operations.Select(FromDocument).ToList());

    private static EditOperationDocument CloneOperation(EditOperationDocument operation)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = operation.Kind,
            CreatedUtc = DateTimeOffset.UtcNow,
            Enabled = operation.Enabled,
            Label = operation.Label,
            Parameters = new Dictionary<string, string>(operation.Parameters, StringComparer.OrdinalIgnoreCase)
        };

    private static IReadOnlyDictionary<string, string> NormalizeParameters(IReadOnlyDictionary<string, string>? parameters)
        => parameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : parameters
                .Where(item => !string.IsNullOrWhiteSpace(item.Key))
                .ToDictionary(
                    item => item.Key.Trim(),
                    item => item.Value?.Trim() ?? "",
                    StringComparer.OrdinalIgnoreCase);

    private static bool TryNormalizeKind(string kind, out string normalized, out string error)
    {
        normalized = NormalizeKind(kind);
        error = "";

        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = Strings.EditOperationKindRequired;
            return false;
        }

        if (normalized is RawDevelopService.OperationKind or "crop" or "resize" or "adjust" or "effects" or "auto-enhance" or "annotation" or "perspective" or "local-exposure" or "red-eye" or "retouch" or "rotate" or "straighten" or "flip-horizontal" or "flip-vertical" or FilterPluginService.OperationKind)
            return true;

        error = Strings.Format(nameof(Strings.EditOperationUnsupportedFormat), kind);
        return false;
    }

    private static string NormalizeKind(string kind)
        => (kind ?? "").Trim().ToLowerInvariant().Replace("_", "-", StringComparison.OrdinalIgnoreCase);

    private static string DefaultOperationLabel(string kind)
        => kind switch
        {
            RawDevelopService.OperationKind => Strings.EditOpLabelRawDevelop,
            "crop" => Strings.EditOpLabelCrop,
            "resize" => Strings.EditOpLabelResize,
            "adjust" => Strings.EditOpLabelAdjust,
            "effects" => Strings.EditOpLabelEffects,
            "auto-enhance" => Strings.EditOpLabelAutoEnhance,
            "annotation" => Strings.EditOpLabelAnnotations,
            "perspective" => Strings.EditOpLabelPerspective,
            "local-exposure" => Strings.EditOpLabelLocalExposure,
            "red-eye" => Strings.EditOpLabelRedEye,
            "retouch" => Strings.EditOpLabelRetouch,
            "rotate" => Strings.EditOpLabelRotate,
            "straighten" => Strings.EditOpLabelStraighten,
            "flip-horizontal" => Strings.EditOpLabelFlipHorizontal,
            "flip-vertical" => Strings.EditOpLabelFlipVertical,
            FilterPluginService.OperationKind => Strings.EditOpLabel8bfFilter,
            _ => kind
        };

    private static string NormalizeImagePath(string imagePath, bool requireExistingImage)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException(Strings.EditNoImageSelectedError, nameof(imagePath));

        var normalizedPath = Path.GetFullPath(imagePath);
        if (requireExistingImage && !File.Exists(normalizedPath))
            throw new IOException(Strings.EditSelectedImageMissing);

        return normalizedPath;
    }

    /// <summary>
    /// The sidecar the edits are read from and saved into. A "photo.xmp" counts only when it is
    /// this picture's, so a JPEG shot along with photo.cr3 never shows the RAW's edits. Saving into
    /// a photo's own "photo.xmp" keeps its rating and keywords in view (V140-339): a new
    /// "photo.jpg.xmp" would be read first from then on.
    /// </summary>
    private static string ReadSidecarPath(string imagePath)
        => SidecarCompanionFiles.SidecarPathFor(imagePath);

    // An export's provenance goes beside the file just written, under its full name.
    private static string PrimarySidecarPath(string imagePath)
        => imagePath + ".xmp";

    private static bool IsMasterCopy(string? copyId)
        => string.IsNullOrWhiteSpace(copyId) || string.Equals(copyId, MasterCopyId, StringComparison.OrdinalIgnoreCase);

    private static uint ParseUInt(IReadOnlyDictionary<string, string> parameters, string key, uint fallback)
        => parameters.TryGetValue(key, out var raw) &&
           uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static double ParseDouble(IReadOnlyDictionary<string, string> parameters, string key, double fallback)
    {
        if (!parameters.TryGetValue(key, out var raw) ||
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return fallback;
        // NumberStyles.Float takes "NaN" and "Infinity", which no turn can use.
        return double.IsFinite(parsed)
            ? parsed
            : throw new EditStackLimitException(Strings.Format(nameof(Strings.EditStackNumberNotUsableFormat), key));
    }

    private static bool ParseBool(IReadOnlyDictionary<string, string> parameters, string key, bool fallback)
        => parameters.TryGetValue(key, out var raw) && bool.TryParse(raw, out var parsed)
            ? parsed
            : fallback;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class EditStackDocument
    {
        public int SchemaVersion { get; set; }
        public string SourceFileName { get; set; } = "";
        public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public List<EditOperationDocument> Operations { get; set; } = [];
        public List<VirtualEditCopyDocument> VirtualCopies { get; set; } = [];
    }

    private sealed class EditOperationDocument
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public bool Enabled { get; set; } = true;
        public string? Label { get; set; }
        public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class VirtualEditCopyDocument
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public List<EditOperationDocument> Operations { get; set; } = [];
    }

    private sealed class ExportProvenanceDocument
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string App { get; set; } = "Images";
        public string AppVersion { get; set; } = "";
        public DateTimeOffset ExportedUtc { get; set; } = DateTimeOffset.UtcNow;
        public string SourceFileName { get; set; } = "";
        public long SourceLength { get; set; }
        public DateTime? SourceLastWriteUtc { get; set; }
        public string SourceSha256 { get; set; } = "";
        public string VirtualCopyId { get; set; } = MasterCopyId;
        public string VirtualCopyName { get; set; } = "Master";
        public List<EditOperationProvenanceDocument> Operations { get; set; } = [];
    }

    private sealed class EditOperationProvenanceDocument
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? Label { get; set; }
        public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
