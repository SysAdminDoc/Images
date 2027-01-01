using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;

namespace Images.Services;

public enum LocalModelAvailability
{
    Missing,
    Ready,
    HashMismatch,
    ManifestInvalid,
    StorageUnavailable
}

public enum LocalModelImportStatus
{
    Imported,
    HashMismatch,
    UnknownModel,
    SourceMissing,
    StorageUnavailable,
    Failed,
    Cancelled
}

public sealed record LocalModelDefinition(
    string Id,
    string DisplayName,
    string Purpose,
    string StorageGroup,
    string SourceUrl,
    string DownloadUrl,
    string License,
    string FileName,
    string ExpectedSha256,
    long ExpectedSizeBytes,
    string RuntimeContract,
    string Notes)
{
    [JsonIgnore]
    public string ExpectedSizeText => ModelManagerService.FormatBytes(ExpectedSizeBytes);
}

public sealed record LocalModelStatus(
    LocalModelDefinition Definition,
    LocalModelAvailability Availability,
    string StatusText,
    string ActionText,
    string? InstalledPath,
    string? Sha256,
    long? SizeBytes,
    DateTimeOffset? ImportedUtc)
{
    [JsonIgnore]
    public string DisplayName => Definition.DisplayName;

    public override string ToString() => $"{DisplayName}, {StatusText}";

    [JsonIgnore]
    public string Purpose => Definition.Purpose;

    [JsonIgnore]
    public string SourceUrl => Definition.SourceUrl;

    [JsonIgnore]
    public string ExpectedSha256 => Definition.ExpectedSha256;

    [JsonIgnore]
    public string SizeText => SizeBytes is null ? Definition.ExpectedSizeText : ModelManagerService.FormatBytes(SizeBytes.Value);

    /// <summary>Set for a model that no window uses yet: says so and names its command-line switch.</summary>
    [JsonIgnore]
    public string? CommandLineOnlyText => ModelManagerService.CommandLineSwitch(Definition.Id) is { } option
        ? Strings.Format(nameof(Strings.ModelManagerCommandLineOnlyFormat), option)
        : null;

    [JsonIgnore]
    public bool IsCommandLineOnly => CommandLineOnlyText is not null;

    [JsonIgnore]
    public string ImportedText => ImportedUtc is null
        ? Strings.ModelManagerNotImported
        : ImportedUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    [JsonIgnore]
    public bool CanDelete => !string.IsNullOrWhiteSpace(InstalledPath) || Availability is LocalModelAvailability.HashMismatch or LocalModelAvailability.ManifestInvalid;

    [JsonIgnore]
    public bool IsReady => Availability == LocalModelAvailability.Ready;
}

public sealed record LocalModelRuntimeStatus(
    bool WindowsMlOsCandidate,
    bool WindowsMlReferenced,
    bool OnnxDirectMlReferenced,
    string PreferredBackend,
    string StatusText,
    IReadOnlyList<MetadataFact> Rows);

public sealed record LocalModelManagerSnapshot(
    string? ModelRoot,
    LocalModelRuntimeStatus Runtime,
    IReadOnlyList<LocalModelStatus> Models)
{
    public int ReadyCount => Models.Count(model => model.IsReady);
    public int TotalCount => Models.Count;
    public string RegistrySummary => Strings.Format(nameof(Strings.ModelRegistrySummaryFormat), ReadyCount, TotalCount);
}

/// <summary>A file or folder in the models folder that no current model uses, such as the files of a retired model.</summary>
public sealed record LocalModelLeftover(string RelativePath, string FullPath, long SizeBytes)
{
    public string SizeText => ModelManagerService.FormatBytes(SizeBytes);

    public string DeleteAutomationName => Strings.Format(nameof(Strings.ModelManagerDeleteLeftoverAutomationNameFormat), RelativePath);
}

public sealed record LocalModelImportResult(
    LocalModelImportStatus Status,
    LocalModelStatus? Model,
    string Message);

public sealed record ModelValidationResult(
    bool Success,
    string Summary,
    IReadOnlyList<ModelValidationStep> Steps)
{
    public string? FirstFailureReason => Steps.FirstOrDefault(s => !s.Passed)?.Reason;
}

public sealed record ModelValidationStep(
    string Name,
    bool Passed,
    string Reason);

public sealed class ModelManagerService
{
    private const string ManifestFileName = "model-manifest.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Func<string?> _getModelRoot;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<Version> _getOsVersion;
    private readonly IReadOnlyList<LocalModelDefinition> _definitions;

