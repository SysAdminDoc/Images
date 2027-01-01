using System.Globalization;
using System.IO;
using System.Reflection;
using System.Resources;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[CollectionDefinition("LocalizationCulture", DisableParallelization = true)]
public sealed class LocalizationCultureCollection;

[Collection("LocalizationCulture")]
public sealed class LocalizationTests
{
    [Fact]
    public void Strings_ReturnsDefaultEnglishResource()
    {
        Assert.Equal("Confirm action", Strings.ConfirmAction);
        Assert.Equal("Cancel", Strings.Cancel);
    }

    [Fact]
    public void Strings_UnknownKeyReturnsVisibleMissingMarker()
    {
        Assert.Equal("!Missing.Localization.Key!", Strings.Get("Missing.Localization.Key"));
    }

    [Fact]
    public void LocExtension_ReturnsResourceValue()
    {
        var extension = new LocExtension("ConfirmAction");

        Assert.Equal("Confirm action", extension.ProvideValue(serviceProvider: null!));
    }

    [Fact]
    public void FormatPlural_PicksTheWholeWordFormForTheCount()
    {
        Assert.Equal("Put back 1 file.", Strings.FormatPlural("RecoveryCenterBatchRestoredFormat", 1));
        Assert.Equal("Put back 2 files.", Strings.FormatPlural("RecoveryCenterBatchRestoredFormat", 2));
        Assert.Equal("Put back 0 files.", Strings.FormatPlural("RecoveryCenterBatchRestoredFormat", 0));
        Assert.Equal("Applied \"Studio\" to 1 photo.", Strings.FormatPlural("MetadataTemplateAppliedFormat", 1, "Studio", 1));
        Assert.Equal(
            "1 namespace, 2 aliases, 0 parents",
            Strings.Format(
                nameof(Strings.TagGraphSummaryFormat),
                Strings.FormatPlural("TagGraphNamespacesFormat", 1),
                Strings.FormatPlural("TagGraphAliasesFormat", 2),
                Strings.FormatPlural("TagGraphParentsFormat", 0)));

        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            var pseudo = Strings.FormatPlural("RecoveryCenterBatchRestoredFormat", 1);
            AssertPseudo(pseudo);
            Assert.Contains("Put back 1 file.", pseudo, StringComparison.Ordinal);
            Assert.Equal("Put back 1 file.", Strings.English(pseudo));
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public void PluralKey_PicksThePolishForm_FromWindowsIcu_AndFallsBackToOther()
    {
        var polish = CultureInfo.GetCultureInfo("pl-PL");
        var english = CultureInfo.GetCultureInfo("en");
        var previous = PluralRules.Libraries;
        try
        {
            foreach (var libraries in new string[][] { previous, ["missing-icu.dll", "icuin.dll"] })
            {
                PluralRules.Libraries = libraries;
                Assert.Equal("FilesFormat_One", Strings.PluralKey("FilesFormat", 1, polish, _ => true));
                Assert.Equal("FilesFormat_Few", Strings.PluralKey("FilesFormat", 2, polish, _ => true));
                Assert.Equal("FilesFormat_Few", Strings.PluralKey("FilesFormat", 24, polish, _ => true));
                Assert.Equal("FilesFormat_Many", Strings.PluralKey("FilesFormat", 5, polish, _ => true));
                Assert.Equal("FilesFormat_Many", Strings.PluralKey("FilesFormat", 12, polish, _ => true));
                Assert.Equal("FilesFormat_Other", Strings.PluralKey("FilesFormat", 5, polish, _ => false));
                Assert.Equal("FilesFormat_One", Strings.PluralKey("FilesFormat", 1, english, _ => true));
                Assert.Equal("FilesFormat_Other", Strings.PluralKey("FilesFormat", 2, english, _ => true));
                Assert.Equal("FilesFormat_Other", Strings.PluralKey("FilesFormat", 0, english, _ => true));
            }

            PluralRules.Libraries = ["missing-icu.dll", "missing-icuin.dll"];
            Assert.Equal("FilesFormat_One", Strings.PluralKey("FilesFormat", 1, polish, _ => true));
            Assert.Equal("FilesFormat_Other", Strings.PluralKey("FilesFormat", 5, polish, _ => true));
        }
        finally
        {
            PluralRules.Libraries = previous;
        }
    }

    // A language picked in Settings applies at once, so labels read before the switch mustn't stay in the old one.
    [Fact]
    public void PresetAndStoreLabels_FollowALanguagePickedAfterTheyWereFirstRead()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("en-US");
            Assert.DoesNotContain("[!", ResizePlanService.Lanczos3Filter.Label, StringComparison.Ordinal);
            Assert.DoesNotContain("[!", LocalDataStoreRegistry.Definitions[0].DisplayName, StringComparison.Ordinal);

            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");

            AssertPseudo(ResizePlanService.Lanczos3Filter.Label);
            AssertPseudo(ResizePlanService.FilterPresets[1].Description);
            AssertPseudo(ResizePlanService.ModeOptions[0].Label);
            AssertPseudo(BatchProcessorPreset.Defaults[0].Name);
            AssertPseudo(MacroActionPlan.Default.Name);
            AssertPseudo(LocalDataStoreRegistry.Definitions[0].DisplayName);
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public void Services_BuildTheirMessagesFromResources()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");

            Assert.False(FaceReviewService.CanMerge([], [], out var faceReason));
            AssertPseudoOf("No detected face regions are available to review.", faceReason);
            Assert.False(TagGraphService.TryNormalizeTag(" ", out _, out var tagError));
            AssertPseudoOf("Tag cannot be empty.", tagError);
            Assert.False(MacroActionService.TryParse("""{"name":"Test","actions":[]}""", out _, out var macroError));
            AssertPseudoOf("Macro plan must contain at least one action.", macroError);
            AssertPseudoOf("Local exposure", LocalExposureBrushService.CreateLabel([]));
            AssertPseudoOf("No retouch strokes", RetouchBrushService.CreateSummary([]));
            AssertPseudoOf("No correction marks", RedEyeCorrectionService.CreateSummary([]));
            AssertPseudoOf("No files.", new DuplicateCleanupFinding(DuplicateCleanupFindingKind.ExactDuplicate, [], 0, 0).Summary);
            AssertPseudo(SupportedImageFormats.SuggestionForUnsupported(".mp4")!);
            AssertPseudo(SupportedImageFormats.SuggestionForDecodeFailure("pdf")!);
            AssertPseudoOf("Camera RAW", SupportedImageFormats.FamilyLabelForExtension(".cr2")!);
            Assert.StartsWith("[!", SupportedImageFormats.OpenDialogFilter, StringComparison.Ordinal);
            AssertPseudoOf("Page 1", new ArchiveReadPositionService.ArchiveReadHistoryItem("book.cbz", 0, 1, DateTimeOffset.UnixEpoch).ProgressText);
            AssertPseudoOf("Adjust", ImageAdjustmentPlan.Default.Label);
            var watched = Directory.CreateTempSubdirectory("images-l10n-").FullName;
            try
            {
                var preset = Path.Combine(watched, "preset.json");
                File.WriteAllText(preset, "{}");
                AssertPseudoOf("No output folder is set.", new WatchFolderRule(watched, preset, "").Problem()!);
            }
            finally
            {
                Directory.Delete(watched, recursive: true);
            }
        }
        finally
        {
            Strings.Culture = previousCulture;
        }

