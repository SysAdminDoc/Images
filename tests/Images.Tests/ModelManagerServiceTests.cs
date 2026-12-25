using System.IO;
using System.Security.Cryptography;
using Images.Services;

namespace Images.Tests;

public sealed class ModelManagerServiceTests
{
    [Fact]
    public void Snapshot_ListsApprovedModelsAndRuntimeStatus()
    {
        using var temp = TestDirectory.Create();
        var service = new ModelManagerService(
            () => temp.Path,
            getOsVersion: () => new Version(10, 0, 26100));

        var snapshot = service.GetSnapshot();

        Assert.Equal(temp.Path, snapshot.ModelRoot);
        Assert.True(snapshot.Runtime.WindowsMlOsCandidate);
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "opencv-face-detection-yunet-2023mar");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "opencv-face-recognition-sface-2021dec");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "opencv-object-detection-yolox-2022nov");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "fachuan-orientation-convnextv2-2026jun");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "idealo-nima-mobilenet-aesthetic");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == "csail-places365-resnet18");
        Assert.Contains(snapshot.Models, model => model.Definition.Id == SafetyClassificationService.ModelId);
        Assert.All(snapshot.Models, model => Assert.Equal(LocalModelAvailability.Missing, model.Availability));
    }

    /// <summary>
    /// The route from something a user can start (a menu command or a command-line switch) to each
    /// approved model: every file must contain its text. A model that nothing reaches has no route
    /// to write down, so it can't be offered.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (string File, string Text)[]> ModelFeatureRoutes =
        new Dictionary<string, (string File, string Text)[]>(StringComparer.Ordinal)
        {
            ["qdrant-clip-vit-b32-text"] = SemanticSearchRoute(nameof(ClipEmbeddingProvider.TextModelId)),
            ["qdrant-clip-vit-b32-vision"] = SemanticSearchRoute(nameof(ClipEmbeddingProvider.VisionModelId)),
            ["qdrant-clip-vit-b32-tokenizer"] = SemanticSearchRoute(nameof(ClipEmbeddingProvider.TokenizerId)),
            ["qdrant-clip-vit-b32-preprocessor"] = SemanticSearchRoute(nameof(ClipEmbeddingProvider.PreprocessorId)),
            ["siglip2-base-p16-224-text-int8"] = SigLipRoute(nameof(SigLipEmbeddingProvider.TextModelId)),
            ["siglip2-base-p16-224-vision-fp16"] = SigLipRoute(nameof(SigLipEmbeddingProvider.VisionModelId)),
            ["siglip2-base-p16-224-tokenizer"] = SigLipRoute(nameof(SigLipEmbeddingProvider.TokenizerId)),
            ["opencv-face-detection-yunet-2023mar"] = FaceReviewRoute("FaceDetectionService", nameof(FaceDetectionService.YuNetModelId)),
            ["opencv-face-recognition-sface-2021dec"] = FaceReviewRoute("FaceRecognitionService", nameof(FaceRecognitionService.SFaceModelId)),
            ["opencv-object-detection-yolox-2022nov"] = CommandLineRoute("ObjectCli", "ObjectDetectionService"),
            ["fachuan-orientation-convnextv2-2026jun"] = CommandLineRoute("OrientationCli", "OrientationSuggestionService"),
            ["idealo-nima-mobilenet-aesthetic"] = CommandLineRoute("AestheticCli", "AestheticScoringService"),
            ["csail-places365-resnet18"] = CommandLineRoute("SceneCli", "SceneClassificationService"),
            ["marqo-nsfw-image-detection-384"] = CommandLineRoute("SafetyCli", "SafetyClassificationService"),
        };

    private static (string File, string Text)[] SemanticSearchRoute(string idConstant) =>
    [
        ("MainWindow.xaml", "{Binding OpenSemanticSearchCommand}"),
        ("ViewModels/MainViewModel.cs", "new Images.SemanticSearchWindow"),
        ("SemanticSearchWindow.xaml.cs", "new SemanticSearchService("),
        ("Services/SemanticSearchService.cs", "ClipEmbeddingProvider."),
        ("Services/ClipEmbeddingProvider.cs", $"m.Definition.Id == {idConstant}"),
    ];

    private static (string File, string Text)[] SigLipRoute(string idConstant) =>
    [
        ("MainWindow.xaml", "{Binding OpenSemanticSearchCommand}"),
        ("ViewModels/MainViewModel.cs", "new Images.SemanticSearchWindow"),
        ("SemanticSearchWindow.xaml.cs", "SemanticSearchService.SigLipModelChoice"),
        ("Services/SemanticSearchService.cs", "SigLipEmbeddingProvider.TryCreate()"),
        ("Services/SigLipEmbeddingProvider.cs", $"m.Definition.Id == {idConstant}"),
    ];

    private static (string File, string Text)[] FaceReviewRoute(string service, string idConstant) =>
    [
        ("MainWindow.xaml", "{Binding OpenFaceReviewCommand}"),
        ("ViewModels/MainViewModel.cs", "new Images.FaceReviewWindow"),
        ("FaceReviewWindow.xaml.cs", "FaceReviewService"),
        ("Services/FaceReviewService.cs", "FaceRecognitionService"),
        ($"Services/{service}.cs", $"item.Definition.Id == {idConstant}"),
    ];

    private static (string File, string Text)[] CommandLineRoute(string cli, string service) =>
    [
        ("App.xaml.cs", $"{cli}.Run(e.Args)"),
        ($"Services/{cli}.cs", service),
        ($"Services/{service}.cs", "item.Definition.Id == ModelId"),
    ];

    [Fact]
    public void EveryApprovedModel_IsUsedByAFeatureAUserCanReach()
    {
        Assert.Equal(
            ModelFeatureRoutes.Keys.Order(StringComparer.Ordinal),
            ModelManagerService.ApprovedModels.Select(model => model.Id).Order(StringComparer.Ordinal));

        var sourceRoot = Path.Combine(RepositoryRoot(), "src", "Images");
        foreach (var (modelId, route) in ModelFeatureRoutes)
        {
            foreach (var (file, text) in route)
            {
                Assert.True(
                    File.ReadAllText(Path.Combine(sourceRoot, file)).Contains(text, StringComparison.Ordinal),
                    $"{modelId} is no longer reachable: {file} doesn't contain '{text}'.");
            }
        }
    }

    [Theory]
    [InlineData("opencv-object-detection-yolox-2022nov", "ObjectCli", "--object-detect")]
    [InlineData("fachuan-orientation-convnextv2-2026jun", "OrientationCli", "--orientation-suggest")]
    [InlineData("idealo-nima-mobilenet-aesthetic", "AestheticCli", "--aesthetic-score")]
    [InlineData("csail-places365-resnet18", "SceneCli", "--scene-classify")]
    [InlineData("marqo-nsfw-image-detection-384", "SafetyCli", "--safety-classify")]
    public void CommandLineOnlyModels_SaySoInModelManagerAndNameTheirSwitch(string modelId, string cli, string option)
    {
        static LocalModelStatus StatusOf(string id) => new(
            ModelManagerService.ApprovedModels.Single(model => model.Id == id),
            LocalModelAvailability.Missing,
            "",
            "",
            null,
            null,
            null,
            null);

        Assert.Contains($"Images.exe {option} ", StatusOf(modelId).CommandLineOnlyText);
        Assert.Contains($"\"{option}\"", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Images", "Services", cli + ".cs")));
        Assert.Null(StatusOf("opencv-face-detection-yunet-2023mar").CommandLineOnlyText);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }

    [Fact]
    public void ApprovedSceneModel_IsArtifactCommitSizeAndHashPinned()
    {
        var model = Assert.Single(ModelManagerService.ApprovedModels,
            item => item.Id == "csail-places365-resnet18");

        Assert.Contains("f064916ab8abb4816fc65b1d1b6bf1624466e6a9", model.DownloadUrl, StringComparison.Ordinal);
        Assert.Equal(45_445_531, model.ExpectedSizeBytes);
        Assert.Equal(SceneClassificationService.ArtifactSha256, model.ExpectedSha256);
        Assert.Contains("CC BY", model.License, StringComparison.Ordinal);
    }

    [Fact]
    public void ApprovedSafetyModel_IsArtifactCommitSizeAndHashPinned()
    {
        var model = Assert.Single(ModelManagerService.ApprovedModels,
            item => item.Id == SafetyClassificationService.ModelId);

        Assert.Contains("88c18181b5fb84801851e974aea35dea7eed907c", model.DownloadUrl, StringComparison.Ordinal);
        Assert.Equal(22_489_929, model.ExpectedSizeBytes);
        Assert.Equal(SafetyClassificationService.ArtifactSha256, model.ExpectedSha256);
        Assert.Contains("Apache", model.License, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApprovedAestheticModel_IsArtifactCommitSizeAndHashPinned()
    {
        var model = Assert.Single(ModelManagerService.ApprovedModels,
            item => item.Id == "idealo-nima-mobilenet-aesthetic");

        Assert.Contains("4b7be8b54cb0969cc5e826f8c17557211de84358", model.DownloadUrl, StringComparison.Ordinal);
        Assert.Equal(12_842_033, model.ExpectedSizeBytes);
        Assert.Equal(AestheticScoringService.ArtifactSha256, model.ExpectedSha256);
        Assert.Contains("Apache", model.License, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApprovedOrientationModel_IsRevisionSizeAndHashPinned()
    {
        var model = Assert.Single(ModelManagerService.ApprovedModels,
            item => item.Id == "fachuan-orientation-convnextv2-2026jun");

        Assert.Contains("f21ab96006ad10e6388024751d1b829f5b8ab2c9", model.DownloadUrl, StringComparison.Ordinal);
        Assert.Equal(13_671_697, model.ExpectedSizeBytes);
        Assert.Equal("50ec8fd24fb08e23aaac8ae657f2756c9251b5f052b00a1e3af8c128e4796b54", model.ExpectedSha256);
        Assert.Contains("MIT", model.License, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApprovedFaceModels_PinReviewedOpenCvArtifacts()
    {
        var yunet = Assert.Single(ModelManagerService.ApprovedModels,
            model => model.Id == "opencv-face-detection-yunet-2023mar");
        var sface = Assert.Single(ModelManagerService.ApprovedModels,
            model => model.Id == "opencv-face-recognition-sface-2021dec");

        Assert.Equal(232_589, yunet.ExpectedSizeBytes);
        Assert.Equal("8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4", yunet.ExpectedSha256);
        Assert.Contains("3cc26e7f1014a5ee5d74a42acee58bafc9d0a310", yunet.DownloadUrl, StringComparison.Ordinal);
        Assert.Equal(38_696_353, sface.ExpectedSizeBytes);
        Assert.Equal("0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79", sface.ExpectedSha256);
        Assert.Contains("3d7082438a6e4551e840c9b2bb60b71e8da4b524", sface.DownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void ApprovedObjectModel_PinsReviewedOpenCvYoloXArtifact()
    {
        var model = Assert.Single(ModelManagerService.ApprovedModels,
            item => item.Id == "opencv-object-detection-yolox-2022nov");

        Assert.Equal(35_858_002, model.ExpectedSizeBytes);
        Assert.Equal("c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063", model.ExpectedSha256);
        Assert.Contains("78c368f74ce73ee28fc7a1be418a598c71b58b52", model.DownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportLocalModel_WhenHashMatchesMarksModelReady()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var definition = TestDefinition(expectedSha256: Sha256(source));
        var service = CreateService(temp.Path, definition);

        var result = service.ImportLocalModel(definition.Id, source);

        Assert.Equal(LocalModelImportStatus.Imported, result.Status);
        Assert.NotNull(result.Model);
        Assert.True(result.Model.IsReady);
        Assert.True(File.Exists(result.Model.InstalledPath));
        Assert.Equal(Sha256(source), result.Model.Sha256);
    }

    [Fact]
    public void ImportLocalModel_WhenHashDiffers_LeavesTheReadyModelAndManifestAlone()
    {
        // Replaces the old "keeps the mismatched file" test: a wrong pick must no longer replace a working model.
        using var temp = TestDirectory.Create();
        var good = Path.Combine(temp.Path, "good.onnx");
        var wrong = Path.Combine(temp.Path, "wrong.onnx");
        File.WriteAllText(good, "model-data");
        File.WriteAllText(wrong, "different-model-data");
        var definition = TestDefinition(expectedSha256: Sha256(good));
        var service = CreateService(temp.Path, definition);
        var installed = service.ImportLocalModel(definition.Id, good).Model!.InstalledPath!;
        var manifestPath = Path.Combine(temp.Path, "test", definition.Id, "model-manifest.json");
        var manifestBefore = File.ReadAllBytes(manifestPath);

        var result = service.ImportLocalModel(definition.Id, wrong);

        Assert.Equal(LocalModelImportStatus.HashMismatch, result.Status);
        Assert.Contains(Sha256(good), result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Sha256(wrong), result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.Model!.IsReady);
        Assert.Equal("model-data", File.ReadAllText(installed));
        Assert.Equal(manifestBefore, File.ReadAllBytes(manifestPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(installed)!, ".import-*"));
    }

    [Fact]
    public void ImportLocalModel_CancelDuringCopy_KeepsTheModelAndLeavesNoTempFile()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var definition = TestDefinition(expectedSha256: Sha256(source));
        var service = CreateService(temp.Path, definition);
        var installed = service.ImportLocalModel(definition.Id, source).Model!.InstalledPath!;
        using var cts = new CancellationTokenSource();

        var result = service.ImportLocalModel(definition.Id, source, new CancelOnReport(cts), cts.Token);

        Assert.Equal(LocalModelImportStatus.Cancelled, result.Status);
        Assert.True(result.Model!.IsReady);
        Assert.Equal("model-data", File.ReadAllText(installed));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(installed)!, ".import-*"));
    }

    private sealed class CancelOnReport(CancellationTokenSource cts) : IProgress<double>
    {
        public void Report(double value) => cts.Cancel();
    }

    [Fact]
    public void Snapshot_RehashesSameLengthModelWhenModifiedTimeDiffers()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var originalSha = Sha256(source);
        var definition = TestDefinition(expectedSha256: originalSha);
        var service = CreateService(temp.Path, definition);
        var import = service.ImportLocalModel(definition.Id, source);
        var installedPath = import.Model!.InstalledPath!;
        var manifestPath = Path.Combine(temp.Path, "test", definition.Id, "model-manifest.json");

        File.WriteAllText(installedPath, "tamper!!!!");
        File.SetLastWriteTimeUtc(installedPath, DateTime.UtcNow.AddMinutes(5));

        var status = Assert.Single(service.GetSnapshot().Models);

        Assert.Equal(LocalModelAvailability.HashMismatch, status.Availability);
        Assert.False(status.IsReady);
        Assert.NotEqual(originalSha, status.Sha256);
        Assert.Equal(Sha256(installedPath), status.Sha256);
        Assert.Contains(status.Sha256!, File.ReadAllText(manifestPath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Snapshot_WhenManifestExceedsMetadataLimit_ReportsInvalidManifest()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var definition = TestDefinition(expectedSha256: Sha256(source));
        var service = CreateService(temp.Path, definition);
        service.ImportLocalModel(definition.Id, source);
        var manifestPath = Path.Combine(temp.Path, "test", definition.Id, "model-manifest.json");
        using (var stream = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.SetLength(BoundedTextFileReader.MaxServiceMetadataBytes + 1L);

        var status = Assert.Single(service.GetSnapshot().Models);

        Assert.Equal(LocalModelAvailability.ManifestInvalid, status.Availability);
        Assert.False(status.IsReady);
    }

    [Fact]
    public void DeleteLocalModel_RemovesImportedModelDirectory()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var definition = TestDefinition(expectedSha256: Sha256(source));
        var service = CreateService(temp.Path, definition);
        var imported = service.ImportLocalModel(definition.Id, source);

        var deleted = service.DeleteLocalModel(definition.Id, out var message);

        Assert.True(deleted, message);
        Assert.False(File.Exists(imported.Model!.InstalledPath));
        Assert.Equal(LocalModelAvailability.Missing, Assert.Single(service.GetSnapshot().Models).Availability);
    }

    [Fact]
    public void GetLeftoverFiles_ListsWhatNoCurrentModelUsesWithItsSize()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(temp.Path, TestDefinition(expectedSha256: new string('0', 64)));
        WriteBytes(temp.Path, @"inpaint\opencv-lama\model.onnx", 10);
        WriteBytes(temp.Path, @"inpaint\opencv-lama\model-manifest.json", 4);
        WriteBytes(temp.Path, @"inpaint\big-lama\model.onnx", 6);
        WriteBytes(temp.Path, @"test\old-model\model.onnx", 7);
        WriteBytes(temp.Path, @"test\test-model\model.onnx", 9);
        WriteBytes(temp.Path, "stray.bin", 3);

        var leftovers = service.GetLeftoverFiles();

        Assert.Equal(
            ["inpaint", "stray.bin", Path.Combine("test", "old-model")],
            leftovers.Select(item => item.RelativePath).ToArray());
        Assert.Equal([20L, 3L, 7L], leftovers.Select(item => item.SizeBytes).ToArray());
        Assert.Equal(ModelManagerService.FormatBytes(20), leftovers[0].SizeText);
    }

    [Fact]
    public void GetLeftoverFiles_WhenTheFolderIsMissing_ReturnsNothing()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(Path.Combine(temp.Path, "absent"), TestDefinition(expectedSha256: new string('0', 64)));

        Assert.Empty(service.GetLeftoverFiles());
    }

    [Fact]
    public void DeleteLeftoverFile_RemovesOnlyAListedLeftover()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "models");
        var service = CreateService(root, TestDefinition(expectedSha256: new string('0', 64)));
        WriteBytes(root, @"inpaint\opencv-lama\model.onnx", 10);
        WriteBytes(root, @"test\test-model\model.onnx", 9);
        WriteBytes(temp.Path, @"outside\keep.bin", 2);

        Assert.True(service.DeleteLeftoverFile("inpaint", out var message), message);
        Assert.False(Directory.Exists(Path.Combine(root, "inpaint")));
        Assert.Empty(service.GetLeftoverFiles());

        Assert.False(service.DeleteLeftoverFile(Path.Combine("test", "test-model"), out _));
        Assert.True(File.Exists(Path.Combine(root, "test", "test-model", "model.onnx")));
        Assert.False(service.DeleteLeftoverFile(Path.Combine("..", "outside"), out _));
        Assert.False(service.DeleteLeftoverFile(Path.Combine(temp.Path, "outside"), out _));
        Assert.True(File.Exists(Path.Combine(temp.Path, "outside", "keep.bin")));
    }

    [Fact]
    public void ModelManagerWindow_ListsLeftoversWithSizeAndADeleteButton()
    {
        var xaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Images", "ModelManagerWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Images", "ModelManagerWindow.xaml.cs"));

        Assert.Contains("x:Name=\"LeftoversList\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding SizeText}", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DeleteLeftoverButton_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("_modelManager.GetLeftoverFiles()", code, StringComparison.Ordinal);
        Assert.Contains("_modelManager.DeleteLeftoverFile(", code, StringComparison.Ordinal);
    }

    private static void WriteBytes(string root, string relativePath, int length)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    [Fact]
    public void ImportLocalModel_RejectsUnknownModelId()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.onnx");
        File.WriteAllText(source, "model-data");
        var service = CreateService(temp.Path, TestDefinition(expectedSha256: Sha256(source)));

        var result = service.ImportLocalModel("unknown", source);

        Assert.Equal(LocalModelImportStatus.UnknownModel, result.Status);
        Assert.Null(result.Model);
    }

    private static ModelManagerService CreateService(string root, LocalModelDefinition definition)
        => new(
            () => root,
            () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero),
            () => new Version(10, 0, 19045),
            [definition]);

    private static LocalModelDefinition TestDefinition(string expectedSha256)
        => new(
            "test-model",
            "Test model",
            "Tests",
            "test",
            "https://example.invalid/model",
            "https://example.invalid/model.onnx",
            "Test license",
            "model.onnx",
            expectedSha256,
            10,
            "Test runtime",
            "Test notes");

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