    public ModelManagerService(
        Func<string?>? getModelRoot = null,
        Func<DateTimeOffset>? clock = null,
        Func<Version>? getOsVersion = null,
        IReadOnlyList<LocalModelDefinition>? definitions = null)
    {
        _getModelRoot = getModelRoot ?? (() => AppStorage.TryGetAppDirectory("models"));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _getOsVersion = getOsVersion ?? (() => Environment.OSVersion.Version);
        _definitions = definitions ?? ApprovedModels;
    }

    public static IReadOnlyList<LocalModelDefinition> ApprovedModels =>
    [
        new(
            Id: "qdrant-clip-vit-b32-text",
            DisplayName: Strings.ModelClipTextDisplayName,
            Purpose: Strings.ModelClipTextPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-text",
            DownloadUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-text/resolve/48ca1db27cb4063eb311ec2aa7f087a808112876/model.onnx",
            License: Strings.ModelMitLicense,
            FileName: "clip-vit-b32-text.onnx",
            ExpectedSha256: "4dbe762b11e36488304471e439cde89da053ad7acaddbf9e096745d142ec8d8b",
            ExpectedSizeBytes: 254_102_519,
            RuntimeContract: Strings.ModelClipTextRuntime,
            Notes: Strings.ModelClipTextNotes),
        new(
            Id: "qdrant-clip-vit-b32-tokenizer",
            DisplayName: Strings.ModelClipTokenizerDisplayName,
            Purpose: Strings.ModelClipTokenizerPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-text",
            DownloadUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-text/resolve/48ca1db27cb4063eb311ec2aa7f087a808112876/tokenizer.json",
            License: Strings.ModelMitLicense,
            FileName: "clip-vit-b32-tokenizer.json",
            ExpectedSha256: "b68d571997a1f81bf521fb73806740ddb91e4ed6666cb6e996c066bb289cf55b",
            ExpectedSizeBytes: 2_224_147,
            RuntimeContract: Strings.ModelClipTokenizerRuntime,
            Notes: Strings.ModelClipTokenizerNotes),
        new(
            Id: "qdrant-clip-vit-b32-vision",
            DisplayName: Strings.ModelClipVisionDisplayName,
            Purpose: Strings.ModelClipVisionPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-vision",
            DownloadUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-vision/resolve/e0c24ed0fa57fa3e4f97f30de74c51d944036ace/model.onnx",
            License: Strings.ModelMitLicense,
            FileName: "clip-vit-b32-vision.onnx",
            ExpectedSha256: "c68d3d9a200ddd2a8c8a5510b576d4c94d1ae383bf8b36dd8c084f94e1fb4d63",
            ExpectedSizeBytes: 351_686_194,
            RuntimeContract: Strings.ModelClipVisionRuntime,
            Notes: Strings.ModelClipVisionNotes),
        new(
            Id: "qdrant-clip-vit-b32-preprocessor",
            DisplayName: Strings.ModelClipPreprocessorDisplayName,
            Purpose: Strings.ModelClipPreprocessorPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-vision",
            DownloadUrl: "https://huggingface.co/Qdrant/clip-ViT-B-32-vision/resolve/e0c24ed0fa57fa3e4f97f30de74c51d944036ace/preprocessor_config.json",
            License: Strings.ModelMitLicense,
            FileName: "clip-vit-b32-preprocessor_config.json",
            ExpectedSha256: "ce945ef831c9972c135b5b198a03d8eeb70478cd69c0238f24caf1903a9965e6",
            ExpectedSizeBytes: 780,
            RuntimeContract: Strings.ModelClipPreprocessorRuntime,
            Notes: Strings.ModelClipPreprocessorNotes),
        new(
            Id: SigLipEmbeddingProvider.TextModelId,
            DisplayName: Strings.ModelSigLipTextDisplayName,
            Purpose: Strings.ModelSigLipTextPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX",
            DownloadUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/onnx/text_model_int8.onnx",
            License: Strings.ModelApacheLicense,
            FileName: "siglip2-base-p16-224-text-int8.onnx",
            ExpectedSha256: "3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400",
            ExpectedSizeBytes: 283_438_275,
            RuntimeContract: Strings.ModelSigLipTextRuntime,
            Notes: Strings.ModelSigLipNotes),
        new(
            Id: SigLipEmbeddingProvider.TokenizerId,
            DisplayName: Strings.ModelSigLipTokenizerDisplayName,
            Purpose: Strings.ModelSigLipTokenizerPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX",
            DownloadUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/tokenizer.model",
            License: Strings.ModelApacheLicense,
            FileName: "siglip2-base-p16-224-tokenizer.model",
            ExpectedSha256: "61a7b147390c64585d6c3543dd6fc636906c9af3865a5548f27f31aee1d4c8e2",
            ExpectedSizeBytes: 4_241_003,
            RuntimeContract: Strings.ModelSigLipTokenizerRuntime,
            Notes: Strings.ModelSigLipNotes),
        new(
            Id: SigLipEmbeddingProvider.VisionModelId,
            DisplayName: Strings.ModelSigLipVisionDisplayName,
            Purpose: Strings.ModelSigLipVisionPurpose,
            StorageGroup: "semantic",
            SourceUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX",
            DownloadUrl: "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/dedd1e35000301332db9d8d769b3c0f9d5af72ad/onnx/vision_model_fp16.onnx",
            License: Strings.ModelApacheLicense,
            FileName: "siglip2-base-p16-224-vision-fp16.onnx",
            ExpectedSha256: "a1959f7bd3993a607e48839f6d01e25b876fe76afda301b028b78eef68aabd95",
            ExpectedSizeBytes: 186_039_516,
            RuntimeContract: Strings.ModelSigLipVisionRuntime,
            Notes: Strings.ModelSigLipNotes),
        new(
            Id: "opencv-face-detection-yunet-2023mar",
            DisplayName: Strings.ModelFaceDetectionDisplayName,
            Purpose: Strings.ModelFaceDetectionPurpose,
            StorageGroup: "faces",
            SourceUrl: "https://huggingface.co/opencv/face_detection_yunet",
            DownloadUrl: "https://huggingface.co/opencv/face_detection_yunet/resolve/3cc26e7f1014a5ee5d74a42acee58bafc9d0a310/face_detection_yunet_2023mar.onnx",
            License: Strings.ModelMitLicense,
            FileName: "face_detection_yunet_2023mar.onnx",
            ExpectedSha256: "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4",
            ExpectedSizeBytes: 232_589,
            RuntimeContract: Strings.ModelFaceDetectionRuntime,
            Notes: Strings.ModelFaceDetectionNotes),
        new(
            Id: "opencv-face-recognition-sface-2021dec",
            DisplayName: Strings.ModelFaceRecognitionDisplayName,
            Purpose: Strings.ModelFaceRecognitionPurpose,
            StorageGroup: "faces",
            SourceUrl: "https://huggingface.co/opencv/face_recognition_sface",
            DownloadUrl: "https://huggingface.co/opencv/face_recognition_sface/resolve/3d7082438a6e4551e840c9b2bb60b71e8da4b524/face_recognition_sface_2021dec.onnx",
            License: Strings.ModelOpenCvLicense,
            FileName: "face_recognition_sface_2021dec.onnx",
            ExpectedSha256: "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
            ExpectedSizeBytes: 38_696_353,
            RuntimeContract: Strings.ModelFaceRecognitionRuntime,
            Notes: Strings.ModelFaceRecognitionNotes),
        new(
            Id: "opencv-object-detection-yolox-2022nov",
            DisplayName: Strings.ModelObjectDetectionDisplayName,
            Purpose: Strings.ModelObjectDetectionPurpose,
            StorageGroup: "objects",
            SourceUrl: "https://huggingface.co/opencv/object_detection_yolox",
            DownloadUrl: "https://huggingface.co/opencv/object_detection_yolox/resolve/78c368f74ce73ee28fc7a1be418a598c71b58b52/object_detection_yolox_2022nov.onnx",
            License: Strings.ModelOpenCvLicense,
            FileName: "object_detection_yolox_2022nov.onnx",
            ExpectedSha256: "c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063",
            ExpectedSizeBytes: 35_858_002,
            RuntimeContract: Strings.ModelObjectDetectionRuntime,
            Notes: Strings.ModelObjectDetectionNotes),
        new(
            Id: "fachuan-orientation-convnextv2-2026jun",
            DisplayName: Strings.ModelOrientationDisplayName,
            Purpose: Strings.ModelOrientationPurpose,
            StorageGroup: "orientation",
            SourceUrl: "https://huggingface.co/Fachuan/orientation-classifier",
            DownloadUrl: "https://huggingface.co/Fachuan/orientation-classifier/resolve/f21ab96006ad10e6388024751d1b829f5b8ab2c9/fachuan-orientation-classifier.onnx",
            License: Strings.ModelMitLicense,
            FileName: "fachuan-orientation-classifier.onnx",
            ExpectedSha256: "50ec8fd24fb08e23aaac8ae657f2756c9251b5f052b00a1e3af8c128e4796b54",
            ExpectedSizeBytes: 13_671_697,
            RuntimeContract: Strings.ModelOrientationRuntime,
            Notes: Strings.ModelOrientationNotes),
        new(
            Id: "idealo-nima-mobilenet-aesthetic",
            DisplayName: Strings.ModelAestheticDisplayName,
            Purpose: Strings.ModelAestheticPurpose,
            StorageGroup: "aesthetic",
            SourceUrl: "https://github.com/idealo/image-quality-assessment",
            DownloadUrl: "https://raw.githubusercontent.com/SysAdminDoc/Images/4b7be8b54cb0969cc5e826f8c17557211de84358/models/nima/idealo-nima-mobilenet-aesthetic.onnx",
            License: Strings.ModelApacheLicense,
            FileName: "idealo-nima-mobilenet-aesthetic.onnx",
            ExpectedSha256: AestheticScoringService.ArtifactSha256,
            ExpectedSizeBytes: 12_842_033,
            RuntimeContract: Strings.ModelAestheticRuntime,
            Notes: Strings.ModelAestheticNotes),
        new(
            Id: "csail-places365-resnet18",
            DisplayName: Strings.ModelSceneDisplayName,
            Purpose: Strings.ModelScenePurpose,
            StorageGroup: "scenes",
            SourceUrl: "https://github.com/CSAILVision/places365",
            DownloadUrl: "https://raw.githubusercontent.com/SysAdminDoc/Images/f064916ab8abb4816fc65b1d1b6bf1624466e6a9/models/places365/places365-resnet18.onnx",
            License: Strings.ModelPlacesLicense,
            FileName: "places365-resnet18.onnx",
            ExpectedSha256: SceneClassificationService.ArtifactSha256,
            ExpectedSizeBytes: 45_445_531,
            RuntimeContract: Strings.ModelSceneRuntime,
            Notes: Strings.ModelSceneNotes),
        new(
            Id: SafetyClassificationService.ModelId,
            DisplayName: Strings.ModelSafetyDisplayName,
            Purpose: Strings.ModelSafetyPurpose,
            StorageGroup: "safety",
            SourceUrl: "https://huggingface.co/Marqo/nsfw-image-detection-384",
            DownloadUrl: "https://raw.githubusercontent.com/SysAdminDoc/Images/88c18181b5fb84801851e974aea35dea7eed907c/models/safety/marqo-nsfw-image-detection-384.onnx",
            License: Strings.ModelApacheLicense,
            FileName: "marqo-nsfw-image-detection-384.onnx",
            ExpectedSha256: SafetyClassificationService.ArtifactSha256,
            ExpectedSizeBytes: 22_489_929,
            RuntimeContract: Strings.ModelSafetyRuntime,
            Notes: Strings.ModelSafetyNotes)
    ];