        static void AssertPseudoOf(string english, string actual)
        {
            AssertPseudo(actual);
            Assert.Equal(english, Strings.English(actual));
        }
    }

    [Fact]
    public void PseudoLocaleResource_ExpandsTextAndPreservesPlaceholders()
    {
        var manager = GetResourceManager();
        var culture = CultureInfo.GetCultureInfo("qps-ploc");

        var cancel = manager.GetString(nameof(Strings.Cancel), culture);
        Assert.NotNull(cancel);
        Assert.StartsWith("[!!", cancel, StringComparison.Ordinal);
        Assert.Contains("Cancel", cancel, StringComparison.Ordinal);
        Assert.True(cancel!.Length > Strings.Cancel.Length);

        var baseFormat = manager.GetString("ModelManagerStorageOpenFailedFormat", CultureInfo.InvariantCulture);
        var pseudoFormat = manager.GetString("ModelManagerStorageOpenFailedFormat", culture);
        Assert.NotNull(baseFormat);
        Assert.NotNull(pseudoFormat);
        Assert.Contains("{0}", pseudoFormat, StringComparison.Ordinal);
        Assert.Equal(FormatPlaceholders(baseFormat!), FormatPlaceholders(pseudoFormat!));
    }

    [Fact]
    public void PseudoLocale_LocalizesServiceGeneratedStatesAndMetadata()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");

            AssertPseudo(PhotoMetadataController.LoadingStatusText);
            AssertPseudo(PhotoMetadataController.EmptyStatusText);
            AssertPseudo(PhotoMetadataController.TimeoutStatusText);
            AssertPseudo(ColorAnalysisController.LoadingStatusText);
            AssertPseudo(Strings.ColorAnalysisUnavailable);
            AssertPseudo(C2paInspectionController.LoadingStatusText);
            AssertPseudo(Strings.C2paTrustSigned);
            AssertPseudo(Strings.C2paInspectionFailed);
            AssertPseudo(OcrCapabilityService.BuildOverviewText(new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (en-US)",
                StatusTitle: Strings.OcrCapabilityReadyTitle,
                StatusDetail: Strings.OcrCapabilityReadyDetail,
                BadgeText: Strings.OcrCapabilityReadyBadge)));

            using var temp = TestDirectory.Create();
            var metadataPath = Path.Combine(temp.Path, "localized-metadata.jpg");
            using (var image = new MagickImage(MagickColors.Blue, 8, 8) { Format = MagickFormat.Jpeg })
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Make, "Test Camera");
                image.SetProfile(exif);
                image.Write(metadataPath);
            }

            var metadata = ImageMetadataService.Read(metadataPath);
            Assert.NotEmpty(metadata.Rows);
            Assert.All(metadata.Rows, row => AssertPseudo(row.Label));

            var exif31Path = Path.Combine(temp.Path, "localized-exif31.jpg");
            Exif31TestFixture.WriteJpeg(
                exif31Path,
                littleEndian: true,
                "0300",
                "Test Camera",
                Exif31TestFixture.Undefined(0x9287, littleEndian: true, 1, 0, 2),
                Exif31TestFixture.Short(0xa40d, littleEndian: true, 0x0101),
                Exif31TestFixture.Utf8(0xa40e, "Localized development"),
                Exif31TestFixture.Short(0xa40f, littleEndian: true, 1),
                Exif31TestFixture.Short(0xa412, littleEndian: true, 2));
            var exif31Metadata = ImageMetadataService.Read(exif31Path);
            Assert.True(exif31Metadata.Rows.Count >= 5);
            Assert.All(exif31Metadata.Rows, row =>
            {
                AssertPseudo(row.Label);
                if (row.Label != Strings.MetadataDevelopmentDescription &&
                    row.Label != Strings.MetadataCamera)
                    AssertPseudo(row.Value);
            });

            var archivePath = Path.Combine(temp.Path, "localized.cbz");
            File.WriteAllBytes(archivePath, []);
            AssertPseudo(ImageColorAnalysisService.Read(archivePath).StatusText);

            var diagnostics = DiagnosticsStatusService.BuildStatusItems(
                ReadyProvenance(),
                new OcrCapabilityService.OcrCapabilityStatus(
                    IsAvailable: true,
                    LanguageCount: 1,
                    LanguageSummary: "English (en-US)",
                    StatusTitle: Strings.OcrCapabilityReadyTitle,
                    StatusDetail: Strings.OcrCapabilityReadyDetail,
                    BadgeText: Strings.OcrCapabilityReadyBadge),
                updateChecksEnabled: false,
                lastUpdateCheckUtc: null,
                appDataRoot: null,
                logsPath: null,
                thumbnailsPath: null,
                crashLogPath: "crash.log");
            Assert.NotEmpty(diagnostics);
            Assert.All(diagnostics, item => AssertPseudo(item.Title));

            var models = new ModelManagerService(getModelRoot: () => null).GetSnapshot();
            AssertPseudo(models.RegistrySummary);
            Assert.All(models.Models, model =>
            {
                AssertPseudo(model.Purpose);
                AssertPseudo(model.StatusText);
                AssertPseudo(model.ActionText);
            });

            NetworkEgressService.Clear();
            AssertPseudo(NetworkEgressService.BuildClipboardText());
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public void PseudoLocale_LocalizesMacroRenameResults()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            using var temp = TestDirectory.Create();
            var source = Path.Combine(temp.Path, "photo.png");
            using (var image = new MagickImage(MagickColors.Blue, 4, 4) { Format = MagickFormat.Png })
                image.Write(source);
            var plan = new MacroActionPlan(
                "Rename",
                [
                    new MacroActionStep(
                        "rename-pattern",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["pattern"] = "trip-{index}" })
                ]);
            var macro = new MacroActionService(
                new SettingsService(Path.Combine(temp.Path, "settings.db")),
                new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

            var preview = Assert.Single(macro.Run(plan, [source], new MacroRunOptions(null, DryRun: true)).Items);
            var applied = Assert.Single(macro.Run(plan, [source], new MacroRunOptions(null, DryRun: false)).Items);

            Assert.True(applied.Success, applied.Error);
            Assert.NotEmpty(preview.Messages);
            Assert.NotEmpty(applied.Messages);
            Assert.All(preview.Messages, AssertPseudo);
            Assert.All(applied.Messages, AssertPseudo);
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public void PseudoLocale_LocalizesUpdateCheckBatchOperationsAndServiceMessages()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            var resize = new BatchOperationStep(
                BatchOperationKinds.Resize,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["maxWidth"] = "8", ["maxHeight"] = "8" });
            var export = new BatchOperationStep(
                BatchOperationKinds.ExportCopy,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["extension"] = ".jpg", ["quality"] = "80", ["max-bytes"] = "1000000" });

            Assert.All(
                new[]
                {
                    UpdateCheckController.LatestVersionMessage,
                    BatchProcessorService.DescribeOperation(resize),
                    BatchProcessorService.DescribeOperation(export),
                    ImageFileTransferResult.SourceMissing(ImageFileTransferMode.Copy, "a.jpg").Message,
                    Strings.RenamePartialState,
                    Strings.Format(nameof(Strings.ArchivePageTooLargeFormat), "page.png"),
                },
                AssertPseudo);
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    [Fact]
    public void PseudoLocale_LocalizesCodecSummariesAndToastToneReadsEnglish()
    {
        var previousCulture = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            var summary = CodecCapabilityService.BuildSummary();
            AssertPseudo(CodecCapabilityService.BuildOverviewText());
            AssertPseudo(CodecCapabilityService.BuildDocumentStatusText());
            Assert.All(
                new[] { summary.OpenTitle, summary.OpenDetail, summary.ExportTitle, summary.ExportDetail, summary.DocumentTitle, summary.DocumentDetail },
                AssertPseudo);
            Assert.All(CodecCapabilityService.BuildCapabilityMatrix(), row =>
            {
                AssertPseudo(row.Family);
                AssertPseudo(row.Notes);
            });
            Assert.All(CodecCapabilityService.BuildDependencyProvenanceRows(), row => AssertPseudo(row.Action));

            var failure = Strings.MainToastCompareSwapFailed;
            AssertPseudo(failure);
            Assert.Equal(GetResourceManager().GetString(nameof(Strings.MainToastCompareSwapFailed), CultureInfo.InvariantCulture), Strings.English(failure));
            Assert.StartsWith("Zoom: ", Strings.English(Strings.Format(nameof(Strings.MainToastZoomFormat), Strings.MainUiFit)), StringComparison.Ordinal);
            Assert.Equal("Not from the resources", Strings.English("Not from the resources"));
        }
        finally
        {
            Strings.Culture = previousCulture;
        }
    }

    private static ResourceManager GetResourceManager()
    {
        var field = typeof(Strings).GetField("ResourceManager", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return Assert.IsType<ResourceManager>(field.GetValue(null));
    }

    private static CodecCapabilityService.RuntimeProvenance ReadyProvenance()
        => new(
            AppVersion: "Images test",
            Runtime: ".NET test",
            OperatingSystem: "Windows",
            ProcessArchitecture: "X64",
            AppDirectory: @"C:\Images",
            MagickVersion: "14.15.0",
            MagickNetRuntimeVersion: "Magick.NET 14.15.0",
            ImageMagickVersion: "ImageMagick 7.1.2-27",
            SqliteRuntimeVersion: "3.53.3",
            MagickAssemblyPath: @"C:\Images\Magick.NET.dll",
            MagickPolicy: MagickSecurityPolicy.Configure(true, "test"),
            SharpCompressVersion: "0.49.1",
            SharpCompressAssemblyPath: @"C:\Images\SharpCompress.dll",
            GhostscriptAvailable: true,
            GhostscriptDirectory: @"C:\Ghostscript",
            GhostscriptSource: "test",
            GhostscriptVersion: "10.06.0",
            GhostscriptDllPath: @"C:\Ghostscript\gsdll64.dll",
            GhostscriptDllSha256: "sha256:test",
            JpegTranAvailable: true,
            JpegTranExecutablePath: @"C:\Images\jpegtran.exe",
            JpegTranSource: "test",
            JpegTranVersion: "test",
            JpegTranSha256: "sha256:test",
            JpegTranStatus: "ready",
            C2paToolAvailable: true,
            C2paToolExecutablePath: @"C:\Images\c2patool.exe",
            C2paToolSource: "test",
            C2paToolVersion: "test",
            C2paToolSha256: "sha256:test",
            C2paToolStatus: "ready");

    private static IReadOnlyList<string> FormatPlaceholders(string value) =>
        System.Text.RegularExpressions.Regex
            .Matches(value, @"\{[0-9]+(?:[^{}]*)\}")
            .Select(match => match.Value)
            .ToArray();

    private static void AssertPseudo(string value)
        => Assert.StartsWith("[!!", value, StringComparison.Ordinal);
}