    public LocalModelManagerSnapshot GetSnapshot()
    {
        var root = TryGetModelRoot();
        var runtime = InspectRuntime();
        var models = _definitions
            .Select(definition => InspectModel(root, definition))
            .ToArray();

        return new LocalModelManagerSnapshot(root, runtime, models);
    }

    /// <summary>
    /// Copies <paramref name="sourcePath"/> next to the installed model while hashing it, and
    /// swaps it in with one move only when the hash matches. A mismatch, a cancel or an IO error
    /// leaves the installed model and its manifest as they were.
    /// </summary>
    public LocalModelImportResult ImportLocalModel(
        string modelId,
        string sourcePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var definition = _definitions.FirstOrDefault(item => item.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
        {
            return new LocalModelImportResult(
                LocalModelImportStatus.UnknownModel,
                null,
                Strings.ModelDefinitionNotApproved);
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return new LocalModelImportResult(
                LocalModelImportStatus.SourceMissing,
                null,
                Strings.ModelChooseExistingFile);
        }

        var root = TryGetModelRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            return new LocalModelImportResult(
                LocalModelImportStatus.StorageUnavailable,
                null,
                Strings.ModelManagerStorageNotAvailable);
        }

        string? temp = null;
        try
        {
            var directory = ModelDirectory(root, definition);
            Directory.CreateDirectory(directory);
            var destination = Path.Combine(directory, definition.FileName);
            if (!SamePath(sourcePath, destination))
                temp = Path.Combine(directory, ".import-" + Guid.NewGuid().ToString("N") + ".tmp");

            // The bytes that are hashed are the bytes that get installed.
            var sha256 = CopyAndHash(sourcePath, temp, progress, cancellationToken);
            if (!sha256.Equals(definition.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return new LocalModelImportResult(
                    LocalModelImportStatus.HashMismatch,
                    InspectModel(root, definition),
                    Strings.Format(
                        nameof(Strings.ModelImportedHashMismatchFormat),
                        definition.DisplayName,
                        definition.ExpectedSha256.ToLowerInvariant(),
                        sha256));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (temp is not null)
            {
                File.Move(temp, destination, overwrite: true);
                temp = null;
            }

            var info = new FileInfo(destination);
            WriteManifest(directory, new LocalModelManifest(
                definition.Id,
                definition.FileName,
                destination,
                sha256,
                info.Length,
                _clock(),
                LocalModelAvailability.Ready,
                ToOffset(info.LastWriteTimeUtc)));

            return new LocalModelImportResult(
                LocalModelImportStatus.Imported,
                InspectModel(root, definition),
                Strings.Format(nameof(Strings.ModelImportedVerifiedFormat), definition.DisplayName));
        }
        catch (OperationCanceledException)
        {
            return new LocalModelImportResult(
                LocalModelImportStatus.Cancelled,
                InspectModel(root, definition),
                Strings.ModelImportCancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return new LocalModelImportResult(
                LocalModelImportStatus.Failed,
                InspectModel(root, definition),
                Strings.Format(nameof(Strings.ModelImportFailedFormat), ex.Message));
        }
        finally
        {
            if (temp is not null)
                TryDelete(temp);
        }
    }

    private static string CopyAndHash(
        string sourcePath,
        string? destinationPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        const int BufferSize = 1 << 20;
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
        using var target = destinationPath is null
            ? null
            : new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        var total = Math.Max(1L, source.Length);
        long done = 0;
        var lastPercent = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;

            target?.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
            done += read;
            var percent = (int)(done * 100 / total);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                progress?.Report(Math.Min(1d, done / (double)total));
            }
        }

        target?.Flush(flushToDisk: true);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public bool DeleteLocalModel(string modelId, out string message)
    {
        var definition = _definitions.FirstOrDefault(item => item.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
        {
            message = Strings.ModelDefinitionNotApproved;
            return false;
        }

        var root = TryGetModelRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            message = Strings.ModelManagerStorageNotAvailable;
            return false;
        }

        try
        {
            var directory = ModelDirectory(root, definition);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);

            message = Strings.Format(nameof(Strings.ModelRemovedFormat), definition.DisplayName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            message = Strings.Format(nameof(Strings.ModelDeleteFailedFormat), ex.Message);
            return false;
        }
    }

    public string? GetModelRoot() => TryGetModelRoot();

    /// <summary>
    /// Lists what sits in the models folder but belongs to no current model: a storage group
    /// folder no model uses (the retired LaMa repair models lived in <c>inpaint</c>), a model folder
    /// inside a current group, or a loose file. Links are listed but never followed.
    /// </summary>
    public IReadOnlyList<LocalModelLeftover> GetLeftoverFiles()
    {
        var root = TryGetModelRoot();
        if (string.IsNullOrWhiteSpace(root))
            return [];

        try
        {
            if (!Directory.Exists(root))
                return [];

            var groups = _definitions
                .GroupBy(definition => SafePathSegment(definition.StorageGroup), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(definition => definition.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);

            var leftovers = new List<LocalModelLeftover>();
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo directory
                    && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && groups.TryGetValue(directory.Name, out var modelIds))
                {
                    foreach (var child in directory.EnumerateFileSystemInfos())
                    {
                        if (child is DirectoryInfo && modelIds.Contains(child.Name))
                            continue;

                        leftovers.Add(Leftover(root, child));
                    }

                    continue;
                }

                leftovers.Add(Leftover(root, entry));
            }

            return leftovers
                .OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    /// <summary>
    /// Deletes one entry that <see cref="GetLeftoverFiles"/> lists. Anything else, a current
    /// model's folder or a path outside the models folder included, is refused.
    /// </summary>
    public bool DeleteLeftoverFile(string relativePath, out string message)
    {
        var leftover = GetLeftoverFiles()
            .FirstOrDefault(item => item.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase));
        if (leftover is null)
        {
            message = Strings.ModelLeftoverNotListed;
            return false;
        }

        try
        {
            var info = new FileInfo(leftover.FullPath);
            if (info.Attributes.HasFlag(FileAttributes.Directory))
                Directory.Delete(leftover.FullPath, recursive: !info.Attributes.HasFlag(FileAttributes.ReparsePoint));
            else
                File.Delete(leftover.FullPath);

            message = Strings.Format(nameof(Strings.ModelLeftoverRemovedFormat), leftover.RelativePath, leftover.SizeText);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            message = Strings.Format(nameof(Strings.ModelDeleteFailedFormat), ex.Message);
            return false;
        }
    }

    private static LocalModelLeftover Leftover(string root, FileSystemInfo entry)
        => new(Path.GetRelativePath(root, entry.FullName), entry.FullName, SizeOf(entry));

    private static long SizeOf(FileSystemInfo entry)
    {
        if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return 0;

        if (entry is FileInfo file)
            return file.Length;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        return ((DirectoryInfo)entry).EnumerateFiles("*", options).Sum(file => file.Length);
    }

    public ModelValidationResult ValidateClipPipeline()
    {
        var steps = new List<ModelValidationStep>();

        var root = TryGetModelRoot();
        var textDef = _definitions.FirstOrDefault(d => d.Id == "qdrant-clip-vit-b32-text");
        var visionDef = _definitions.FirstOrDefault(d => d.Id == "qdrant-clip-vit-b32-vision");
        var tokenizerDef = _definitions.FirstOrDefault(d => d.Id == "qdrant-clip-vit-b32-tokenizer");
        var preprocessorDef = _definitions.FirstOrDefault(d => d.Id == "qdrant-clip-vit-b32-preprocessor");

        if (textDef is null || visionDef is null || tokenizerDef is null || preprocessorDef is null)
            return new ModelValidationResult(false, Strings.ModelClipDefinitionsMissing, steps);

        var textModel = InspectModel(root, textDef);
        steps.Add(new(Strings.ModelValidationTextModel, textModel.IsReady,
            textModel.IsReady ? Strings.ModelValidationReady : Strings.Format(nameof(Strings.ModelValidationNotAvailableFormat), textModel.StatusText)));

        var visionModel = InspectModel(root, visionDef);
        steps.Add(new(Strings.ModelValidationVisionModel, visionModel.IsReady,
            visionModel.IsReady ? Strings.ModelValidationReady : Strings.Format(nameof(Strings.ModelValidationNotAvailableFormat), visionModel.StatusText)));

        var tokenizer = InspectModel(root, tokenizerDef);
        steps.Add(new(Strings.ModelValidationTokenizer, tokenizer.IsReady,
            tokenizer.IsReady ? Strings.ModelValidationReady : Strings.Format(nameof(Strings.ModelValidationNotAvailableFormat), tokenizer.StatusText)));

        var preprocessor = InspectModel(root, preprocessorDef);
        steps.Add(new(Strings.ModelValidationPreprocessor, preprocessor.IsReady,
            preprocessor.IsReady ? Strings.ModelValidationReady : Strings.Format(nameof(Strings.ModelValidationNotAvailableFormat), preprocessor.StatusText)));

        if (steps.Any(s => !s.Passed))
        {
            return new ModelValidationResult(false,
                Strings.Format(nameof(Strings.ModelValidationMissingFilesFormat), steps.Count(s => !s.Passed), 4),
                steps);
        }

        try
        {
            var tokenizerObj = ClipTokenizer.Load(tokenizer.InstalledPath!);
            var tokens = tokenizerObj.Encode("test validation input");
            steps.Add(new(Strings.ModelValidationTokenizerEncode, tokens.Length > 0,
                tokens.Length > 0
                    ? Strings.Format(nameof(Strings.ModelValidationEncodedTokensFormat), tokens.Length)
                    : Strings.ModelValidationTokenizerEmpty));
        }
        catch (Exception ex)
        {
            steps.Add(new(Strings.ModelValidationTokenizerEncode, false, Strings.Format(nameof(Strings.ModelValidationFailedFormat), ex.Message)));
            return new ModelValidationResult(false, Strings.Format(nameof(Strings.ModelValidationTokenizerFailedFormat), ex.Message), steps);
        }

        try
        {
            ClipImagePreprocessor.Load(preprocessor.InstalledPath!);
            steps.Add(new(Strings.ModelValidationPreprocessorLoad, true, Strings.ModelValidationConfigParsed));
        }
        catch (Exception ex)
        {
            steps.Add(new(Strings.ModelValidationPreprocessorLoad, false, Strings.Format(nameof(Strings.ModelValidationFailedFormat), ex.Message)));
            return new ModelValidationResult(false, Strings.Format(nameof(Strings.ModelValidationPreprocessorFailedFormat), ex.Message), steps);
        }

        try
        {
            var provider = ClipEmbeddingProvider.TryCreate(this);
            if (provider is null)
            {
                steps.Add(new(Strings.ModelValidationOnnxSession, false, Strings.ModelValidationProviderNull));
                return new ModelValidationResult(false, Strings.ModelValidationProviderFailed, steps);
            }

            steps.Add(new(Strings.ModelValidationOnnxSession, true, Strings.ModelValidationSessionsCreated));

            var textEmbed = provider.EmbedText("test");
            var textOk = textEmbed.Count > 0 && textEmbed.Any(v => Math.Abs(v) > 0.000001f);
            steps.Add(new(Strings.ModelValidationTextEmbedding, textOk,
                textOk
                    ? Strings.Format(nameof(Strings.ModelValidationVectorFormat), textEmbed.Count)
                    : Strings.ModelValidationEmptyEmbedding));

            provider.Dispose();
        }
        catch (Exception ex)
        {
            steps.Add(new(Strings.ModelValidationOnnxInference, false, Strings.Format(nameof(Strings.ModelValidationFailedFormat), ex.Message)));
            return new ModelValidationResult(false, Strings.Format(nameof(Strings.ModelValidationInferenceFailedFormat), ex.Message), steps);
        }

        return new ModelValidationResult(true,
            Strings.Format(nameof(Strings.ModelValidationSuccessFormat), steps.Count), steps);
    }

    private LocalModelRuntimeStatus InspectRuntime()
    {
        var osVersion = _getOsVersion();
        var windowsMlOsCandidate = OperatingSystem.IsWindows() && osVersion >= new Version(10, 0, 26100);
        // This build has a compile-time package reference; assembly-load timing is not a reliable
        // readiness signal because the WinRT projection is loaded lazily by the catalog probe.
        var windowsMlReferenced = true;
        var onnxDirectMlReferenced = IsAssemblyLoaded("Microsoft.ML.OnnxRuntime");
        var providerLabel = OnnxRuntimeService.ProviderDetail;
        var preferred = OnnxRuntimeService.AvailablePaths.FirstOrDefault()?.DetailLabel ?? Strings.ModelRuntimeUnavailable;
        var status = windowsMlReferenced && OnnxRuntimeService.WindowsMlCatalogAvailable
            ? Strings.ModelRuntimeWindowsMlReferenced
            : Strings.Format(
                windowsMlReferenced
                    ? nameof(Strings.ModelRuntimeActiveProviderWindowsMlFormat)
                    : nameof(Strings.ModelRuntimeActiveProviderOnnxFormat),
                providerLabel);

        var rows = new[]
        {
            new MetadataFact(Strings.ModelRuntimeActiveProvider, providerLabel),
            new MetadataFact(Strings.ModelRuntimePreferred, preferred),
            new MetadataFact(
                Strings.ModelRuntimeWindowsMlOs,
                windowsMlOsCandidate ? Strings.ModelRuntimeWindowsMlOsCandidate : Strings.ModelRuntimeWindowsMlOsNotCandidate),
            new MetadataFact(
                Strings.ModelRuntimeWindowsMlReference,
                windowsMlReferenced ? Strings.ModelRuntimeReferenced : Strings.ModelRuntimeNotReferenced),
            new MetadataFact(
                Strings.ModelRuntimeOnnxDirectMlReference,
                onnxDirectMlReferenced ? Strings.ModelRuntimeReferenced : Strings.ModelRuntimeNotReferenced)
        };

        return new LocalModelRuntimeStatus(
            windowsMlOsCandidate,
            windowsMlReferenced,
            onnxDirectMlReferenced,
            preferred,
            status,
            rows);
    }

    private LocalModelStatus InspectModel(string? root, LocalModelDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return new LocalModelStatus(
                definition,
                LocalModelAvailability.StorageUnavailable,
                Strings.ModelStorageUnavailable,
                Strings.ModelStorageFixAction,
                null,
                null,
                null,
                null);
        }

        var directory = ModelDirectory(root, definition);
        var manifestPath = Path.Combine(directory, ManifestFileName);
        var modelPath = Path.Combine(directory, definition.FileName);

        if (!File.Exists(modelPath))
        {
            return new LocalModelStatus(
                definition,
                LocalModelAvailability.Missing,
                Strings.ModelNotImportedStatus,
                Strings.ModelImportAction,
                null,
                null,
                null,
                null);
        }

        try
        {
            var manifest = ReadManifest(manifestPath);
            var sha256 = manifest?.Sha256;
            var size = manifest?.SizeBytes;
            var imported = manifest?.ImportedUtc;
            var info = new FileInfo(modelPath);
            var modifiedUtc = ToOffset(info.LastWriteTimeUtc);
            var refreshManifest = false;

            // The manifest hash was computed at import time; if the file has
            // drifted since (truncated write, disk error, manual replacement),
            // trusting it would report "SHA-256 verified" for corrupt bytes.
            // Size and mtime probes are near-free; rehash on drift.
            if (!string.IsNullOrWhiteSpace(sha256) && size is not null &&
                (info.Length != size.Value || !SameModifiedUtc(manifest?.ModifiedUtc, modifiedUtc)))
            {
                sha256 = null;
                refreshManifest = true;
            }

            if (string.IsNullOrWhiteSpace(sha256))
            {
                sha256 = ComputeSha256(modelPath);
                info.Refresh();
                size = info.Length;
                modifiedUtc = ToOffset(info.LastWriteTimeUtc);
                refreshManifest = manifest is not null;
            }

            var availability = sha256.Equals(definition.ExpectedSha256, StringComparison.OrdinalIgnoreCase)
                ? LocalModelAvailability.Ready
                : LocalModelAvailability.HashMismatch;
            if (refreshManifest)
            {
                TryWriteManifest(directory, new LocalModelManifest(
                    definition.Id,
                    definition.FileName,
                    modelPath,
                    sha256,
                    size.GetValueOrDefault(info.Length),
                    imported ?? _clock(),
                    availability,
                    modifiedUtc));
            }

            return new LocalModelStatus(
                definition,
                availability,
                availability == LocalModelAvailability.Ready
                    ? Strings.ModelImportedVerifiedStatus
                    : Strings.ModelImportedHashMismatchStatus,
                availability == LocalModelAvailability.Ready
                    ? Strings.ModelReadyAction
                    : Strings.ModelHashMismatchAction,
                modelPath,
                sha256,
                size,
                imported);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            return new LocalModelStatus(
                definition,
                LocalModelAvailability.ManifestInvalid,
                Strings.ModelMetadataUnreadable,
                Strings.ModelReimportAction,
                modelPath,
                null,
                null,
                null);
        }
    }

    private string? TryGetModelRoot()
    {
        try
        {
            return _getModelRoot();
        }
        catch
        {
            return null;
        }
    }

    private static string ModelDirectory(string root, LocalModelDefinition definition)
        => Path.Combine(root, SafePathSegment(definition.StorageGroup), definition.Id);

    private static string SafePathSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "general";

        var segment = string.Join(
            "_",
            value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return string.IsNullOrWhiteSpace(segment) ? "general" : segment;
    }

    private static void WriteManifest(string directory, LocalModelManifest manifest)
        => File.WriteAllText(
            Path.Combine(directory, ManifestFileName),
            JsonSerializer.Serialize(manifest, JsonOptions));

    private static void TryWriteManifest(string directory, LocalModelManifest manifest)
    {
        try
        {
            WriteManifest(directory, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            // The model status still reflects the freshly computed hash.
        }
    }

    private static LocalModelManifest? ReadManifest(string path)
    {
        if (!File.Exists(path))
            return null;

        var json = BoundedTextFileReader.ReadUtf8(
            path,
            BoundedTextFileReader.MaxServiceMetadataBytes,
            Strings.ModelManifestLabel);
        return JsonSerializer.Deserialize<LocalModelManifest>(json, JsonOptions);
    }

    private static bool IsAssemblyLoaded(string name)
        => AppDomain.CurrentDomain.GetAssemblies()
            .Any(assembly => assembly.GetName().Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true);

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static DateTimeOffset ToOffset(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return new DateTimeOffset(normalized);
    }

    private static bool SameModifiedUtc(DateTimeOffset? cached, DateTimeOffset disk)
        => cached is not null && cached.Value.ToUniversalTime().Ticks == disk.ToUniversalTime().Ticks;

    /// <summary>The command-line switch for a model only the command line uses; null when a window uses it.</summary>
    public static string? CommandLineSwitch(string modelId) => modelId switch
    {
        ObjectDetectionService.ModelId => "--object-detect",
        OrientationSuggestionService.ModelId => "--orientation-suggest",
        AestheticScoringService.ModelId => "--aesthetic-score",
        SceneClassificationService.ModelId => "--scene-classify",
        SafetyClassificationService.ModelId => "--safety-classify",
        _ => null,
    };

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return index == 0
            ? $"{bytes} {units[index]}"
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[index]}");
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return left.Equals(right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort import-temp cleanup.
        }
    }

    private sealed record LocalModelManifest(
        string ModelId,
        string FileName,
        string InstalledPath,
        string Sha256,
        long SizeBytes,
        DateTimeOffset ImportedUtc,
        LocalModelAvailability Availability,
        DateTimeOffset? ModifiedUtc = null);
}
