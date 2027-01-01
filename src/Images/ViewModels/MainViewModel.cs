using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private static readonly ILogger _log = Log.For<MainViewModel>();
    private readonly DirectoryNavigator _nav;
    private readonly RenameService _rename;
    private readonly PreloadService _preload = new();
    private readonly Dispatcher _uiDispatcher = Dispatcher.CurrentDispatcher;
    private readonly SettingsService _settings;
    private readonly ClipboardImportService _clipboardImport;
    private readonly FolderPreviewController _folderPreview;
    private readonly PhotoMetadataController _photoMetadata;
    private readonly ColorAnalysisController _colorAnalysis;
    private readonly C2paInspectionController _c2paInspection;
    private readonly StackNavigationController _stack;
    private readonly OcrWorkflowController _ocrWorkflow;
    private readonly ExternalEditReloadController _externalEditReload;
    private readonly UpdateCheckController _updateCheck;
    private readonly CommandShortcutService _commandShortcuts;
    private readonly PluginService _plugins;
    private readonly RecycleBinDeleteService _recycleBinDelete;
    private readonly NonDestructiveEditService _editStack = new();
    private readonly ImageFileTransferService _fileTransfer = new();
    private readonly RecoveryCenterService _recoveryCenter = new();
    private readonly MetadataEditorController _metadataEditor;
    private readonly MetadataWriteService _metadataWrite;
    private readonly JpegTranRuntimeStatus? _jpegTranRuntime;
    private readonly JpegTranProcessRunner? _jpegTranProcessRunner;
    private readonly Func<string, string?> _pickFolder;
    private readonly Func<string, bool> _folderExists;
    private readonly Func<string, WallpaperLayout, BitmapSource?, string> _setWallpaper;
    private readonly Action<BitmapSource> _copyImageToClipboard;
    private readonly Action<BitmapSource, string> _copyImageAndPathToClipboard;
    private readonly Func<string, bool, EmailDraftResult> _createEmailDraft;
    private readonly Action<string> _openShellTarget;
    private readonly Action<BitmapSource, string> _printDefault;
    private readonly Func<string?> _pickCompareFile;
    private readonly Action<IReadOnlyList<string>> _showContactSheet;
    private readonly Action<string?, Func<string, IReadOnlyList<string>, Task>> _showSmartCollections;
    private readonly Action<Func<string, IReadOnlyList<string>, Task>> _showPhotoMap;
    private readonly RenameEditorController _renameEditor;
    private readonly SlideshowController _slideshow;
    private readonly ArchiveReaderController _archiveReader;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _animationTimer;
    private readonly AnimationClock _animationClock = new();

    private bool _isDisposed;
    private bool _isFilmstripVisible;
    private bool _isMetadataHudVisible;
    private bool _isZoomLocked;
    private bool _showTransparencyGrid;
    private bool _isFocusPeakingEnabled;
    private bool _isExposureClippingEnabled;
    private CancellationTokenSource? _photoCullingOverlayCts;
    private readonly DispatcherTimer _hintTimer;

    public MainViewModel()
        : this(SettingsService.Instance)
    {
    }

    public MainViewModel(
        SettingsService settings,
        ClipboardImportService? clipboardImport = null,
        DirectoryNavigator? navigator = null,
        RecycleBinDeleteService? recycleBinDelete = null)
        : this(
            settings,
            clipboardImport,
            navigator,
            recycleBinDelete,
            folderPreview: null,
            photoMetadata: null,
            ocrWorkflow: null,
            externalEditReload: null,
            updateCheck: null)
    {
    }

    internal MainViewModel(
        SettingsService settings,
        ClipboardImportService? clipboardImport,
        DirectoryNavigator? navigator,
        RecycleBinDeleteService? recycleBinDelete,
        FolderPreviewController? folderPreview,
        PhotoMetadataController? photoMetadata,
        OcrWorkflowController? ocrWorkflow,
        ExternalEditReloadController? externalEditReload,
        UpdateCheckController? updateCheck,
        JpegTranRuntimeStatus? jpegTranRuntime = null,
        JpegTranProcessRunner? jpegTranProcessRunner = null,
        Func<string, string?>? pickFolder = null,
        Func<string, WallpaperLayout, BitmapSource?, string>? setWallpaper = null,
        Action<BitmapSource>? copyImageToClipboard = null,
        Action<BitmapSource, string>? copyImageAndPathToClipboard = null,
        Func<string, bool, EmailDraftResult>? createEmailDraft = null,
        Action<string>? openShellTarget = null,
        Action<BitmapSource, string>? printDefault = null,
        Func<string?>? pickCompareFile = null,
        Action<IReadOnlyList<string>>? showContactSheet = null,
        Action<string?, Func<string, IReadOnlyList<string>, Task>>? showSmartCollections = null,
        Func<string, bool>? folderExists = null,
        Action<Func<string, IReadOnlyList<string>, Task>>? showPhotoMap = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _galleryStacks = new GalleryStackState(_settings);
        _folderExists = folderExists ?? Directory.Exists;
        _rename = new RenameService(_recoveryCenter);
        _commandShortcuts = new CommandShortcutService(_settings);
        _plugins = new PluginService(_settings);
        _clipboardImport = clipboardImport ?? new ClipboardImportService();
        _nav = navigator ?? new DirectoryNavigator();
        _recycleBinDelete = recycleBinDelete ?? new RecycleBinDeleteService();
        _folderPreview = folderPreview ?? new FolderPreviewController(_uiDispatcher, () => _isDisposed);
        _folderPreview.StateChanged += (_, _) => RaiseFolderPreviewState();
        _folderPreview.ThumbnailFailuresChanged += (_, _) => RaiseThumbnailFailureState();
        _photoMetadata = photoMetadata ?? new PhotoMetadataController(_uiDispatcher, () => _isDisposed, () => CurrentPath);
        _photoMetadata.StateChanged += (_, _) => RaisePhotoMetadataState();
        _metadataWrite = new MetadataWriteService(_recoveryCenter, _settings);
        _metadataEditor = new MetadataEditorController(
            new MetadataTemplateService(),
            _metadataWrite,
            () => CurrentPath,
            () => _nav.Files,
            (message, undo) => ToastWithUndo(message, undo),
            BeforeMetadataWrite,
            AfterMetadataWrite);
        _colorAnalysis = new ColorAnalysisController(_uiDispatcher, () => _isDisposed, () => CurrentPath);
        _colorAnalysis.StateChanged += (_, _) => RaiseColorAnalysisState();
        _c2paInspection = new C2paInspectionController(_uiDispatcher, () => _isDisposed, () => CurrentPath);
        _c2paInspection.StateChanged += (_, _) => RaiseC2paInspectionState();
        _stack = new StackNavigationController(_uiDispatcher, () => _isDisposed);
        _stack.CompositeReady += OnStackCompositeReady;
        _ocrWorkflow = ocrWorkflow ?? new OcrWorkflowController(
            () => CurrentPath,
            () => HasImage,
            Toast,
            logError: ex => _log.LogError(ex, "OCR extraction failed: {Message}", ex.Message));
        _ocrWorkflow.PropertyChanged += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.PropertyName))
                Raise(e.PropertyName);
        };
        _externalEditReload = externalEditReload ?? new ExternalEditReloadController(
            _uiDispatcher,
            () => _isDisposed,
            ReloadCurrentSilentAsync,
            Toast);
        _updateCheck = updateCheck ?? new UpdateCheckController(
            Toast,
            openTarget: ShellIntegration.OpenShellTarget,
            invalidateCommands: CommandManager.InvalidateRequerySuggested);
        _jpegTranRuntime = jpegTranRuntime;
        _jpegTranProcessRunner = jpegTranProcessRunner;
        _pickFolder = pickFolder ?? PickFolder;
        _setWallpaper = setWallpaper ?? WallpaperService.SetFromFile;
        _copyImageToClipboard = copyImageToClipboard ?? ClipboardService.SetImage;
        _copyImageAndPathToClipboard = copyImageAndPathToClipboard ?? ClipboardService.SetImageAndPath;
        _createEmailDraft = createEmailDraft ?? EmailShareService.CreateDraftWithAttachment;
        _openShellTarget = openShellTarget ?? ShellIntegration.OpenShellTarget;
        _printDefault = printDefault ?? PrintService.PrintDefault;
        _pickCompareFile = pickCompareFile ?? PickCompareFile;
        _showContactSheet = showContactSheet ?? ShowContactSheetWindow;
        _showSmartCollections = showSmartCollections ?? ShowSmartCollectionsWindow;
        _showPhotoMap = showPhotoMap ?? ShowPhotoMapWindow;
        _updateCheck.PropertyChanged += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.PropertyName))
                Raise(e.PropertyName);
            if (e.PropertyName is nameof(UpdateCheckController.HasUpdateCheckIssue)
                or nameof(UpdateCheckController.UpdateCheckIssueTitle)
                or nameof(UpdateCheckController.UpdateCheckIssueDetail))
            {
                SyncUpdateCheckSecondaryStatus();
            }
        };

        // V110-09: the rename editor, slideshow and archive reader keep their state in controllers;
        // their properties are relayed under this view model's names, so bindings don't change.
        _renameEditor = new RenameEditorController(_uiDispatcher, () => _isDisposed, () => CurrentPath, () => HasImage, FlushPendingRename);
        _renameEditor.PropertyChanged += (_, e) => Raise(e.PropertyName);
        _slideshow = new SlideshowController(
            _uiDispatcher,
            () => _isDisposed,
            () => IsOperationBusy,
            FlushPendingRename,
            () => (_nav.Files.Count, _nav.CurrentIndex),
            MoveSlideshowAsync,
            message => Toast(message));
        _slideshow.PropertyChanged += (_, e) => Raise(e.PropertyName switch
        {
            nameof(SlideshowController.IsActive) => nameof(IsSlideshowActive),
            nameof(SlideshowController.IsPaused) => nameof(IsSlideshowPaused),
            nameof(SlideshowController.IntervalSeconds) => nameof(SlideshowIntervalSeconds),
            nameof(SlideshowController.Shuffle) => nameof(SlideshowShuffle),
            nameof(SlideshowController.Loop) => nameof(SlideshowLoop),
            nameof(SlideshowController.StatusText) => nameof(SlideshowStatusText),
            var other => other
        });

        _toastTimer = new DispatcherTimer { Interval = ToastDuration };
        _editStack.DamagedSidecarKept += keptName => _uiDispatcher.BeginInvoke(() =>
            Toast(Strings.Format(nameof(Strings.MainToastEditSidecarKept), keptName)));
        _toastTimer.Tick += (_, _) => DismissToast();

        _animationTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
        _animationTimer.Tick += (_, _) => AdvanceAnimationFromTimer();

        _hintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        _hintTimer.Tick += (_, _) => { _hintTimer.Stop(); ShowGestureHint = false; };

        AsyncRelayCommand.CommandFaulted += OnCommandFaulted;
        BackgroundJobsService.Changed += OnBackgroundJobsChanged;
        RefreshBackgroundActivity();

        _isFilmstripVisible = _settings.GetBool(Keys.FilmstripVisible, true);
        _isMetadataHudVisible = _settings.GetBool(Keys.MetadataHudVisible, false);
        _isZoomLocked = _settings.GetBool(Keys.ZoomLock, false);
        _showTransparencyGrid = _settings.GetBool(Keys.TransparencyGrid, false);
        _isFocusPeakingEnabled = _settings.GetBool(Keys.FocusPeaking, false);
        _isExposureClippingEnabled = _settings.GetBool(Keys.ExposureClipping, false);
        ImageLoader.ColorManagedDisplay = _settings.GetBool(Keys.ColorManagement, false);
        ImageLoader.HdrToneMapOperator = ToneMapService.ParseOperator(
            _settings.GetString(Keys.HdrToneMapOperator, ToneMapOperator.Reinhard.ToString()));
        WholeSlideService.Enabled = _wholeSlidesListed = _settings.GetBool(Keys.WholeSlideImages, false);
        TileService.StreamTiffs = _settings.GetBool(Keys.StreamTiffPyramids, false);
        BioFormatsBridge.Configure(_settings.GetString(Keys.BioFormatsTools), _settings.GetString(Keys.BioFormatsJava));
        OiioToolRuntime.Enabled = _settings.GetBool(Keys.OiioSidecar, false);
        WasmDecodeSandbox.Enabled = _settings.GetBool(Keys.WasmWebpSandbox, false);
        ToneMapService.ViewTransformEnabled = _hdrOcioViewApplied = _settings.GetBool(Keys.HdrOcioView, false);
        ToneMapService.ViewDisplay = _hdrOcioDisplayApplied = ToneMapService.ParseDisplay(
            _settings.GetString(Keys.HdrOcioDisplay, nameof(OcioDisplay.Automatic)));
        _archiveReader = new ArchiveReaderController(_uiDispatcher, () => _isDisposed, _settings);
        _archiveReader.PropertyChanged += (_, e) => Raise(e.PropertyName);
        RestorePersistedSortMode();
        _nav.SiblingFolderAutoSwitch = _settings.GetBool(Keys.SiblingFolderAutoSwitch, false);
        _nav.SetPairRawAndJpeg(_settings.GetBool(Keys.PairRawAndJpeg, false));
        _nav.StopAtEnds = _settings.GetBool(Keys.StopAtEnds, false);
        RestorePersistedGalleryTileSize();

        OpenCommand = new AsyncRelayCommand(OpenFileDialogAsync, () => !IsOperationBusy);
        BrowseFolderCommand = new AsyncRelayCommand(p => BrowseFolderAsync(p as string), _ => !IsOperationBusy);
        NextCommand = new AsyncRelayCommand(NextAsync, () => CanNavigateImages);
        PrevCommand = new AsyncRelayCommand(PrevAsync, () => CanNavigateImages);
        FirstCommand = new AsyncRelayCommand(FirstAsync, () => CanNavigateImages);
        LastCommand = new AsyncRelayCommand(LastAsync, () => CanNavigateImages);
        NextPageCommand = new AsyncRelayCommand(NextPageAsync, () => (HasNextPage || CanRollToNextArchive) && IsFreeToNavigate);
        PrevPageCommand = new AsyncRelayCommand(PrevPageAsync, () => (HasPreviousPage || CanRollToPreviousArchive) && IsFreeToNavigate);
        FirstPageCommand = new AsyncRelayCommand(FirstPageAsync, () => HasPreviousPage && IsFreeToNavigate);
        LastPageCommand = new AsyncRelayCommand(LastPageAsync, () => HasNextPage && IsFreeToNavigate);
        LeftBookPageTurnCommand = new AsyncRelayCommand(TurnLeftBookPageAsync, () => CanTurnLeftBookPage);
        RightBookPageTurnCommand = new AsyncRelayCommand(TurnRightBookPageAsync, () => CanTurnRightBookPage);
        DeleteCommand = new RelayCommand(DeleteCurrent, () => CanUseImageCommands);
        SwitchRawJpegPairCommand = new AsyncRelayCommand(
            () => NavigateImageAsync(() => _nav.SwitchPairMember() is not null, Strings.MainOpSwitchingPairMember),
            () => IsRawJpegPair && CanUseImageCommands);
        RotateCwCommand = new RelayCommand(() => Rotate(90), () => CanUseDisplayImageCommands);
        RotateCcwCommand = new RelayCommand(() => Rotate(-90), () => CanUseDisplayImageCommands);
        Rotate180Command = new RelayCommand(() => Rotate(180), () => CanUseDisplayImageCommands);
        ApplyRotationToFileCommand = new AsyncRelayCommand(ApplyRotationToFileAsync, () => CanApplyRotationToFile);
        CancelWritebackCommand = new RelayCommand(CancelWriteback, () => CanCancelWriteback);
        ToggleInspectorCommand = new RelayCommand(() => IsInspectorMode = !IsInspectorMode, () => CanUseInspector);
        ToggleSelectionModeCommand = new RelayCommand(() => IsSelectionMode = !IsSelectionMode, () => CanUseSelection);
        CopySelectionCommand = new RelayCommand(CopyCanvasSelection, () => CanCopySelection);
        ClearSelectionCommand = new RelayCommand(ClearCanvasSelection, () => HasCanvasSelection);
        SelectWholePictureCommand = new RelayCommand(SelectWholePicture, () => CanUseSelection && PixelWidth > 0);
        CropWholePictureCommand = new RelayCommand(CropWholePicture, () => CanUseCrop && PixelWidth > 0);
        ResetStraightenCommand = new RelayCommand(() => StraightenDegrees = 0, () => StraightenDegrees != 0);
        MeasureByClicksCommand = new RelayCommand(ToggleMeasureByClicks, () => IsMeasuringByClicks || (CurrentImage is BitmapSource && !IsTilePyramidActive));
        CancelSelectionCommand = new RelayCommand(CancelSelectionMode, () => IsSelectionMode || HasCanvasSelection);
        ToggleCropModeCommand = new RelayCommand(() => IsCropMode = !IsCropMode, () => CanUseCrop);
        ApplyCropCommand = new AsyncRelayCommand(ApplyCropSelectionAsync, () => CanApplyCrop);
        CancelCropCommand = new RelayCommand(CancelCropMode, () => IsCropMode || HasCropSelection);
        SetCropAspectPresetCommand = new RelayCommand(SetCropAspectPreset);
        OpenResizeDialogCommand = new RelayCommand(OpenResizeDialog, () => CanUseResize);
        OpenAdjustmentsCommand = new RelayCommand(OpenAdjustments, () => CanUseAdjustments);
        OpenEffectsCommand = new RelayCommand(OpenEffects, () => CanUseEffects);
        OpenFilterPluginsCommand = new RelayCommand(OpenFilterPlugins, () => CanUseEffects);
        OpenGmicFiltersCommand = new RelayCommand(OpenGmicFilters, () => CanUseEffects);
        StitchPanoramaCommand = new RelayCommand(StitchPanorama, () => !IsOperationBusy);
        MergeExposuresCommand = new RelayCommand(MergeExposures, () => !IsOperationBusy);
        AutoEnhanceCommand = new RelayCommand(ApplyAutoEnhance, () => CanUseAutoEnhance);
        OpenAnnotationsCommand = new RelayCommand(OpenAnnotations, () => CanUseAnnotations);
        OpenPerspectiveCommand = new RelayCommand(OpenPerspective, () => CanUsePerspective);
        ToggleExposureBrushModeCommand = new RelayCommand(() => IsExposureBrushMode = !IsExposureBrushMode, () => CanUseExposureBrush);
        ApplyExposureBrushCommand = new RelayCommand(ApplyExposureBrush, () => CanApplyExposureBrush);
        CancelExposureBrushCommand = new RelayCommand(CancelExposureBrushMode, () => IsExposureBrushMode || HasExposureBrushStrokes);
        ClearExposureBrushCommand = new RelayCommand(ClearExposureBrushStrokes, () => HasExposureBrushStrokes);
        SetExposureBrushModeCommand = new RelayCommand(SetExposureBrushMode, parameter => parameter is string);
        ToggleRedEyeModeCommand = new RelayCommand(() => IsRedEyeCorrectionMode = !IsRedEyeCorrectionMode, () => CanUseRedEyeCorrection);
        ApplyRedEyeCorrectionCommand = new RelayCommand(ApplyRedEyeCorrection, () => CanApplyRedEyeCorrection);
        CancelRedEyeCorrectionCommand = new RelayCommand(CancelRedEyeCorrectionMode, () => IsRedEyeCorrectionMode || HasRedEyeCorrectionMarks);
        ClearRedEyeCorrectionCommand = new RelayCommand(ClearRedEyeCorrectionMarks, () => HasRedEyeCorrectionMarks);
        ToggleRetouchModeCommand = new RelayCommand(() => IsRetouchMode = !IsRetouchMode, () => CanUseRetouch);
        ApplyRetouchCommand = new RelayCommand(ApplyRetouch, () => CanApplyRetouch);
        CancelRetouchCommand = new RelayCommand(CancelRetouchMode, () => IsRetouchMode || HasRetouchStrokes || HasRetouchSource);
        ClearRetouchCommand = new RelayCommand(ClearRetouchStrokes, () => HasRetouchStrokes);
        SetRetouchModeCommand = new RelayCommand(SetRetouchMode, parameter => parameter is string);
        ClearRetouchSourceCommand = new RelayCommand(ClearRetouchSource, () => HasRetouchSource);
        CopyInspectorHexCommand = new RelayCommand(() => CopyInspectorValue(s => s.Hex, "HEX"), () => HasInspectorSample);
        CopyInspectorRgbCommand = new RelayCommand(() => CopyInspectorValue(s => s.Rgb, "RGB"), () => HasInspectorSample);
        CopyInspectorHsvCommand = new RelayCommand(() => CopyInspectorValue(s => s.Hsv, "HSV"), () => HasInspectorSample);
        CopyInspectorSummaryCommand = new RelayCommand(() => CopyInspectorValue(s => s.Summary, "pixel sample"), () => HasInspectorSample);
        ClearInspectorSelectionCommand = new RelayCommand(ClearInspectorSelection, () => HasInspectorSelection);
        ToggleAnimationPlaybackCommand = new RelayCommand(ToggleAnimationPlayback, () => IsAnimated);
        PreviousAnimationFrameCommand = new RelayCommand(() => StepAnimationFrame(-1), () => CanStepAnimationFrame);
        NextAnimationFrameCommand = new RelayCommand(() => StepAnimationFrame(1), () => CanStepAnimationFrame);
        FirstAnimationFrameCommand = new RelayCommand(() => SelectAnimationFrame(0, pause: true), () => IsAnimated);
        LastAnimationFrameCommand = new RelayCommand(() => SelectAnimationFrame((CurrentAnimation?.Frames.Count ?? 1) - 1, pause: true), () => IsAnimated);
        SetAnimationFrameCommand = new RelayCommand(SetAnimationFrameFromParameter, CanSetAnimationFrameFromParameter);
        CopyAnimationFrameCommand = new RelayCommand(CopyAnimationFrame, () => IsAnimated);
        ExportAnimationFrameCommand = new AsyncRelayCommand(ExportAnimationFrameAsync, () => IsAnimated);
        FlipHorizontalCommand = new RelayCommand(() => { FlipHorizontal = !FlipHorizontal; }, () => CanUseDisplayImageCommands);
        FlipVerticalCommand = new RelayCommand(() => { FlipVertical = !FlipVertical; }, () => CanUseDisplayImageCommands);
        RevealCommand = new RelayCommand(RevealInExplorer, () => HasImage);
        CopyPathCommand = new RelayCommand(CopyPath, () => HasImage);
        CopyGenerationFactCommand = new RelayCommand(fact => CopyGenerationFact(fact as GenerationFact));
        CopyPhotoLocationCommand = new RelayCommand(fact => CopyPhotoLocation(fact as MetadataFact), fact => fact is MetadataFact { HasLocation: true });
        OpenPhotoLocationMapCommand = new RelayCommand(fact => OpenPhotoLocationMap(fact as MetadataFact), fact => fact is MetadataFact { HasLocation: true });
        CopyImageCommand = new RelayCommand(CopyCurrentImage, () => CanUseDisplayImageCommands);
        CopyImageAndPathCommand = new RelayCommand(CopyCurrentImageAndPath, () => CanUseDisplayImageCommands && HasImage);
        CopyToFolderCommand = new AsyncRelayCommand(p => TransferCurrentImageAsync(ImageFileTransferMode.Copy, p as string), _ => CanUseImageCommands);
        MoveToFolderCommand = new AsyncRelayCommand(p => TransferCurrentImageAsync(ImageFileTransferMode.Move, p as string), _ => CanUseImageCommands);
        SetAsWallpaperCommand = new AsyncRelayCommand(SetAsWallpaperAsync, _ => CanUseImageCommands);
        SetWallpaperOnMonitorCommand = new AsyncRelayCommand(SetWallpaperOnMonitorAsync, _ => CanUseImageCommands);
        ReloadCommand = new AsyncRelayCommand(ReloadCurrentAsync, () => CanUseImageCommands);
        PrintCommand = new RelayCommand(PrintCurrent, () => CanUseDisplayImageCommands);
        PrintDefaultCommand = new RelayCommand(PrintCurrentToDefault, () => CanUseDisplayImageCommands);
        SendToEmailCommand = new RelayCommand(SendCurrentToEmail, () => CanUseImageCommands);
        ShareCommand = new AsyncRelayCommand(ShareAsync, () => CanUseImageCommands && CanShare);
        RunExportActionCommand = new AsyncRelayCommand(p => RunExportActionAsync(p as PluginMenuItem), p => p is PluginMenuItem && CanUseImageCommands);
        SaveAsCopyCommand = new AsyncRelayCommand(SaveAsCopyAsync, () => CanUseDisplayImageCommands);
        OpenExportWorkbenchCommand = new RelayCommand(OpenExportWorkbench, () => CanUseDisplayImageCommands);
        CheckForUpdatesCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(userInitiated: true), () => !IsCheckingForUpdates);
        OpenLatestUpdateCommand = new RelayCommand(_updateCheck.OpenLatestUpdate, () => HasUpdateAvailable && !IsCheckingForUpdates);
        RefreshCommand = new RelayCommand(RefreshFolder, () => CanRefreshFolder);
        CommitRenameCommand = new RelayCommand(() => { _renameEditor.StopTimer(); FlushPendingRename(); }, () => !IsOperationBusy);
        CancelRenameCommand = new RelayCommand(CancelRenameEdit);
        UnlockExtensionCommand = new RelayCommand(() => IsExtensionUnlocked = !IsExtensionUnlocked);
        ToastUndoCommand = new RelayCommand(UndoFromToast, () => HasToastUndo && !IsOperationBusy);
        ToastActionCommand = new RelayCommand(RunToastAction, () => HasToastAction && !IsOperationBusy);
        UndoRenameCommand = new RelayCommand(p => UndoOne(p as RenameService.UndoEntry), p => p is RenameService.UndoEntry && !IsOperationBusy);
        AboutCommand = new RelayCommand(ShowAboutWindow);
        StartCompareCommand = new RelayCommand(StartCompareWithNext, () => CanStartCompareWithNext);
        CompareWithCommand = new RelayCommand(StartCompareWithPickedFile, () => CanUseCompareMode);
        MeasureDifferenceCommand = new AsyncRelayCommand(MeasureDifferenceAsync, () => ShowMeasureDifference && !IsOperationBusy);
        ExitCompareCommand = new RelayCommand(() => ClearCompareMode(showToast: true), () => IsCompareMode);
        SwapCompareCommand = new RelayCommand(SwapComparePair, () => CanSwapComparePair);
        ToggleCompareOverlayCommand = new RelayCommand(() => IsCompareOverlayMode = !IsCompareOverlayMode, () => IsCompareMode);
        IncreaseCompareOpacityCommand = new RelayCommand(() => AdjustCompareOverlayOpacity(0.05), () => IsCompareMode);
        DecreaseCompareOpacityCommand = new RelayCommand(() => AdjustCompareOverlayOpacity(-0.05), () => IsCompareMode);
        ToggleOverlayModeCommand = new RelayCommand(() => IsPinnedOverlayMode = !IsPinnedOverlayMode, () => CanUseOverlayMode || IsPinnedOverlayMode);
        ExitOverlayModeCommand = new RelayCommand(ExitOverlayMode, () => IsPinnedOverlayMode);
        OpenReferenceBoardCommand = new RelayCommand(OpenReferenceBoard);
        OpenLightTableCommand = new RelayCommand(OpenLightTable, () => CanOpenLightTable);
        SetRatingCommand = new RelayCommand(p => { if (TryParseRating(p, out var rating)) SetRating(rating); }, p => CanSetPhotoFlags && TryParseRating(p, out _));
        SetColorLabelCommand = new RelayCommand(p => SetColorLabel(p as string), p => CanSetPhotoFlags && PhotoFlagSidecar.TryNormalizeLabel(p as string, out _));
        TogglePickCommand = new RelayCommand(TogglePick, () => CanSetPhotoFlags);
        ToggleRejectCommand = new RelayCommand(ToggleReject, () => CanSetPhotoFlags);
        ClearContentKindCommand = new RelayCommand(ClearContentKind, () => CanClearContentKind);
        OpenDuplicateCleanupCommand = new RelayCommand(OpenDuplicateCleanup);
        OpenFileHealthScanCommand = new RelayCommand(OpenFileHealthScan);
        OpenRecoveryCenterCommand = new RelayCommand(OpenRecoveryCenter);
        OpenModelManagerCommand = new RelayCommand(OpenModelManager);
        OpenFaceReviewCommand = new RelayCommand(OpenFaceReview);
        OpenSemanticSearchCommand = new RelayCommand(OpenSemanticSearch);
        CatalogService.UnreadableCatalogSetAside += (_, asidePath) =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
                Toast(Strings.Format(nameof(Strings.CatalogSetAsideToastFormat), Path.GetFileName(asidePath))));
        FindSimilarPhotosCommand = new RelayCommand(FindSimilarPhotos, () => HasImage && !IsArchiveBook && File.Exists(CurrentPath));
        OpenSmartCollectionsCommand = new RelayCommand(OpenSmartCollections);
        OpenPhotoMapCommand = new RelayCommand(OpenPhotoMap);
        OpenRenamePatternCommand = new RelayCommand(OpenRenamePattern, () => !IsOperationBusy && (_nav.Files.Count > 0 || SelectedGalleryPaths?.Invoke().Count > 1));
        OpenScanCommand = new RelayCommand(OpenScan, () => !IsOperationBusy);
        OpenGpxMatchCommand = new RelayCommand(OpenGpxMatch, () => !IsOperationBusy && (_nav.Files.Count > 0 || SelectedGalleryPaths?.Invoke().Count > 1));
        OpenShiftCaptureTimeCommand = new RelayCommand(OpenShiftCaptureTime, () => !IsOperationBusy && (_nav.Files.Count > 0 || SelectedGalleryPaths?.Invoke().Count > 1));
        OpenTagGraphCommand = new RelayCommand(OpenTagGraph);
        OpenImportInboxCommand = new RelayCommand(OpenImportInbox);
        OpenMacroActionsCommand = new RelayCommand(OpenMacroActions);
        OpenBatchProcessorCommand = new RelayCommand(OpenBatchProcessor);
        OpenContactSheetCommand = new RelayCommand(OpenContactSheet, () => CanOpenContactSheet);
        OpenPrintLayoutCommand = new RelayCommand(OpenPrintLayout, () => CanOpenContactSheet);
        ExportSlideshowPlayerCommand = new RelayCommand(OpenSlideshowExport, () => CanOpenContactSheet);
        OpenEditStackCommand = new RelayCommand(OpenEditStack, () => HasImage);
        OpenRecentFolderCommand = new AsyncRelayCommand(p => OpenRecentFolderAsync(p as string), p => p is string);
        OpenRecentArchiveCommand = new AsyncRelayCommand(
            p => OpenRecentArchiveAsync(p as ArchiveReadPositionService.ArchiveReadHistoryItem),
            p => p is ArchiveReadPositionService.ArchiveReadHistoryItem && !IsOperationBusy);
        OpenPreviewItemCommand = new RelayCommand(p => OpenPreviewItem(p as FolderPreviewItem), p => p is FolderPreviewItem);
        RevealPreviewItemCommand = new RelayCommand(p => RevealPreviewItem(p as FolderPreviewItem), p => p is FolderPreviewItem);
        CopyPreviewPathCommand = new RelayCommand(p => CopyPreviewPath(p as FolderPreviewItem), p => p is FolderPreviewItem);
        EnsurePreviewThumbnailCommand = new RelayCommand(p => EnsurePreviewThumbnail(p as FolderPreviewItem), p => p is FolderPreviewItem);
        SetFolderSortCommand = new RelayCommand(SetFolderSort, p => DirectorySortModeInfo.TryParseCommandParameter(p, out _));
        ToggleGalleryCommand = new RelayCommand(ToggleGallery, () => CanToggleGallery);
        CloseGalleryCommand = new RelayCommand(() => IsGalleryOpen = false, () => IsGalleryOpen);
        OpenSelectedGalleryItemCommand = new RelayCommand(OpenSelectedGalleryItem, () => IsGalleryOpen && SelectedGalleryItem is not null);
        ApplyGallerySmartFilterCommand = new RelayCommand(ApplyGallerySmartFilter, p => p is string);
        ToggleGalleryStackCommand = new RelayCommand(p => ToggleGalleryStack(p as FolderPreviewItem), p => p is FolderPreviewItem { IsStacked: true });
        UseAsStackCoverCommand = new RelayCommand(p => UseAsStackCover(p as FolderPreviewItem), p => p is FolderPreviewItem { CanBeStackCover: true });
        ClearGalleryFilterCommand = new RelayCommand(() => GalleryFilterText = "", () => HasGalleryFilter);
        ToggleFilmstripCommand = new RelayCommand(ToggleFilmstrip, () => CanToggleFilmstrip);
        ToggleMetadataHudCommand = new RelayCommand(ToggleMetadataHud, () => CanToggleMetadataHud);
        ToggleZoomLockCommand = new RelayCommand(ToggleZoomLock);
        ToggleLoupeCommand = new RelayCommand(() => RequestToggleLoupe?.Invoke(), () => RequestToggleLoupe is not null);
        ToggleTransparencyGridCommand = new RelayCommand(ToggleTransparencyGrid);
        ToggleInvertColorsCommand = new RelayCommand(ToggleInvertColors);
        ToggleSoftProofCommand = new RelayCommand(ToggleSoftProof);
        ToggleFocusPeakingCommand = new RelayCommand(ToggleFocusPeaking, () => CanUsePhotoCullingOverlays);
        ToggleGainMapOverlayCommand = new RelayCommand(ToggleGainMapOverlay, () => CanShowGainMap || IsGainMapOverlayVisible);
        ToggleExposureClippingCommand = new RelayCommand(ToggleExposureClipping, () => CanUsePhotoCullingOverlays);
        PasteFromClipboardCommand = new RelayCommand(PasteFromClipboard, () => !IsOperationBusy);
        OpenInDefaultAppCommand = new RelayCommand(OpenInDefaultApp, () => HasImage);
        OpenWithProgramCommand = new RelayCommand(parameter => OpenWithProgram(parameter as ExternalProgram), parameter => parameter is ExternalProgram && HasImage);
        AddOpenWithProgramCommand = new RelayCommand(AddOpenWithProgram, () => HasImage);
        RemoveOpenWithProgramCommand = new RelayCommand(parameter => RemoveOpenWithProgram(parameter as ExternalProgram), parameter => parameter is ExternalProgram);
        StripLocationCommand = new AsyncRelayCommand(StripLocationAsync, () => CanStripMetadata);
        StripDeviceInfoCommand = new AsyncRelayCommand(() => StripMetadataAsync(MetadataStripCategory.DeviceInfo), () => CanStripMetadata);
        StripTimestampsCommand = new AsyncRelayCommand(() => StripMetadataAsync(MetadataStripCategory.Timestamps), () => CanStripMetadata);
        StripSoftwareCommand = new AsyncRelayCommand(() => StripMetadataAsync(MetadataStripCategory.Software), () => CanStripMetadata);
        StripAllMetadataCommand = new AsyncRelayCommand(() => StripMetadataAsync(MetadataStripCategory.All), () => CanStripMetadata);
        ExtractMotionVideoCommand = new AsyncRelayCommand(ExtractMotionVideoAsync, () => IsMotionPhoto || CompanionVideoPath is not null);
        PlayMotionVideoCommand = new AsyncRelayCommand(PlayMotionVideoAsync, () => IsMotionPhoto || CompanionVideoPath is not null);
        StopMotionVideoCommand = new RelayCommand(StopMotionVideo, () => IsMotionVideoPlaying);
        SettingsCommand = new RelayCommand(ShowSettingsWindow);
        ExtractTextCommand = new AsyncRelayCommand(() => _ocrWorkflow.ToggleAsync(), () => HasImage && !IsOperationBusy && !IsCompareMode);
        ToggleCommandPaletteCommand = new RelayCommand(() => ShowCommandPalette = !ShowCommandPalette);
        InstallStoreExtensionCommand = new RelayCommand(OpenStoreExtensionPage, () => _loadErrorStoreExtension is not null);
        CycleChannelModeCommand = new RelayCommand(CycleChannelMode, () => HasDisplayImage);
        SetChannelModeCommand = new RelayCommand(p =>
        {
            if (p is ChannelMode mode) ChannelMode = mode;
            else if (p is string s && Enum.TryParse<ChannelMode>(s, true, out var parsed)) ChannelMode = parsed;
        }, _ => HasDisplayImage);

        // V30-33: slideshow commands
        ToggleSlideshowCommand = new RelayCommand(ToggleSlideshow, () => HasImage);
        StartSlideshowCommand = new RelayCommand(StartSlideshow, () => HasImage && !IsSlideshowActive);
        StopSlideshowCommand = new RelayCommand(StopSlideshow, () => IsSlideshowActive);
        PauseSlideshowCommand = new RelayCommand(PauseResumeSlideshow, () => IsSlideshowActive);
        IncreaseSlideshowIntervalCommand = new RelayCommand(() => SlideshowIntervalSeconds++, () => IsSlideshowActive && SlideshowIntervalSeconds < 60);
        DecreaseSlideshowIntervalCommand = new RelayCommand(() => SlideshowIntervalSeconds--, () => IsSlideshowActive && SlideshowIntervalSeconds > 1);
        ToggleSlideshowShuffleCommand = new RelayCommand(ToggleSlideshowShuffle, () => IsSlideshowActive);

        RefreshCommandPalette();

        // V20-02 UI consumer: seed RecentFolders from SettingsService at startup so the side
        // panel renders prior-session folders before the user opens anything.
        RefreshRecentFolders();
        RefreshRecentTransferFolders();
        RefreshArchiveReadHistory();
        RefreshExportActions();

        // A pattern run renames off the window's thread.
        // A batch rename finishes on a worker thread; the undo list belongs to this model's thread.
        _rename.Renamed += (_, e) =>
        {
            CarryStackCovers(e);
            if (_uiDispatcher.CheckAccess())
                PushUndoEntry(e);
            else
                _uiDispatcher.BeginInvoke(() => PushUndoEntry(e));
        };

        // External file add/remove/rename from Explorer or another app re-enumerates the folder.
        // Resync position chip + stale-current guard (if our current file vanished, advance).
        _nav.ListChanged += OnDirectoryListChanged;
        _nav.FileChanged += OnDirectoryFileChanged;
    }

    // V140-313: another program rated a photo; its tile reads the marks again.
    private void OnDirectoryFileChanged(object? sender, string path)
    {
        if (!_isDisposed && ShowGalleryMarks)
            _folderPreview.MarksSourceChanged(path);
    }

    private void OnDirectoryListChanged(object? sender, EventArgs e)
    {
        if (_isDisposed) return;

        // A dropped share or an unplugged drive: the last list and picture stay up with a note
        // while the navigator keeps trying the folder. The files aren't gone, only out of reach.
        if (_nav.FolderUnreachable)
        {
            ShowSecondaryStatus(
                Strings.MainSecondaryFolderUnavailable,
                Strings.MainSecondaryFolderUnavailableDetail,
                SecondaryStatusToneKind.Warning,
                "\uE783",
                SecondaryStatusSource.FolderAvailability);
            return;
        }

        ClearSecondaryStatus(SecondaryStatusSource.FolderAvailability);
        Raise(nameof(PositionText));
        RaiseRawJpegPairState();
        var currentAvailabilityChanged = RefreshCurrentPathExists();
        var compareAvailabilityChanged = RefreshComparePathExists();

        if (CurrentPath is not null && !HasImage)
        {
            // Current file was deleted externally — pick whatever slot the navigator landed on.
            LoadNavigatorCurrentAfterRemoval();
        }
        else
        {
            RefreshFolderPreview();
            if (currentAvailabilityChanged)
                RaiseCurrentPathState();
            if (compareAvailabilityChanged)
                RaiseCompareState();
        }
    }

    // -------------------- Image state --------------------

    private ImageSource? _currentImage;
    public ImageSource? CurrentImage
    {
        get => _currentImage;
        private set
        {
            if (Set(ref _currentImage, value))
            {
                Raise(nameof(CurrentDrawing));
                Raise(nameof(HasDisplayImage));
                Raise(nameof(CanUseInspector));
                Raise(nameof(CanUseSelection));
                Raise(nameof(CanUseCrop));
                Raise(nameof(CanApplyRotationToFile));
                Raise(nameof(CanUseExposureBrush));
                Raise(nameof(CanUseRedEyeCorrection));
                Raise(nameof(CanUseRetouch));
                Raise(nameof(CanUseOverlayMode));
                Raise(nameof(CanUsePhotoCullingOverlays));
                RaiseCompareState();
                Raise(nameof(CanToggleMetadataHud));
                Raise(nameof(ShowMetadataHud));
                Raise(nameof(ShowArchiveContinuousReader));
                Raise(nameof(ShowPrimaryImageCanvas));
                CommandManager.InvalidateRequerySuggested();
                RefreshPhotoCullingOverlay();
            }
        }
    }

    // Filters and edits replace the loaded picture with pixels its drawing knows nothing about.
    private (ImageSource? Image, ScalableDrawing? Drawing) _loadedDrawing;

    /// <summary>The drawing <see cref="CurrentImage"/> shows as it is, or null for anything else.</summary>
    public ScalableDrawing? CurrentDrawing
        => ReferenceEquals(CurrentImage, _loadedDrawing.Image) ? _loadedDrawing.Drawing : null;

    // -------------------- Channel isolation (V20-28) --------------------
    // Stores the unfiltered image so channel mode changes can reapply without reloading.
    private ImageSource? _rawImage;

    private ChannelMode _channelMode = ChannelMode.Normal;
    public ChannelMode ChannelMode
    {
        get => _channelMode;
        set
        {
            if (Set(ref _channelMode, value))
            {
                Raise(nameof(ChannelModeLabel));
                Raise(nameof(IsChannelIsolated));
                ReapplyChannelIsolation();
            }
        }
    }

    public string ChannelModeLabel => _channelMode switch
    {
        ChannelMode.Red => "R",
        ChannelMode.Green => "G",
        ChannelMode.Blue => "B",
        ChannelMode.Alpha => "A",
        _ => ""
    };

    public bool IsChannelIsolated => _channelMode != ChannelMode.Normal;

    public ICommand CycleChannelModeCommand { get; }
    public ICommand SetChannelModeCommand { get; }

    private void CycleChannelMode()
    {
        ChannelMode = _channelMode switch
        {
            ChannelMode.Normal => ChannelMode.Red,
            ChannelMode.Red => ChannelMode.Green,
            ChannelMode.Green => ChannelMode.Blue,
            ChannelMode.Blue => ChannelMode.Alpha,
            ChannelMode.Alpha => ChannelMode.Normal,
            _ => ChannelMode.Normal
        };
    }

    /// <summary>
    /// Sets the raw image and applies the current channel isolation filter.
    /// All code paths that load or clear the displayed image should call this
    /// instead of assigning <see cref="CurrentImage"/> directly.
    /// </summary>
    private void SetCurrentImageWithChannel(ImageSource? image)
    {
        _rawImage = image;
        if (image is BitmapSource bitmap && _channelMode != ChannelMode.Normal)
            CurrentImage = ChannelIsolationService.Isolate(bitmap, _channelMode) ?? image;
        else
            CurrentImage = image;
    }

    /// <summary>
    /// Re-applies channel isolation to the cached raw image when the user
    /// changes <see cref="ChannelMode"/> without navigating to a new file.
    /// </summary>
    private void ReapplyChannelIsolation()
    {
        if (_rawImage is null)
            return;

        if (_rawImage is BitmapSource bitmap && _channelMode != ChannelMode.Normal)
            CurrentImage = ChannelIsolationService.Isolate(bitmap, _channelMode) ?? _rawImage;
        else
            CurrentImage = _rawImage;
    }

    private TilePyramidInfo? _currentTilePyramid;
    public TilePyramidInfo? CurrentTilePyramid
    {
        get => _currentTilePyramid;
        private set
        {
            if (Set(ref _currentTilePyramid, value))
            {
                Raise(nameof(IsTilePyramidActive));
                Raise(nameof(HasDisplayImage));
                Raise(nameof(CanUseInspector));
                Raise(nameof(CanUseSelection));
                Raise(nameof(CanUseCrop));
                Raise(nameof(CanApplyRotationToFile));
                Raise(nameof(CanUseExposureBrush));
                Raise(nameof(CanUseRedEyeCorrection));
                Raise(nameof(CanUseRetouch));
                Raise(nameof(CanUseOverlayMode));
                Raise(nameof(CanUsePhotoCullingOverlays));
                RaiseCompareState();
                Raise(nameof(CanToggleMetadataHud));
                Raise(nameof(ShowMetadataHud));
                CommandManager.InvalidateRequerySuggested();
                RefreshPhotoCullingOverlay();
                RefreshSlideImages(value);
            }
        }
    }

    public bool IsTilePyramidActive => CurrentTilePyramid is not null;

    private int _slideImagesGeneration;

    /// <summary>A whole slide's label, macro and thumbnail images, read in the decode host after it opens.</summary>
    public ObservableCollection<SlideImage> SlideImages { get; } = [];

    public bool HasSlideImages => SlideImages.Count > 0;

    private void RefreshSlideImages(TilePyramidInfo? pyramid)
    {
        var generation = ++_slideImagesGeneration;
        if (SlideImages.Count > 0)
        {
            SlideImages.Clear();
            Raise(nameof(HasSlideImages));
        }

        if (pyramid?.SlideImages is not { Count: > 0 })
            return;

        _ = Task.Run(() => WholeSlideService.ReadAssociatedImages(pyramid)).ContinueWith(task => _uiDispatcher.BeginInvoke(() =>
        {
            if (generation != _slideImagesGeneration || _isDisposed || !task.IsCompletedSuccessfully)
                return;

            foreach (var image in task.Result)
                SlideImages.Add(image);
            Raise(nameof(HasSlideImages));
        }), TaskScheduler.Default);
    }

    // Animated-frame payload. Non-null when the current file is a multi-frame GIF / APNG /
    // animated WebP. ZoomPanImage renders the selected frame through view-model state so the
    // side-panel timeline, shortcuts, and copy/export actions share one source of truth.
    private AnimationSequence? _currentAnimation;
    public AnimationSequence? CurrentAnimation
    {
        get => _currentAnimation;
        private set
        {
            if (Set(ref _currentAnimation, value))
            {
                RefreshAnimationWorkbench(value);
                Raise(nameof(IsAnimated));
                Raise(nameof(AnimationFrameCountText));
                RaiseAnimationWorkbenchState();
                Raise(nameof(CanUsePhotoCullingOverlays));
                RefreshPhotoCullingOverlay();
            }
        }
    }

    // IsAnimated mirrors ZoomPanImage.OnAnimationChanged's `Frames.Count < 2` early-return so
    // a defensive 1-frame sequence never claims animation in the chip when the canvas isn't
    // actually playing. ImageLoader.TryLoadAnimated already returns null for <2 frames; this
    // guards future code paths that bypass the loader.
    public bool IsAnimated => CurrentAnimation is { Frames.Count: >= 2 };

    private MotionPhotoInfo? _motionPhoto;
    public bool IsMotionPhoto => _motionPhoto is not null;
    public string? CompanionVideoPath { get; private set; }

    private string? _motionVideoPath;
    public string? MotionVideoPath
    {
        get => _motionVideoPath;
        private set { _motionVideoPath = value; Raise(); Raise(nameof(IsMotionVideoPlaying)); }
    }
    public bool IsMotionVideoPlaying => _motionVideoPath is not null;

    // V20-15-Loop: surface LoopCount on the existing animated chip. GIF convention is
    // LoopCount=0 → infinite (rendered as "loops"); any positive value is the exact iteration
    // count (rendered as "plays Mx"). Mirrors the ternary in ZoomPanImage.OnAnimationChanged
    // where we already honor the count via RepeatBehavior.Forever vs new RepeatBehavior(N).
    public string AnimationFrameCountText
    {
        get
        {
            // Same gate as IsAnimated — chip text is meaningful only when the canvas would
            // actually animate.
            if (!IsAnimated) return "";
            var n = CurrentAnimation!.Frames.Count;
            var frames = Strings.Format(nameof(Strings.MainAnimFramesFormat), n);
            var loop = CurrentAnimation.LoopCount <= 0
                ? Strings.MainAnimLoops
                : Strings.Format(nameof(Strings.MainAnimPlaysTimesFormat), CurrentAnimation.LoopCount);
            return $"{frames} \u00B7 {loop}";
        }
    }

    public ObservableCollection<AnimationFrameItem> AnimationFrames { get; } = new();

    private int _currentAnimationFrameIndex;
    public int CurrentAnimationFrameIndex
    {
        get => _currentAnimationFrameIndex;
        set => SelectAnimationFrame(value, pause: false);
    }

    public double AnimationScrubberValue
    {
        get => CurrentAnimationFrameIndex;
        set => SelectAnimationFrame((int)Math.Round(value), pause: true);
    }

    public double AnimationFrameSliderMaximum
        => IsAnimated ? Math.Max(0, CurrentAnimation!.Frames.Count - 1) : 0;

    private bool _isAnimationPlaying;
    public bool IsAnimationPlaying
    {
        get => _isAnimationPlaying;
        set
        {
            if (!IsAnimated && value)
                value = false;

            if (!Set(ref _isAnimationPlaying, value))
                return;

            if (value)
            {
                _animationCompletedLoops = 0;
                RestartAnimationTimer();
            }
            else
            {
                _animationTimer.Stop();
            }

            Raise(nameof(AnimationPlaybackText));
            Raise(nameof(AnimationWorkbenchStatusText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private double _animationPlaybackSpeed = 1.0;
    public double AnimationPlaybackSpeed
    {
        get => _animationPlaybackSpeed;
        set
        {
            var clamped = AnimationWorkbenchService.ClampPlaybackSpeed(value);
            if (!Set(ref _animationPlaybackSpeed, clamped))
                return;

            Raise(nameof(AnimationPlaybackSpeedText));
            Raise(nameof(AnimationWorkbenchStatusText));
            if (IsAnimationPlaying)
                RestartAnimationTimer();
        }
    }

    private int _animationCompletedLoops;

    public bool CanStepAnimationFrame => IsAnimated;
    public string AnimationPlaybackText => IsAnimationPlaying ? Strings.MainAnimPause : Strings.MainAnimPlay;
    public string AnimationPlaybackSpeedText => AnimationWorkbenchService.FormatSpeed(AnimationPlaybackSpeed);
    public string SelectedAnimationFrameText => AnimationWorkbenchService.FormatFramePosition(
        CurrentAnimationFrameIndex,
        CurrentAnimation?.Frames.Count ?? 0);
    public string SelectedAnimationFrameDelayText => IsAnimated
        ? AnimationWorkbenchService.FormatDelay(CurrentAnimation!.Delays[CurrentAnimationFrameIndex])
        : "";
    public string SelectedAnimationTimestampText => IsAnimated
        ? AnimationWorkbenchService.FormatTimestamp(CurrentAnimation!.Delays, CurrentAnimationFrameIndex)
        : "";
    public string AnimationWorkbenchStatusText
    {
        get
        {
            if (!IsAnimated)
                return Strings.MainAnimWorkbenchEmpty;

            var state = IsAnimationPlaying ? Strings.MainAnimPlay : Strings.MainAnimPause;
            return Strings.Format(nameof(Strings.MainAnimWorkbenchStatusFormat), state, AnimationPlaybackSpeedText, SelectedAnimationFrameText, SelectedAnimationFrameDelayText);
        }
    }

    public BitmapSource? SelectedAnimationFrame
        => IsAnimated ? CurrentAnimation!.Frames[CurrentAnimationFrameIndex] : null;

    private int _pageIndex;
    public int PageIndex
    {
        get => _pageIndex;
        private set
        {
            if (Set(ref _pageIndex, value))
            {
                RaisePageState();
            }
        }
    }

    private int _pageCount = 1;
    public int PageCount
    {
        get => _pageCount;
        private set
        {
            if (Set(ref _pageCount, Math.Max(1, value)))
            {
                RaisePageState();
            }
        }
    }

    private string _pageLabel = Strings.MainPageLabel;
    public string PageLabel
    {
        get => _pageLabel;
        private set
        {
            if (Set(ref _pageLabel, string.IsNullOrWhiteSpace(value) ? Strings.MainPageLabel : value))
            {
                Raise(nameof(PagePositionText));
            }
        }
    }

    private int _pageSpan = 1;
    public int PageSpan
    {
        get => _pageSpan;
        private set
        {
            if (Set(ref _pageSpan, Math.Max(1, value)))
            {
                RaisePageState();
            }
        }
    }

    public bool HasMultiplePages => PageCount > 1;
    public bool HasPreviousPage => HasMultiplePages && PageIndex > 0;
    public bool HasNextPage => HasMultiplePages && PageIndex + PageSpan < PageCount;
    public string PagePositionText
    {
        get
        {
            if (!HasMultiplePages) return "";
            if (PageSpan <= 1) return $"{PageLabel} {PageIndex + 1} / {PageCount}";
            var end = Math.Min(PageIndex + PageSpan, PageCount);
            return $"{PageLabel} {PageIndex + 1}-{end} / {PageCount}";
        }
    }
    public bool IsArchiveBook => CurrentPath is not null && SupportedImageFormats.IsArchive(CurrentPath) && HasMultiplePages;
    public bool ShowArchiveContinuousReader => ArchiveContinuousModeEnabled && IsArchiveBook && HasDisplayImage && !ShowCompareMode;
    public bool ShowArchivePagedControls => IsArchiveBook && !ArchiveContinuousModeEnabled;
    public bool ShowPrimaryImageCanvas => !ShowCompareMode && !ShowArchiveContinuousReader;
    public bool CanTurnLeftBookPage => IsArchiveBook && IsFreeToNavigate &&
        (ArchiveRightToLeft ? HasNextPage || CanRollToNextArchive : HasPreviousPage || CanRollToPreviousArchive);
    public bool CanTurnRightBookPage => IsArchiveBook && IsFreeToNavigate &&
        (ArchiveRightToLeft ? HasPreviousPage || CanRollToPreviousArchive : HasNextPage || CanRollToNextArchive);

    // V110-12: past either end of a comic book, Next and Previous open the neighbouring
    // archive in folder order (loose pictures skipped, no wrap), so a numbered series reads
    // straight through. Right-to-left and continuous reading turn pages through the same pair.
    private bool CanRollToNextArchive => !HasNextPage && FindAdjacentArchiveIndex(1) >= 0;
    private bool CanRollToPreviousArchive => !HasPreviousPage && FindAdjacentArchiveIndex(-1) >= 0;

    private int FindAdjacentArchiveIndex(int direction)
    {
        if (!IsArchiveBook)
            return -1;

        var files = _nav.Files;
        for (var index = _nav.CurrentIndex + direction; index >= 0 && index < files.Count; index += direction)
        {
            if (SupportedImageFormats.IsArchive(files[index]))
                return index;
        }

        return -1;
    }
    public string LeftBookPageTurnTooltip => _archiveReader.LeftBookPageTurnTooltip;
    public string RightBookPageTurnTooltip => _archiveReader.RightBookPageTurnTooltip;
    public string ArchivePageTurnModeText => _archiveReader.ArchivePageTurnModeText;
    public string ArchivePageTurnModeHint => _archiveReader.ArchivePageTurnModeHint;
    public string ArchiveOldScanFilterText => _archiveReader.ArchiveOldScanFilterText;
    public string ArchiveOldScanFilterHint => _archiveReader.ArchiveOldScanFilterHint;
    public string ArchiveSpreadModeText => _archiveReader.ArchiveSpreadModeText;
    public string ArchiveSpreadModeHint => _archiveReader.ArchiveSpreadModeHint;
    public string ArchiveContinuousModeText => _archiveReader.ArchiveContinuousModeText;
    public string ArchiveContinuousModeHint => _archiveReader.ArchiveContinuousModeHint;
    public string CurrentArchiveProgressText => IsArchiveBook
        ? Strings.Format(nameof(Strings.MainArchiveReadingFormat), Path.GetFileName(CurrentPath), PagePositionText)
        : "";
    public int PageNumber
    {
        get => PageIndex + 1;
        set
        {
            if (!HasMultiplePages || IsOperationBusy) return;
            var target = Math.Clamp(value, 1, PageCount) - 1;
            if (target == PageIndex) return;
            _ = GoToPageAsync(target, Strings.MainOpLoadingPage);
        }
    }

    private void RaisePageState()
    {
        Raise(nameof(HasMultiplePages));
        Raise(nameof(HasPreviousPage));
        Raise(nameof(HasNextPage));
        Raise(nameof(PagePositionText));
        Raise(nameof(PageNumber));
        Raise(nameof(PageSpan));
        Raise(nameof(IsArchiveBook));
        Raise(nameof(ShowArchiveContinuousReader));
        Raise(nameof(ShowArchivePagedControls));
        Raise(nameof(ShowPrimaryImageCanvas));
        Raise(nameof(CanUseCrop));
        Raise(nameof(CanApplyRotationToFile));
        Raise(nameof(CanUseExposureBrush));
        Raise(nameof(CanUseRedEyeCorrection));
        Raise(nameof(CanUseRetouch));
        Raise(nameof(CanTurnLeftBookPage));
        Raise(nameof(CanTurnRightBookPage));
        Raise(nameof(CurrentArchiveProgressText));
        CommandManager.InvalidateRequerySuggested();
    }

    private string? _currentPath;
    private bool _currentPathExists;
    public string? CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (EqualityComparer<string?>.Default.Equals(_currentPath, value))
                return;

            _currentPath = value;
            RefreshCurrentPathExists();
            // RD-09: remember the last real image so an opt-in session restore can reopen it.
            // Only persist a file that actually decoded and is being viewed normally: a present-but-
            // undecodable file (load failed) or a transient --peek target must not become the restore
            // target, or the next no-arg launch reopens a known-bad file or promotes a peek to a session.
            if (_currentPathExists && value is not null && HasDisplayImage && !IsPeekMode)
                _settings.SetString(Keys.LastImagePath, value);
            Raise(nameof(CurrentPath));
            SetFrameLayout(_frameLayout); // a rename keeps the content, a new file reports its own on load
            RaiseCurrentPathState();
        }
    }

    public bool HasImage => _currentPathExists;
    public bool HasDisplayImage => CurrentImage is not null || IsTilePyramidActive;
    public bool CanUseInspector => CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy && !IsCompareMode;
    public bool CanUseSelection => CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy && !IsCompareMode;
    public bool CurrentFormatSupportsCrop => CurrentPath is not null && CropBlockedText is null;

    /// <summary>The other file of the RAW+JPEG pair on screen, or null when the file stands alone.</summary>
    public string? RawJpegPairCompanionPath => _nav.GetPairCompanion(CurrentPath);
    public bool IsRawJpegPair => RawJpegPairCompanionPath is not null;
    public string RawJpegPairSwitchText =>
        CurrentPath is not null && SupportedImageFormats.IsRawExtension(Path.GetExtension(CurrentPath))
            ? (_nav.IsHeifPair(CurrentPath) ? Strings.MainUiRawJpegPairShowHeif : Strings.MainUiRawJpegPairShowJpeg)
            : Strings.MainUiRawJpegPairShowRaw;
    /// <summary>"RAW+HEIF" for a RAW paired with a HEIF (V140-283), otherwise "RAW+JPEG".</summary>
    public string RawJpegPairBadgeText =>
        _nav.IsHeifPair(CurrentPath) ? Strings.MainUiRawHeifPairBadge : Strings.MainUiRawJpegPairBadge;

    private void RaiseRawJpegPairState()
    {
        Raise(nameof(RawJpegPairCompanionPath));
        Raise(nameof(IsRawJpegPair));
        Raise(nameof(RawJpegPairSwitchText));
        Raise(nameof(RawJpegPairBadgeText));
    }

    private FrameLayout _frameLayout;

    /// <summary>
    /// Why rotation and metadata edits can't be written into the open file, or null when they can.
    /// </summary>
    public string? InPlaceEditBlockedText { get; private set; }

    /// <summary>Why the open file can't be cropped in place, or null when it can.</summary>
    public string? CropBlockedText { get; private set; }

    private void SetFrameLayout(FrameLayout layout)
    {
        _frameLayout = layout;
        InPlaceEditBlockedText = CurrentPath is null ? null : InPlaceImageFile.GetBlockReason(CurrentPath, layout);
        CropBlockedText = CurrentPath is null ? null : InPlaceImageFile.GetCropBlockReason(CurrentPath, layout);
        Raise(nameof(InPlaceEditBlockedText));
        Raise(nameof(CropBlockedText));
        Raise(nameof(CropModeHelpText));
        RaiseImageToolState();
    }

    private bool CanUsePixelEditTools => HasImage && CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy && !IsArchiveBook && !IsPeekMode && !IsCompareMode;
    public bool CanUseCrop => CanUsePixelEditTools && CurrentFormatSupportsCrop;
    public bool CanApplyRotationToFile =>
        CanUsePixelEditTools &&
        CurrentPath is not null &&
        InPlaceEditBlockedText is null &&
        NormalizeRotationForWriteback(Rotation) != 0;
    private bool CanUseResize => CanUsePixelEditTools;
    private bool CanUseAdjustments => CanUsePixelEditTools;
    private bool CanUseEffects => CanUsePixelEditTools;
    private bool CanUseAutoEnhance => CanUsePixelEditTools;
    private bool CanUseAnnotations => CanUsePixelEditTools;
    private bool CanUsePerspective => CanUsePixelEditTools;
    public bool CanUseExposureBrush => CanUsePixelEditTools;
    public bool CanUseRedEyeCorrection => CanUsePixelEditTools;
    public bool CanUseRetouch => CanUsePixelEditTools;
    public bool IsViewerEmpty => CurrentPath is null;
    public bool CanRefreshFolder => (CurrentPath is not null || _nav.Count > 0) && !IsOperationBusy;

    private bool CanUseImageCommands => HasImage && !IsOperationBusy;

    // V140-263: a picture that is still decoding gives way to next and previous. Any other
    // operation that holds the busy state, such as a write, still blocks them.
    private bool CanNavigateImages => HasImage && IsFreeToNavigate;

    // V140-263, V140-305: nothing is busy, or only a decode that a picture or page turn replaces.
    private bool IsFreeToNavigate => !IsOperationBusy || _replaceableLoad is not null;
    private bool CanStripMetadata => CanUseImageCommands && InPlaceEditBlockedText is null;
    private bool CanUseDisplayImageCommands => CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy;
    public bool CanUsePhotoCullingOverlays => CanUseDisplayImageCommands && !IsCompareMode && !IsAnimated;

    private bool RefreshCurrentPathExists()
    {
        var exists = !string.IsNullOrEmpty(_currentPath) && File.Exists(_currentPath);
        if (_currentPathExists == exists)
            return false;

        _currentPathExists = exists;
        return true;
    }

    private void RaiseCurrentPathState()
    {
        Raise(nameof(HasImage));
        Raise(nameof(CurrentFileName));
        Raise(nameof(ImageAccessibleName));
        Raise(nameof(CurrentFolder));
        Raise(nameof(PositionText));
        Raise(nameof(IsViewerEmpty));
        Raise(nameof(CanRefreshFolder));
        Raise(nameof(WindowTitle));
        Raise(nameof(IsArchiveBook));
        Raise(nameof(ShowArchiveContinuousReader));
        Raise(nameof(ShowArchivePagedControls));
        Raise(nameof(ShowPrimaryImageCanvas));
        Raise(nameof(CanTurnLeftBookPage));
        Raise(nameof(CanTurnRightBookPage));
        Raise(nameof(CurrentArchiveProgressText));
        Raise(nameof(CanUseCrop));
        Raise(nameof(CurrentFormatSupportsCrop));
        Raise(nameof(CanApplyRotationToFile));
        Raise(nameof(CanUseExposureBrush));
        Raise(nameof(CanUseRedEyeCorrection));
        Raise(nameof(CanUseRetouch));
        RaiseRawJpegPairState();
        RaiseCompareState();
        CommandManager.InvalidateRequerySuggested();
    }

    private string _operationStatusTitle = "";
    public string OperationStatusTitle
    {
        get => _operationStatusTitle;
        private set
        {
            if (Set(ref _operationStatusTitle, value))
                Raise(nameof(ShowOperationStatus));
        }
    }

    private string _operationStatusDetail = "";
    public string OperationStatusDetail
    {
        get => _operationStatusDetail;
        private set
        {
            if (Set(ref _operationStatusDetail, value))
                Raise(nameof(ShowOperationStatus));
        }
    }

    private bool _isOperationBusy;
    private bool _displayColorReloadPending;
    private bool _removalLoadPending;
    public bool IsOperationBusy
    {
        get => _isOperationBusy;
        private set
        {
            if (Set(ref _isOperationBusy, value))
            {
                Raise(nameof(ShowOperationStatus));
                Raise(nameof(CanRefreshFolder));
                Raise(nameof(CanUseInspector));
                Raise(nameof(CanUseSelection));
                Raise(nameof(CanUseCrop));
                Raise(nameof(CurrentFormatSupportsCrop));
                Raise(nameof(CanApplyRotationToFile));
                Raise(nameof(CanUseExposureBrush));
                Raise(nameof(CanUseRedEyeCorrection));
                Raise(nameof(CanUseRetouch));
                Raise(nameof(CanUseOverlayMode));
                RaiseCompareState();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool ShowOperationStatus => IsOperationBusy
        && (!string.IsNullOrWhiteSpace(OperationStatusTitle)
            || !string.IsNullOrWhiteSpace(OperationStatusDetail));

    public enum SecondaryStatusToneKind { Info, Success, Warning, Error }
    private enum SecondaryStatusSource { None, UserFlow, UpdateCheck, FolderPreview, FolderAvailability }

    private string _secondaryStatusTitle = "";
    private SecondaryStatusSource _secondaryStatusSource;
    public string SecondaryStatusTitle
    {
        get => _secondaryStatusTitle;
        private set
        {
            if (Set(ref _secondaryStatusTitle, value))
                Raise(nameof(HasSecondaryStatus));
        }
    }

    private string _secondaryStatusDetail = "";
    public string SecondaryStatusDetail
    {
        get => _secondaryStatusDetail;
        private set
        {
            if (Set(ref _secondaryStatusDetail, value))
                Raise(nameof(HasSecondaryStatus));
        }
    }

    private string _secondaryStatusIcon = "\uE946";
    public string SecondaryStatusIcon
    {
        get => _secondaryStatusIcon;
        private set => Set(ref _secondaryStatusIcon, value);
    }

    private SecondaryStatusToneKind _secondaryStatusTone = SecondaryStatusToneKind.Info;
    public SecondaryStatusToneKind SecondaryStatusTone
    {
        get => _secondaryStatusTone;
        private set => Set(ref _secondaryStatusTone, value);
    }

    public bool HasSecondaryStatus
        => !string.IsNullOrWhiteSpace(SecondaryStatusTitle)
            || !string.IsNullOrWhiteSpace(SecondaryStatusDetail);

    private int _activityRunningCount;
    public int ActivityRunningCount { get => _activityRunningCount; private set => Set(ref _activityRunningCount, value); }

    private int _activityFaultedCount;
    public int ActivityFaultedCount { get => _activityFaultedCount; private set => Set(ref _activityFaultedCount, value); }

    public bool HasBackgroundActivity => _activityRunningCount > 0 || _activityFaultedCount > 0;

    private string _activitySummaryText = "";
    public string ActivitySummaryText { get => _activitySummaryText; private set => Set(ref _activitySummaryText, value); }

    private IReadOnlyList<BackgroundJobEntry> _activityJobs = Array.Empty<BackgroundJobEntry>();
    public IReadOnlyList<BackgroundJobEntry> ActivityJobs { get => _activityJobs; private set => Set(ref _activityJobs, value); }

    private void RefreshBackgroundActivity()
    {
        var all = BackgroundJobsService.GetAll(8);
        var running = all.Count(j => j.State == BackgroundJobState.Running);
        var faulted = all.Count(j => j.State == BackgroundJobState.Faulted);

        ActivityRunningCount = running;
        ActivityFaultedCount = faulted;
        ActivitySummaryText = BackgroundJobsService.BuildSummaryText();
        ActivityJobs = all;
        Raise(nameof(HasBackgroundActivity));
    }

    private void OnBackgroundJobsChanged(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        _uiDispatcher.BeginInvoke(RefreshBackgroundActivity);
    }

    public string FirstRunPrivacyText => _settings.GetBool(Keys.UpdateCheckEnabled, false)
        ? Strings.MainFirstRunPrivacyOn
        : Strings.MainFirstRunPrivacyOff;

    public string FirstRunFormatStatusText => CodecCapabilityService.BuildOverviewText();
    public string FirstRunOcrStatusText => OcrCapabilityService.BuildOverviewText();
    public string FirstRunDocumentStatusText => CodecCapabilityService.BuildDocumentStatusText();
    public string FirstRunRecoveryText => Strings.MainFirstRunRecovery;

    // First-run gesture hint. Flipped true exactly once — the first time an image successfully
    // lands in the viewport. The view animates the hint in, then fades it out after 2.4 s.
    private bool _hasShownGestureHint;
    private bool _hasShownWicJpegUpdateWarning;
    private bool _showGestureHint;
    public bool ShowGestureHint
    {
        get => _showGestureHint;
        private set => Set(ref _showGestureHint, value);
    }

    // V15-03: keyboard cheatsheet overlay toggled by `?`. Dismissed on any key or click.
    private bool _showCheatsheet;
    public bool ShowCheatsheet
    {
        get => _showCheatsheet;
        set => Set(ref _showCheatsheet, value);
    }

    // V20-29: command palette overlay — Ctrl+Shift+P opens, Escape/Enter/click dismisses.
    private IReadOnlyDictionary<string, string> _shortcutTexts = new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> ShortcutTexts
    {
        get => _shortcutTexts;
        private set => Set(ref _shortcutTexts, value);
    }

    public string PreviousNextShortcutText => ShortcutPairText(CommandIds.Previous, CommandIds.Next);
    public string FirstLastShortcutText => ShortcutPairText(CommandIds.First, CommandIds.Last);

    private List<CommandPaletteItem> _commandPaletteRegistry = new();

    private bool _showCommandPalette;
    public bool ShowCommandPalette
    {
        get => _showCommandPalette;
        set
        {
            if (Set(ref _showCommandPalette, value))
            {
                if (value)
                {
                    CommandPaletteFilterText = "";
                    SelectedCommandPaletteIndex = 0;
                    RefreshCommandPaletteItems();
                }
            }
        }
    }

    private string _commandPaletteFilterText = "";
    public string CommandPaletteFilterText
    {
        get => _commandPaletteFilterText;
        set
        {
            if (Set(ref _commandPaletteFilterText, value))
            {
                RefreshCommandPaletteItems();
                SelectedCommandPaletteIndex = 0;
            }
        }
    }

    private int _selectedCommandPaletteIndex;
    public int SelectedCommandPaletteIndex
    {
        get => _selectedCommandPaletteIndex;
        set => Set(ref _selectedCommandPaletteIndex, value);
    }

    private List<CommandPaletteItem> _filteredCommandPaletteItems = new();
    public List<CommandPaletteItem> FilteredCommandPaletteItems
    {
        get => _filteredCommandPaletteItems;
        private set => Set(ref _filteredCommandPaletteItems, value);
    }

    public ICommand ToggleCommandPaletteCommand { get; }

    private void RefreshCommandPaletteItems()
    {
        var filter = _commandPaletteFilterText?.Trim() ?? "";
        if (string.IsNullOrEmpty(filter))
        {
            FilteredCommandPaletteItems = _commandPaletteRegistry
                .Where(c => c.Command?.CanExecute(null) != false)
                .OrderBy(c => c.Priority)
                .ToList();
            return;
        }

        var words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        FilteredCommandPaletteItems = _commandPaletteRegistry
            .Where(c => c.Command?.CanExecute(null) != false)
            .Where(c => words.All(w => PaletteMatches(c, w)))
            .OrderBy(c => PaletteFilterRank(c, filter))
            .ThenBy(c => c.Priority)
            .ToList();
    }

    private static bool PaletteMatches(CommandPaletteItem item, string word)
        => ContainsPaletteText(item.Name, word)
           || ContainsPaletteText(item.Category, word)
           || ContainsPaletteText(item.Shortcut, word)
           || ContainsPaletteText(item.SearchText, word);

    private static int PaletteFilterRank(CommandPaletteItem item, string filter)
    {
        if (item.Name.Equals(filter, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (item.Name.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
            return 10;
        if (item.Category.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
            return 20;
        if (ContainsPaletteText(item.Name, filter))
            return 30;
        if (ContainsPaletteText(item.SearchText, filter))
            return 40;
        return 50;
    }

    private static bool ContainsPaletteText(string? haystack, string needle)
        => !string.IsNullOrWhiteSpace(haystack)
           && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    public void ExecuteSelectedPaletteCommand()
    {
        if (SelectedCommandPaletteIndex >= 0 && SelectedCommandPaletteIndex < FilteredCommandPaletteItems.Count)
        {
            var item = FilteredCommandPaletteItems[SelectedCommandPaletteIndex];
            ShowCommandPalette = false;
            item.Command?.Execute(null);
        }
    }

    public bool IsCommandShortcut(string id, Key key, ModifierKeys modifiers)
        => _commandShortcuts.IsShortcut(id, key, modifiers);

    public bool TryExecuteCommandShortcut(Key key, ModifierKeys modifiers)
    {
        if (!_commandShortcuts.TryMatch(key, modifiers, out var definition)
            || definition.Id == CommandIds.CommandPalette)
        {
            return false;
        }

        return ExecuteCommandShortcut(definition.Id);
    }

    private bool ExecuteCommandShortcut(string id)
    {
        switch (id)
        {
            case CommandIds.Open:
                OpenCommand.Execute(null);
                return true;
            case CommandIds.BrowseFolder:
                BrowseFolderCommand.Execute(null);
                return true;
            case CommandIds.Previous:
                if (IsArchiveBook) LeftBookPageTurnCommand.Execute(null);
                else PrevCommand.Execute(null);
                return true;
            case CommandIds.Next:
                if (IsArchiveBook) RightBookPageTurnCommand.Execute(null);
                else NextCommand.Execute(null);
                return true;
            case CommandIds.First:
                if (IsArchiveBook) FirstPageCommand.Execute(null);
                else FirstCommand.Execute(null);
                return true;
            case CommandIds.Last:
                if (IsArchiveBook) LastPageCommand.Execute(null);
                else LastCommand.Execute(null);
                return true;
            case CommandIds.Refresh:
                RefreshCommand.Execute(null);
                return true;
            case CommandIds.Filmstrip:
                ToggleFilmstripCommand.Execute(null);
                return true;
            case CommandIds.MetadataHud:
                ToggleMetadataHudCommand.Execute(null);
                return true;
            case CommandIds.ZoomLock:
                ToggleZoomLockCommand.Execute(null);
                return true;
            case CommandIds.Loupe:
                ToggleLoupeCommand.Execute(null);
                return true;
            case CommandIds.TransparencyGrid:
                ToggleTransparencyGridCommand.Execute(null);
                return true;
            case CommandIds.InvertColors:
                ToggleInvertColorsCommand.Execute(null);
                return true;
            case CommandIds.SoftProof:
                ToggleSoftProofCommand.Execute(null);
                return true;
            case CommandIds.FocusPeaking:
                ToggleFocusPeakingCommand.Execute(null);
                return true;
            case CommandIds.ExposureClipping:
                ToggleExposureClippingCommand.Execute(null);
                return true;
            case CommandIds.Gallery:
                ToggleGalleryCommand.Execute(null);
                return true;
            case CommandIds.ExtractText:
                ExtractTextCommand.Execute(null);
                return true;
            case CommandIds.CropMode:
                ToggleCropModeCommand.Execute(null);
                return true;
            case CommandIds.SelectionMode:
                ToggleSelectionModeCommand.Execute(null);
                return true;
            case CommandIds.Resize:
                OpenResizeDialogCommand.Execute(null);
                return true;
            case CommandIds.Adjustments:
                OpenAdjustmentsCommand.Execute(null);
                return true;
            case CommandIds.Effects:
                OpenEffectsCommand.Execute(null);
                return true;
            case CommandIds.AutoEnhance:
                AutoEnhanceCommand.Execute(null);
                return true;
            case CommandIds.Perspective:
                OpenPerspectiveCommand.Execute(null);
                return true;
            case CommandIds.ExposureBrush:
                ToggleExposureBrushModeCommand.Execute(null);
                return true;
            case CommandIds.RedEye:
                ToggleRedEyeModeCommand.Execute(null);
                return true;
            case CommandIds.Retouch:
                ToggleRetouchModeCommand.Execute(null);
                return true;
            case CommandIds.ExportWorkbench:
                OpenExportWorkbenchCommand.Execute(null);
                return true;
            case CommandIds.Delete:
                DeleteCommand.Execute(null);
                return true;
            case CommandIds.Reload:
                ReloadCommand.Execute(null);
                return true;
            case CommandIds.Print:
                PrintCommand.Execute(null);
                return true;
            case CommandIds.SaveCopy:
                SaveAsCopyCommand.Execute(null);
                return true;
            case CommandIds.Paste:
                PasteFromClipboardCommand.Execute(null);
                return true;
            case CommandIds.ReferenceBoard:
                OpenReferenceBoardCommand.Execute(null);
                return true;
            case CommandIds.DuplicateCleanup:
                OpenDuplicateCleanupCommand.Execute(null);
                return true;
            case CommandIds.FileHealthScan:
                OpenFileHealthScanCommand.Execute(null);
                return true;
            case CommandIds.TagGraph:
                OpenTagGraphCommand.Execute(null);
                return true;
            case CommandIds.ImportInbox:
                OpenImportInboxCommand.Execute(null);
                return true;
            case CommandIds.MacroActions:
                OpenMacroActionsCommand.Execute(null);
                return true;
            case CommandIds.BatchProcessor:
                OpenBatchProcessorCommand.Execute(null);
                return true;
            case CommandIds.EditStack:
                OpenEditStackCommand.Execute(null);
                return true;
            case CommandIds.Compare:
                StartCompareCommand.Execute(null);
                return true;
            case CommandIds.CompareWith:
                CompareWithCommand.Execute(null);
                return true;
            case CommandIds.Settings:
                SettingsCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    private CommandPaletteItem PaletteCommand(
        string id,
        ICommand command,
        int priority = 50,
        string? category = null,
        string searchText = "")
    {
        var definition = _commandShortcuts.GetDefinition(id);
        return new CommandPaletteItem
        {
            CommandId = id,
            Name = definition.Name,
            Shortcut = _commandShortcuts.GetShortcutText(id),
            Category = category ?? definition.Category,
            SearchText = searchText,
            Priority = priority,
            Command = command,
        };
    }

    private List<CommandPaletteItem> BuildCommandPaletteRegistry()
    {
        var view = Strings.CommandPalette_Category_View;
        var edit = Strings.CommandPalette_Category_Edit;
        var file = Strings.CommandPalette_Category_File;
        var advancedTools = Strings.CommandPalette_Category_AdvancedTools;
        var sort = Strings.CommandPalette_Category_Sort;
        var help = Strings.CommandPalette_Category_Help;

        var items = new List<CommandPaletteItem>
        {
            // Navigation
            PaletteCommand(CommandIds.Open, OpenCommand, priority: 0, searchText: "open image file"),
            PaletteCommand(CommandIds.BrowseFolder, BrowseFolderCommand, priority: 1, searchText: "open folder directory library"),
            PaletteCommand(CommandIds.Next, NextCommand, priority: 2, searchText: "forward navigate"),
            PaletteCommand(CommandIds.Previous, PrevCommand, priority: 3, searchText: "back previous navigate"),
            PaletteCommand(CommandIds.First, FirstCommand, priority: 4, searchText: "home start"),
            PaletteCommand(CommandIds.Last, LastCommand, priority: 5, searchText: "end final"),
            PaletteCommand(CommandIds.Refresh, RefreshCommand, priority: 6, searchText: "rescan reload folder"),

            // View
            PaletteCommand(CommandIds.Filmstrip, ToggleFilmstripCommand, priority: 10, searchText: "thumbnail rail folder strip"),
            PaletteCommand(CommandIds.MetadataHud, ToggleMetadataHudCommand, priority: 11, searchText: "info exif details overlay"),
            PaletteCommand(CommandIds.ZoomLock, ToggleZoomLockCommand, priority: 12, searchText: "keep zoom level lock magnification pixel peep"),
            PaletteCommand(CommandIds.Loupe, ToggleLoupeCommand, priority: 12, searchText: "loupe magnifier lens zoom pixel peep keyboard"),
            PaletteCommand(CommandIds.TransparencyGrid, ToggleTransparencyGridCommand, priority: 12, searchText: "checkerboard alpha transparent background backdrop"),
            PaletteCommand(CommandIds.InvertColors, ToggleInvertColorsCommand, priority: 12, searchText: "invert colours negative reverse scan low contrast accessibility"),
            PaletteCommand(CommandIds.SoftProof, ToggleSoftProofCommand, priority: 12, searchText: "soft proof print press cmyk icc output profile gamut warning"),
            PaletteCommand(CommandIds.FocusPeaking, ToggleFocusPeakingCommand, priority: 13, searchText: "sharp edge focus raw photo culling overlay"),
            PaletteCommand(CommandIds.ExposureClipping, ToggleExposureClippingCommand, priority: 13, searchText: "blown highlight crushed shadow exposure clipping raw photo culling overlay"),
            new() { Name = Strings.CommandPalette_GainMap, Category = view, Priority = 13, SearchText = "hdr gain map ultra hdr iso 21496 overlay inspect", Command = ToggleGainMapOverlayCommand },
            PaletteCommand(CommandIds.Gallery, ToggleGalleryCommand, priority: 12, searchText: "thumbnail grid browser"),
            new() { Name = Strings.CommandPalette_Inspector, Category = view, Priority = 13, SearchText = "details panel sidebar", Command = ToggleInspectorCommand },
            PaletteCommand(CommandIds.ExtractText, ExtractTextCommand, priority: 14, searchText: "ocr text copy"),
            new() { Name = Strings.CommandPalette_ChannelNormal, Category = view, Priority = 35, SearchText = "channel rgb normal", Command = new RelayCommand(() => ChannelMode = ChannelMode.Normal) },
            new() { Name = Strings.CommandPalette_ChannelRed, Category = view, Priority = 35, SearchText = "channel red", Command = new RelayCommand(() => ChannelMode = ChannelMode.Red) },
            new() { Name = Strings.CommandPalette_ChannelGreen, Category = view, Priority = 35, SearchText = "channel green", Command = new RelayCommand(() => ChannelMode = ChannelMode.Green) },
            new() { Name = Strings.CommandPalette_ChannelBlue, Category = view, Priority = 35, SearchText = "channel blue", Command = new RelayCommand(() => ChannelMode = ChannelMode.Blue) },
            new() { Name = Strings.CommandPalette_ChannelAlpha, Category = view, Priority = 35, SearchText = "channel alpha transparency", Command = new RelayCommand(() => ChannelMode = ChannelMode.Alpha) },

            // Edit
            new() { Name = Strings.CommandPalette_RotateCw, Category = edit, Priority = 20, SearchText = "turn clockwise", Command = RotateCwCommand },
            new() { Name = Strings.CommandPalette_RotateCcw, Category = edit, Priority = 20, SearchText = "turn counterclockwise anticlockwise", Command = RotateCcwCommand },
            new() { Name = Strings.CommandPalette_Rotate180, Category = edit, Priority = 20, SearchText = "turn upside down", Command = Rotate180Command },
            new() { Name = Strings.CommandPalette_FlipH, Category = edit, Priority = 20, SearchText = "mirror horizontal", Command = FlipHorizontalCommand },
            new() { Name = Strings.CommandPalette_FlipV, Category = edit, Priority = 20, SearchText = "mirror vertical", Command = FlipVerticalCommand },
            PaletteCommand(CommandIds.CropMode, ToggleCropModeCommand, priority: 21, searchText: "trim crop selection"),
            PaletteCommand(CommandIds.SelectionMode, ToggleSelectionModeCommand, priority: 22, searchText: "select region"),
            PaletteCommand(CommandIds.Resize, OpenResizeDialogCommand),
            PaletteCommand(CommandIds.Adjustments, OpenAdjustmentsCommand),
            PaletteCommand(CommandIds.Effects, OpenEffectsCommand),
            PaletteCommand(CommandIds.AutoEnhance, AutoEnhanceCommand),
            PaletteCommand(CommandIds.Perspective, OpenPerspectiveCommand),
            PaletteCommand(CommandIds.ExposureBrush, ToggleExposureBrushModeCommand),
            PaletteCommand(CommandIds.RedEye, ToggleRedEyeModeCommand),
            PaletteCommand(CommandIds.Retouch, ToggleRetouchModeCommand),
            new() { Name = Strings.CommandPalette_Annotations, Category = edit, Command = OpenAnnotationsCommand },
            PaletteCommand(CommandIds.ExportWorkbench, OpenExportWorkbenchCommand),

            // File
            PaletteCommand(CommandIds.Delete, DeleteCommand, priority: 15, searchText: "remove recycle bin"),
            PaletteCommand(CommandIds.Reload, ReloadCommand, priority: 16, searchText: "refresh file"),
            PaletteCommand(CommandIds.Print, PrintCommand, priority: 55, searchText: "printer paper"),
            PaletteCommand(CommandIds.SaveCopy, SaveAsCopyCommand, priority: 30, searchText: "export duplicate save as"),
            new() { Name = Strings.CommandPalette_CopyPath, Category = file, Priority = 17, SearchText = "clipboard filename", Command = CopyPathCommand },
            new() { Name = Strings.CommandPalette_CopyImage, Category = file, Priority = 18, SearchText = "clipboard bitmap", Command = CopyImageCommand },
            new() { Name = Strings.CommandPalette_Reveal, Category = file, Priority = 19, SearchText = "explorer show folder select", Command = RevealCommand },
            new() { Name = Strings.MainScan, Category = file, Priority = 32, SearchText = "scan scanner twain page document import acquire", Command = OpenScanCommand },
            new() { Name = Strings.CommandPalette_OpenDefault, Category = file, Priority = 31, SearchText = "open with default app", Command = OpenInDefaultAppCommand },
            new() { Name = Strings.CommandPalette_StripGps, Category = file, Command = StripLocationCommand },
            new() { Name = Strings.CommandPalette_StripDeviceInfo, Category = file, Command = StripDeviceInfoCommand },
            new() { Name = Strings.CommandPalette_StripTimestamps, Category = file, Command = StripTimestampsCommand },
            new() { Name = Strings.CommandPalette_StripSoftware, Category = file, Command = StripSoftwareCommand },
            new() { Name = Strings.CommandPalette_StripAll, Category = file, Command = StripAllMetadataCommand },
            new() { Name = Strings.CommandPalette_ExtractMotionVideo, Category = file, Command = ExtractMotionVideoCommand },
            new() { Name = Strings.CommandPalette_Wallpaper, Category = file, Command = SetAsWallpaperCommand },
            new() { Name = Strings.CommandPalette_CopyToFolder, Category = file, Command = CopyToFolderCommand },
            new() { Name = Strings.CommandPalette_MoveToFolder, Category = file, Command = MoveToFolderCommand },

            // Tools
            PaletteCommand(CommandIds.ReferenceBoard, OpenReferenceBoardCommand, priority: 80, category: advancedTools, searchText: "advanced tool board canvas moodboard references"),
            new() { Name = Strings.CommandPalette_LightTable, Category = advancedTools, Command = OpenLightTableCommand },
            PaletteCommand(CommandIds.DuplicateCleanup, OpenDuplicateCleanupCommand, priority: 80, category: advancedTools, searchText: "advanced tool duplicates similar cleanup declutter"),
            PaletteCommand(CommandIds.FileHealthScan, OpenFileHealthScanCommand, priority: 80, category: advancedTools, searchText: "advanced tool corrupt extension health audit"),
            new() { Name = Strings.CommandPalette_RecoveryCenter, Category = advancedTools, Priority = 80, SearchText = "restore undo recycle quarantine writeback rollback", Command = OpenRecoveryCenterCommand },
            new() { Name = Strings.CommandPalette_ModelManager, Category = advancedTools, Priority = 80, SearchText = "local model onnx inference ai", Command = OpenModelManagerCommand },
            new() { Name = Strings.Get("FaceReviewHeading"), Category = advancedTools, Priority = 80, SearchText = "faces people regions clusters review MWG XMP", Command = OpenFaceReviewCommand },
            new() { Name = Strings.CommandPalette_SemanticSearch, Category = advancedTools, Priority = 80, SearchText = "search ai clip text embedding find", Command = OpenSemanticSearchCommand },
            new() { Name = Strings.FindSimilarPhotos, Category = advancedTools, Priority = 80, SearchText = "similar look alike reverse image search more like this", Command = FindSimilarPhotosCommand },
            new() { Name = Strings.CommandPalette_SmartCollections, Category = advancedTools, Priority = 80, SearchText = "saved search rules rating tag folder filter", Command = OpenSmartCollectionsCommand },
            new() { Name = Strings.CommandPalette_PhotoMap, Category = advancedTools, Priority = 80, SearchText = "map places location gps geotag where world", Command = OpenPhotoMapCommand },
            new() { Name = Strings.MainRenameFromPattern, Category = advancedTools, Priority = 80, SearchText = "rename batch pattern counter date camera tokens files", Command = OpenRenamePatternCommand },
            new() { Name = Strings.MainFilterPlugins, Category = advancedTools, Priority = 79, SearchText = "8bf photoshop plugin filter nik topaz plug-in", Command = OpenFilterPluginsCommand },
            new() { Name = Strings.MainMergeExposures, Category = advancedTools, Priority = 78, SearchText = "exposure fusion enfuse bracket hdr merge hugin", Command = MergeExposuresCommand },
            new() { Name = Strings.MainStitchPanorama, Category = advancedTools, Priority = 78, SearchText = "panorama stitch hugin merge overlapping photos wide", Command = StitchPanoramaCommand },
            new() { Name = Strings.MainGmicFilters, Category = advancedTools, Priority = 79, SearchText = "gmic g'mic filter denoise smooth local contrast sharpen painting cartoon pencil sketch glow old photo", Command = OpenGmicFiltersCommand },
            new() { Name = Strings.MainMatchGpxTrack, Category = advancedTools, Priority = 80, SearchText = "gpx track geotag location gps phone watch logger match time offset", Command = OpenGpxMatchCommand },
            new() { Name = Strings.MainShiftCaptureTime, Category = advancedTools, Priority = 79, SearchText = "shift capture time date taken camera clock offset hour time zone sync two cameras", Command = OpenShiftCaptureTimeCommand },
            PaletteCommand(CommandIds.TagGraph, OpenTagGraphCommand, priority: 80, category: advancedTools, searchText: "advanced tool tags relationships taxonomy sidecar"),
            PaletteCommand(CommandIds.ImportInbox, OpenImportInboxCommand, priority: 80, category: advancedTools, searchText: "advanced tool import ingest stage sidecar"),
            PaletteCommand(CommandIds.MacroActions, OpenMacroActionsCommand, priority: 80, category: advancedTools, searchText: "advanced tool automation json actions"),
            PaletteCommand(CommandIds.BatchProcessor, OpenBatchProcessorCommand, priority: 80, category: advancedTools, searchText: "advanced tool bulk export convert resize pipeline multiple files"),
            new() { Name = Strings.CommandPalette_ContactSheet, Category = advancedTools, Priority = 80, SearchText = "thumbnail grid index print proof overview", Command = OpenContactSheetCommand },
            new() { Name = Strings.CommandPalette_PrintLayout, Category = advancedTools, Priority = 79, SearchText = "print layout several photos per page picture package wallet 4x6 5x7 grid", Command = OpenPrintLayoutCommand },
            new() { Name = Strings.CommandPalette_ExportSlideshowPlayer, Category = advancedTools, Priority = 81, SearchText = "slideshow player exe standalone send share presentation package", Command = ExportSlideshowPlayerCommand },
            PaletteCommand(CommandIds.EditStack, OpenEditStackCommand, priority: 80, category: advancedTools, searchText: "advanced tool history non destructive xmp"),

            // Compare
            PaletteCommand(CommandIds.Compare, StartCompareCommand, priority: 45, searchText: "two up difference overlay"),
            PaletteCommand(CommandIds.CompareWith, CompareWithCommand, priority: 45, searchText: "choose comparison image"),

            // Slideshow
            new() { Name = Strings.CommandPalette_ToggleSlideshow, Category = view, Priority = 25, SearchText = "play presentation auto advance", Command = ToggleSlideshowCommand },
            new() { Name = Strings.CommandPalette_PauseSlideshow, Category = view, Priority = 25, SearchText = "pause presentation", Command = PauseSlideshowCommand },
            new() { Name = Strings.CommandPalette_StopSlideshow, Category = view, Priority = 25, SearchText = "stop presentation", Command = StopSlideshowCommand },
            new() { Name = Strings.CommandPalette_SlideshowShuffle, Category = view, Priority = 26, SearchText = "random presentation", Command = ToggleSlideshowShuffleCommand },
            new() { Name = Strings.CommandPalette_SlideshowFaster, Category = view, Priority = 26, SearchText = "speed presentation", Command = IncreaseSlideshowIntervalCommand },
            new() { Name = Strings.CommandPalette_SlideshowSlower, Category = view, Priority = 26, SearchText = "speed presentation", Command = DecreaseSlideshowIntervalCommand },

            // Sort
            new() { Name = Strings.CommandPalette_SortName, Category = sort, Priority = 40, SearchText = "folder order natural", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.NaturalName)) },
            new() { Name = Strings.CommandPalette_SortExplorerLike, Category = sort, Priority = 40, SearchText = "folder order shell explorer fallback", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.ExplorerLike)) },
            new() { Name = Strings.CommandPalette_SortNameDesc, Category = sort, Priority = 40, SearchText = "folder order reverse z a", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.NameDescending)) },
            new() { Name = Strings.CommandPalette_SortModifiedNewest, Category = sort, Priority = 40, SearchText = "folder order date new", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.ModifiedNewest)) },
            new() { Name = Strings.CommandPalette_SortModifiedOldest, Category = sort, Priority = 40, SearchText = "folder order date old", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.ModifiedOldest)) },
            new() { Name = Strings.CommandPalette_SortCreatedNewest, Category = sort, Priority = 40, SearchText = "folder order created new", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.CreatedNewest)) },
            new() { Name = Strings.CommandPalette_SortCreatedOldest, Category = sort, Priority = 40, SearchText = "folder order created old", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.CreatedOldest)) },
            new() { Name = Strings.CommandPalette_SortSizeLargest, Category = sort, Priority = 40, SearchText = "folder order file size big large", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.SizeLargest)) },
            new() { Name = Strings.CommandPalette_SortSizeSmallest, Category = sort, Priority = 40, SearchText = "folder order file size small", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.SizeSmallest)) },
            new() { Name = Strings.CommandPalette_SortType, Category = sort, Priority = 40, SearchText = "folder order extension kind", Command = new RelayCommand(() => SetFolderSort(DirectorySortMode.ExtensionThenName)) },

            // Help
            PaletteCommand(CommandIds.Settings, SettingsCommand, priority: 90, searchText: "preferences options"),
            PaletteCommand(CommandIds.CommandPalette, ToggleCommandPaletteCommand, priority: 90, searchText: "commands search launcher"),
            new() { Name = Strings.CommandPalette_About, Category = help, Priority = 91, SearchText = "version diagnostics system info", Command = AboutCommand },
            new() { Name = Strings.CommandPalette_CheckUpdates, Category = help, Priority = 91, SearchText = "release update", Command = CheckForUpdatesCommand },
            PaletteCommand(CommandIds.Paste, PasteFromClipboardCommand, priority: 32, searchText: "clipboard open image"),
        };

        // V20-27: append dynamic "Send to monitor N" entries for each connected display.
        var monitors = MonitorService.GetAllMonitors();
        if (monitors.Count > 1)
        {
            var window = Strings.CommandPalette_Category_Window;
            for (var i = 0; i < monitors.Count; i++)
            {
                var idx = i;
                var m = monitors[i];
                var label = Strings.Format(
                    nameof(Strings.CommandPalette_SendToMonitorFormat),
                    m.DisplayNumber);
                items.Add(new CommandPaletteItem
                {
                    Name = label,
                    Category = window,
                    Command = new RelayCommand(
                        () => RequestSendToMonitor?.Invoke(idx),
                        () => RequestSendToMonitor is not null),
                });
            }
        }

        items.AddRange(PhotoFlagPaletteItems(file));
        return items;
    }

    private IEnumerable<CommandPaletteItem> PhotoFlagPaletteItems(string category)
    {
        yield return new CommandPaletteItem { Name = Strings.CommandPalette_ClearRating, Category = category, SearchText = "rating stars cull zero", Command = new RelayCommand(() => SetRating(0), () => CanSetPhotoFlags) };
        for (var stars = 1; stars <= 5; stars++)
        {
            var value = stars;
            yield return new CommandPaletteItem
            {
                Name = Strings.Format(nameof(Strings.CommandPalette_RateFormat), value),
                Category = category,
                SearchText = "rating stars cull " + PhotoFlagText.Stars(value),
                Command = new RelayCommand(() => SetRating(value), () => CanSetPhotoFlags),
            };
        }

        yield return new CommandPaletteItem { Name = Strings.CommandPalette_ClearLabel, Category = category, SearchText = "color label cull", Command = new RelayCommand(() => SetColorLabel(null), () => CanSetPhotoFlags) };
        foreach (var label in PhotoFlagSidecar.Labels)
        {
            yield return new CommandPaletteItem
            {
                Name = Strings.Format(nameof(Strings.CommandPalette_LabelFormat), PhotoFlagText.LabelName(label)),
                Category = category,
                SearchText = "color label cull " + label,
                Command = new RelayCommand(() => SetColorLabel(label), () => CanSetPhotoFlags),
            };
        }

        yield return new CommandPaletteItem { Name = Strings.CommandPalette_TogglePick, Category = category, SearchText = "pick flag keeper cull select", Command = TogglePickCommand };
        yield return new CommandPaletteItem { Name = Strings.CommandPalette_ToggleReject, Category = category, SearchText = "reject flag cull discard", Command = ToggleRejectCommand };
        yield return new CommandPaletteItem { Name = Strings.ContentKindClear, Category = category, SearchText = "screenshot receipt document album wrong", Command = ClearContentKindCommand };
    }

    // V20-27: delegate set by MainWindow after construction so the VM can request a window move
    // to a specific monitor index. Null until the window wires it up.
    public Action<int>? RequestSendToMonitor { get; set; }
    public Func<string, string?>? RequestArchivePassword { get; set; }

    // Set by MainWindow: toggles the active canvas's viewport-centered keyboard loupe. The loupe is
    // transient control state, so the view owns it and the VM only forwards the request.
    public Action? RequestToggleLoupe { get; set; }

    /// <summary>
    /// V20-27: rebuilds the palette registry, e.g. after the window wires up the send-to-monitor
    /// delegate so the dynamic monitor entries get a live callback.
    /// </summary>
    public void RefreshCommandPalette()
    {
        ShortcutTexts = _commandShortcuts.GetShortcutTextMap();
        Raise(nameof(PreviousNextShortcutText));
        Raise(nameof(FirstLastShortcutText));
        _commandPaletteRegistry = BuildCommandPaletteRegistry();
        RefreshCommandPaletteItems();
    }

    private string ShortcutPairText(string firstId, string secondId)
        => string.Format(CultureInfo.CurrentCulture, "{0} / {1}", ShortcutText(firstId), ShortcutText(secondId));

    private string ShortcutText(string id)
        => ShortcutTexts.TryGetValue(id, out var shortcut) ? shortcut : string.Empty;

    // V15-07: fullscreen toggled by F11. The view collapses the side panel + floats the toolbar
    // when fullscreen, restores everything on exit.
    private bool _isFullscreen;
    public bool IsFullscreen
    {
        get => _isFullscreen;
        set => Set(ref _isFullscreen, value);
    }

    // V20-31: listen-mode — TCP listener for piped workflows (--listen <port>).
    private ListenService? _listenService;

    private bool _isListening;
    public bool IsListening
    {
        get => _isListening;
        private set
        {
            if (Set(ref _isListening, value))
            {
                Raise(nameof(ListenPortLabel));
                Raise(nameof(ListenPortTooltip));
            }
        }
    }

    private int _listenPort;
    public int ListenPort
    {
        get => _listenPort;
        private set
        {
            if (Set(ref _listenPort, value))
            {
                Raise(nameof(ListenPortLabel));
                Raise(nameof(ListenPortTooltip));
            }
        }
    }

    public string ListenPortLabel => IsListening
        ? Strings.Format(nameof(Strings.ListenMode_PortLabel), ListenPort)
        : "";

    public string ListenPortTooltip => IsListening
        ? Strings.Format(nameof(Strings.ListenMode_Tooltip), ListenPort, _listenService?.SessionToken ?? "")
        : "";

    /// <summary>
    /// V20-31: starts the local TCP listen service. The <paramref name="port"/> is bound
    /// to loopback only (127.0.0.1). Received paths dispatch to the UI thread and open
    /// through the normal <see cref="OpenFile"/> path.
    /// </summary>
    public void StartListenMode(int port)
    {
        if (_listenService is not null) return;

        _listenService = new ListenService(
            path => _uiDispatcher.BeginInvoke(() => BeginOpenFile(path)));
        try
        {
            _listenService.Start(port);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            // Another program holds the port. Say so and carry on; files passed with it still open.
            _log.LogWarning(ex, "Listen mode could not bind port {Port}", port);
            _listenService.Dispose();
            _listenService = null;
            Toast(Strings.Format(nameof(Strings.ListenMode_PortBusyToast), port));
            return;
        }

        ListenPort = _listenService.Port;
        IsListening = true;

        _log.LogInformation("V20-31 listen mode started on port {Port}", ListenPort);
        Toast(Strings.Format(nameof(Strings.ListenMode_StartedToast), ListenPort));
    }

    // V20-32: peek-mode flag — true when launched via `Images.exe --peek <path>` for chromeless,
    // topmost preview integrations (PowerToys Peek-style external-tool callout). Set ONCE at
    // construction by MainWindow.EnterPeekMode; never toggled at runtime. Drives toolbar +
    // bottom-status-row Visibility via the inverse converter so peek windows render image-only.
    private bool _isPeekMode;
    public bool IsPeekMode
    {
        get => _isPeekMode;
        set
        {
            if (Set(ref _isPeekMode, value))
            {
                Raise(nameof(CanToggleMetadataHud));
                Raise(nameof(CanUseOverlayMode));
                Raise(nameof(CanUseCrop));
                Raise(nameof(CanApplyRotationToFile));
                Raise(nameof(CanUseExposureBrush));
                Raise(nameof(CanUseRedEyeCorrection));
                Raise(nameof(CanUseRetouch));
                Raise(nameof(ShowMetadataHud));
                RaiseCompareState();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private bool _isPinnedOverlayMode;
    public bool IsPinnedOverlayMode
    {
        get => _isPinnedOverlayMode;
        set
        {
            if (value && !CanUseOverlayMode)
                value = false;

            if (!Set(ref _isPinnedOverlayMode, value))
                return;

            if (!value && _isOverlayClickThrough)
            {
                _isOverlayClickThrough = false;
                Raise(nameof(IsOverlayClickThrough));
                Raise(nameof(OverlayClickThroughText));
            }

            RaiseOverlayState();
            Toast(value ? Strings.MainToastOverlayOn : Strings.MainToastOverlayOff);
        }
    }

    private bool _isOverlayClickThrough;
    public bool IsOverlayClickThrough
    {
        get => _isOverlayClickThrough;
        set
        {
            if (value && (!IsPinnedOverlayMode || !_overlayExitHotKeyAvailable))
                value = false;

            if (!Set(ref _isOverlayClickThrough, value))
                return;

            Raise(nameof(OverlayClickThroughText));
            Raise(nameof(OverlayStatusText));
            Toast(value ? Strings.MainToastClickThroughOn : Strings.MainToastClickThroughOff);
        }
    }

    private double _overlayOpacity = 0.68;
    public double OverlayOpacity
    {
        get => _overlayOpacity;
        set
        {
            var clamped = Math.Clamp(double.IsNaN(value) ? 0.68 : value, 0.25, 1.0);
            if (!Set(ref _overlayOpacity, clamped))
                return;

            Raise(nameof(OverlayOpacityText));
            Raise(nameof(OverlayStatusText));
        }
    }

    private bool _overlayExitHotKeyAvailable = true;
    public bool OverlayExitHotKeyAvailable => _overlayExitHotKeyAvailable;
    public bool CanUseOverlayMode => CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy && !IsPeekMode && !IsCompareMode;
    public bool ShowOverlayBanner => IsPinnedOverlayMode;
    public string OverlayModeText => IsPinnedOverlayMode ? Strings.MainOverlayOn : Strings.MainOverlayOff;
    public string OverlayToggleText => IsPinnedOverlayMode ? Strings.MainOverlayTurnOff : Strings.MainOverlayTurnOn;
    public string OverlayClickThroughText => IsOverlayClickThrough ? Strings.MainOverlayClickThroughOn : Strings.MainOverlayClickThroughOff;
    public string OverlayOpacityText => $"{OverlayOpacity:P0}";
    public string OverlayExitText => OverlayExitHotKeyAvailable
        ? Strings.Format(nameof(Strings.MainOverlayExitHotkeyFormat), OverlayWindowService.ExitHotKeyText)
        : Strings.MainOverlayExitNoHotkey;
    public string OverlayStatusText
    {
        get
        {
            if (!IsPinnedOverlayMode)
                return Strings.MainOverlayStatusIdle;

            if (!OverlayExitHotKeyAvailable)
                return Strings.MainOverlayStatusNoHotkey;

            return IsOverlayClickThrough
                ? Strings.Format(nameof(Strings.MainOverlayStatusClickThroughFormat), OverlayWindowService.ExitHotKeyText)
                : Strings.Format(nameof(Strings.MainOverlayStatusPinnedFormat), OverlayOpacityText, OverlayWindowService.ExitHotKeyText);
        }
    }

    private ImageSource? _compareImage;
    public ImageSource? CompareImage
    {
        get => _compareImage;
        private set
        {
            if (Set(ref _compareImage, value))
                RaiseCompareState();
        }
    }

    private string? _comparePath;
    private bool _comparePathExists;
    public string? ComparePath
    {
        get => _comparePath;
        private set
        {
            if (EqualityComparer<string?>.Default.Equals(_comparePath, value))
                return;

            _comparePath = value;
            RefreshComparePathExists();
            Raise(nameof(ComparePath));
            RaiseCompareState();
        }
    }

    private bool _isCompareMode;
    public bool IsCompareMode
    {
        get => _isCompareMode;
        private set
        {
            if (Set(ref _isCompareMode, value))
            {
                RaiseCompareState();
                RaiseImageToolState();
                Raise(nameof(CanUsePhotoCullingOverlays));
                Raise(nameof(ShowPhotoCullingOverlayStatus));
                RefreshPhotoCullingOverlay();
            }
        }
    }

    private bool _isCompareOverlayMode;
    public bool IsCompareOverlayMode
    {
        get => _isCompareOverlayMode;
        set
        {
            if (!IsCompareMode && value)
                value = false;

            if (!Set(ref _isCompareOverlayMode, value))
                return;

            RaiseCompareState();
            if (IsCompareMode)
                Toast(value ? Strings.MainToastCompareOverlayOn : Strings.MainToastCompare2UpOn);
        }
    }

    private double _compareOverlayOpacity = 0.5;
    public double CompareOverlayOpacity
    {
        get => _compareOverlayOpacity;
        set
        {
            var clamped = Math.Clamp(double.IsNaN(value) ? 0.5 : value, 0.05, 1.0);
            if (Set(ref _compareOverlayOpacity, clamped))
                RaiseCompareState();
        }
    }

    public bool CanUseCompareMode => HasImage && CurrentImage is not null && !IsTilePyramidActive && !IsOperationBusy && !IsPeekMode;
    public bool CanStartCompareWithNext => CanUseCompareMode && TryGetNextComparePath() is not null;
    public bool CanSwapComparePair => IsCompareMode && CurrentPath is not null && ComparePath is not null && _comparePathExists;
    public bool ShowCompareMode => IsCompareMode && CurrentImage is not null && !IsTilePyramidActive && CompareImage is not null && !IsPeekMode;
    public string CompareModeText => IsCompareMode ? Strings.MainCompareOn : Strings.MainCompareWithNext;
    public string CompareLayoutText => IsCompareOverlayMode ? Strings.MainCompareOverlay : Strings.MainCompare2Up;
    public string CompareLayoutToggleText => IsCompareOverlayMode ? Strings.MainCompare2Up : Strings.MainCompareOverlay;
    public string CompareOverlayOpacityText => $"{CompareOverlayOpacity:P0}";
    public string ComparePrimaryFileName => CurrentPath is null ? Strings.MainComparePrimaryDefault : Path.GetFileName(CurrentPath);
    public string CompareSecondaryFileName => ComparePath is null ? Strings.MainCompareSecondaryDefault : Path.GetFileName(ComparePath);
    public string CompareStatusText
    {
        get
        {
            if (!IsCompareMode)
                return CanStartCompareWithNext
                    ? Strings.MainCompareStatusCanStart
                    : Strings.MainCompareStatusNeedTwo;

            return Strings.Format(nameof(Strings.MainCompareStatusFormat), ComparePrimaryFileName, CompareSecondaryFileName, CompareLayoutText, CompareOverlayOpacityText);
        }
    }

    private bool RefreshComparePathExists()
    {
        var exists = !string.IsNullOrEmpty(_comparePath) && File.Exists(_comparePath);
        if (_comparePathExists == exists)
            return false;

        _comparePathExists = exists;
        return true;
    }

    public string CurrentFileName => CurrentPath is null ? "" : Path.GetFileName(CurrentPath);
    public string CurrentFolder => CurrentPath is null ? "" : Path.GetDirectoryName(CurrentPath) ?? "";

    // What a screen reader calls the picture. The canvas adds the size in pixels.
    public string ImageAccessibleName =>
        _photoMetadata.Description.AltText ?? _photoMetadata.Description.Title ?? CurrentFileName;

    public string ImageAccessibleDescription => _photoMetadata.Description.ExtendedDescription ?? "";

    // Window title — filename first (Windows convention), app name second, em-dash separator.
    // Falls back to bare "Images" when no file is open.
    public string WindowTitle =>
        CurrentPath is null ? Strings.MainWindowTitleDefault : $"{Path.GetFileName(CurrentPath)} \u2014 {Strings.MainWindowTitleDefault}";

    private string? _loadErrorMessage;
    public string? LoadErrorMessage
    {
        get => _loadErrorMessage;
        private set
        {
            if (Set(ref _loadErrorMessage, value))
            {
                Raise(nameof(HasLoadError));
            }
        }
    }

    private string _loadErrorTitle = Strings.MainLoadErrorDefault;
    public string LoadErrorTitle { get => _loadErrorTitle; private set => Set(ref _loadErrorTitle, value); }

    private string _loadErrorHelpText = "";
    public string LoadErrorHelpText { get => _loadErrorHelpText; private set => Set(ref _loadErrorHelpText, value); }

    private bool _loadErrorShowsCodecDetails;
    public bool LoadErrorShowsCodecDetails
    {
        get => _loadErrorShowsCodecDetails;
        private set => Set(ref _loadErrorShowsCodecDetails, value);
    }

    private string? _loadErrorStoreActionLabel;
    public string? LoadErrorStoreActionLabel
    {
        get => _loadErrorStoreActionLabel;
        private set
        {
            if (Set(ref _loadErrorStoreActionLabel, value))
                Raise(nameof(HasLoadErrorStoreAction));
        }
    }

    public bool HasLoadErrorStoreAction => !string.IsNullOrWhiteSpace(LoadErrorStoreActionLabel);

    private StoreExtensionService.StoreExtensionInfo? _loadErrorStoreExtension;

    public ICommand InstallStoreExtensionCommand { get; }

    public bool HasLoadError => !string.IsNullOrWhiteSpace(LoadErrorMessage);

    private bool _isDropTargetActive;
    public bool IsDropTargetActive
    {
        get => _isDropTargetActive;
        set => Set(ref _isDropTargetActive, value);
    }

    private bool _isDropAccepted;
    public bool IsDropAccepted
    {
        get => _isDropAccepted;
        set
        {
            if (Set(ref _isDropAccepted, value))
            {
                Raise(nameof(DropOverlayTitle));
                Raise(nameof(DropOverlayMessage));
            }
        }
    }

    public string DropOverlayTitle => IsDropAccepted ? Strings.MainDropAcceptedTitle : Strings.MainDropRejectedTitle;
    public string DropOverlayMessage => IsDropAccepted
        ? Strings.MainDropAcceptedMessage
        : SupportedImageFormats.DropUnsupportedMessage;

    private int _pixelWidth;
    public int PixelWidth { get => _pixelWidth; private set { if (Set(ref _pixelWidth, value)) Raise(nameof(DimensionsText)); } }

    private int _pixelHeight;
    public int PixelHeight { get => _pixelHeight; private set { if (Set(ref _pixelHeight, value)) Raise(nameof(DimensionsText)); } }

    public string DimensionsText => PixelWidth > 0 ? $"{PixelWidth} × {PixelHeight}" : "";

    private long _fileSize;
    public string FileSizeText => _fileSize <= 0 ? "" : FormatSize(_fileSize);

    public string PositionText =>
        _nav.Count == 0 ? "" : Strings.Format(nameof(Strings.MainPositionFormat), _nav.CurrentIndex + 1, _nav.Count);

    private double _rotation;
    public double Rotation
    {
        get => _rotation;
        private set
        {
            if (Set(ref _rotation, value))
            {
                Raise(nameof(CanApplyRotationToFile));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    // V15-02/V15-08: FlipHorizontal / FlipVertical are exposed as independent booleans so a
    // double-flip via the context menu toggles cleanly. ZoomPanImage consumes both via bindings
    // and multiplies them into its flip ScaleTransform — composing with rotate + zoom without
    // disturbing either.
    private bool _flipHorizontal;
    public bool FlipHorizontal { get => _flipHorizontal; private set => Set(ref _flipHorizontal, value); }

    private bool _flipVertical;
    public bool FlipVertical { get => _flipVertical; private set => Set(ref _flipVertical, value); }

    private string? _decoderUsed;
    public string? DecoderUsed
    {
        get => _decoderUsed;
        private set
        {
            if (Set(ref _decoderUsed, value))
                Raise(nameof(HdrDisplayStatus));
        }
    }

    private ToneMapping _currentToneMapping;

    /// <summary>How the shown picture was brought into SDR, from the decoder rather than its status text.</summary>
    public ToneMapping CurrentToneMapping
    {
        get => _currentToneMapping;
        private set
        {
            // Raised every time: the chips also follow the OpenColorIO setting, which a re-decode applies.
            _currentToneMapping = value;
            Raise(nameof(CurrentToneMapping));
            Raise(nameof(HdrDisplayStatus));
            Raise(nameof(ShowColorManagedChip));
            Raise(nameof(ShowColorUnmanagedChip));
        }
    }

    /// <summary>With the OpenColorIO view on, a tone-mapped picture drawn through it.</summary>
    public bool ShowColorManagedChip => ToneMapService.ViewTransformEnabled && CurrentToneMapping == ToneMapping.View;

    /// <summary>With the OpenColorIO view on, a tone-mapped picture that still got the curve.</summary>
    public bool ShowColorUnmanagedChip => ToneMapService.ViewTransformEnabled && CurrentToneMapping == ToneMapping.Curve;

    public string? HdrDisplayStatus
        => BuildHdrDisplayStatus(CurrentToneMapping, DisplayColorService.Current);

    internal static string? BuildHdrDisplayStatus(ToneMapping toneMapping, DisplayColorState display)
        => display.HdrCapabilitiesKnown && display.HdrActive && toneMapping != ToneMapping.None
            ? Strings.MainHdrDisplayTonemappedStatus
            : null;

    private bool _isInspectorMode;
    public bool IsInspectorMode
    {
        get => _isInspectorMode;
        set
        {
            if (!Set(ref _isInspectorMode, value))
                return;

            if (!value)
                ClearInspectorState();
            else
            {
                IsSelectionMode = false;
                IsCropMode = false;
                IsExposureBrushMode = false;
                IsRedEyeCorrectionMode = false;
                IsRetouchMode = false;
                ClearCanvasSelection();
                ClearExposureBrushStrokes(showToast: false);
                ClearRedEyeCorrectionMarks(showToast: false);
                ClearRetouchState(showToast: false);
                InspectorStatusText = Strings.MainInspectorReady;
            }

            Raise(nameof(InspectorModeText));
            Raise(nameof(InspectorModeHelpText));
            Raise(nameof(IsCanvasSelectionMode));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string InspectorModeText => IsInspectorMode ? Strings.MainInspectorOn : Strings.MainInspectorOff;
    public string InspectorModeHelpText => IsInspectorMode
        ? Strings.MainInspectorActiveHelp
        : Strings.MainInspectorInactiveHelp;

    private bool _inspectorNearestNeighborPreview;
    public bool InspectorNearestNeighborPreview
    {
        get => _inspectorNearestNeighborPreview;
        set
        {
            if (Set(ref _inspectorNearestNeighborPreview, value))
                Toast(value ? Strings.MainToastNearestNeighborOn : Strings.MainToastHighQualityOn);
        }
    }

    private PixelSample? _inspectorSample;
    private PixelSelection? _inspectorSelection;

    private string _inspectorStatusText = Strings.MainInspectorDefault;
    public string InspectorStatusText
    {
        get => _inspectorStatusText;
        private set => Set(ref _inspectorStatusText, value);
    }

    public bool HasInspectorSample => _inspectorSample is not null;
    public bool HasInspectorSelection => _inspectorSelection is not null;
    public string InspectorCoordinateText => _inspectorSample?.CoordinateText ?? Strings.MainInspectorNoPixel;
    public string InspectorHexText => _inspectorSample?.Hex ?? "#------";
    public string InspectorRgbText => _inspectorSample?.Rgb ?? "RGB --, --, --";
    public string InspectorHsvText => _inspectorSample?.Hsv ?? "HSV --, --%, --%";
    public string InspectorAlphaText => _inspectorSample?.Alpha ?? "A --";
    public string InspectorSelectionText => _inspectorSelection.HasValue
        ? _inspectorSelection.Value.DisplayText
        : Strings.MainInspectorShiftDrag;

    private bool _isSelectionMode;
    public bool IsSelectionMode
    {
        get => _isSelectionMode;
        set
        {
            if (!Set(ref _isSelectionMode, value))
                return;

            if (value)
            {
                IsInspectorMode = false;
                IsCropMode = false;
                _ocrWorkflow.Clear(cancelExtraction: true);
                IsExposureBrushMode = false;
                IsRedEyeCorrectionMode = false;
                IsRetouchMode = false;
                ClearCropSelection();
                ClearExposureBrushStrokes(showToast: false);
                ClearRedEyeCorrectionMarks(showToast: false);
                ClearRetouchState(showToast: false);
                SelectionStatusText = Strings.MainSelectReady;
            }
            else if (!HasCanvasSelection)
            {
                SelectionStatusText = Strings.MainSelectPaused;
            }

            RaiseSelectionModeState();
        }
    }

    private PixelSelection? _canvasSelection;
    public PixelSelection? CanvasSelection
    {
        get => _canvasSelection;
        private set
        {
            if (Set(ref _canvasSelection, value))
                RaiseSelectionState();
        }
    }

    private string _selectionStatusText = Strings.MainSelectOpen;
    public string SelectionStatusText
    {
        get => _selectionStatusText;
        private set => Set(ref _selectionStatusText, value);
    }

    public bool HasCanvasSelection => CanvasSelection is { Width: > 0, Height: > 0 };
    public bool CanCopySelection => HasCanvasSelection && CurrentImage is BitmapSource && CanUseSelection;
    public bool ShowSelectionOverlay => IsSelectionMode || HasCanvasSelection;
    public string SelectionModeText => IsSelectionMode ? Strings.MainSelectOn : Strings.MainSelectOff;
    public string SelectionModeHelpText => IsSelectionMode
        ? Strings.MainSelectActiveHelp
        : Strings.MainSelectInactiveHelp;
    public string CanvasSelectionText => CanvasSelection?.DisplayText ?? Strings.MainSelectNoSelection;

    private bool _isCropMode;
    public bool IsCropMode
    {
        get => _isCropMode;
        set
        {
            if (!Set(ref _isCropMode, value))
                return;

            if (value)
            {
                IsInspectorMode = false;
                IsSelectionMode = false;
                _ocrWorkflow.Clear(cancelExtraction: true);
                IsExposureBrushMode = false;
                IsRedEyeCorrectionMode = false;
                IsRetouchMode = false;
                ClearCanvasSelection();
                ClearExposureBrushStrokes(showToast: false);
                ClearRedEyeCorrectionMarks(showToast: false);
                ClearRetouchState(showToast: false);
                CropStatusText = Strings.MainCropReady;
            }
            else
            {
                StraightenDegrees = 0;
                if (!HasCropSelection)
                    CropStatusText = Strings.MainCropPaused;
            }

            RaiseCropModeState();
        }
    }

    private PixelSelection? _cropSelection;
    public PixelSelection? CropSelection
    {
        get => _cropSelection;
        private set
        {
            if (Set(ref _cropSelection, value))
                RaiseCropSelectionState();
        }
    }

    private string _cropStatusText = Strings.MainCropOpen;
    public string CropStatusText
    {
        get => _cropStatusText;
        private set => Set(ref _cropStatusText, value);
    }

    private static string CropUnavailableStatusText =>
        Strings.MainCropUnavailable;

    public IReadOnlyList<CropAspectPreset> CropAspectPresets { get; } = CropSelectionService.AspectPresets;

    private CropAspectPreset _selectedCropAspectPreset = CropSelectionService.FreeAspectPreset;
    public CropAspectPreset SelectedCropAspectPreset
    {
        get => _selectedCropAspectPreset;
        private set
        {
            if (!Set(ref _selectedCropAspectPreset, value))
                return;

            if (HasCropSelection)
                CropStatusText = Strings.Format(nameof(Strings.MainCropAspectSetUpdateFormat), CropAspectText);
            else if (IsCropMode)
                CropStatusText = Strings.Format(nameof(Strings.MainCropAspectSetChooseFormat), CropAspectText);

            RaiseCropAspectState();
        }
    }

    private string _customCropAspectWidth = "1";
    public string CustomCropAspectWidth
    {
        get => _customCropAspectWidth;
        set
        {
            if (Set(ref _customCropAspectWidth, value))
                RaiseCropAspectState();
        }
    }

    private string _customCropAspectHeight = "1";
    public string CustomCropAspectHeight
    {
        get => _customCropAspectHeight;
        set
        {
            if (Set(ref _customCropAspectHeight, value))
                RaiseCropAspectState();
        }
    }

    public bool HasCropSelection => CropSelection is { Width: > 0, Height: > 0 };
    public bool CanApplyCrop => IsCropMode && (HasCropSelection || StraightenDegrees != 0) && CanUseCrop;

    private double _straightenDegrees;

    /// <summary>The crop tool's straighten angle, -15 to 15 degrees; near level it settles on zero.</summary>
    public double StraightenDegrees
    {
        get => _straightenDegrees;
        set
        {
            if (!Set(ref _straightenDegrees, StraightenGeometry.Snap(value)))
                return;

            Raise(nameof(CropStraightenPreview));
            Raise(nameof(IsStraightenGridVisible));
            Raise(nameof(StraightenText));
            Raise(nameof(CanApplyCrop));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public double CropStraightenPreview => IsCropMode ? StraightenDegrees : 0;
    public bool IsStraightenGridVisible => IsCropMode && StraightenDegrees != 0;
    public string StraightenText => Strings.Format(nameof(Strings.MainCropStraightenValueFormat), StraightenDegrees);
    public bool ShowCropOverlay => IsCropMode || HasCropSelection;
    public bool IsCanvasSelectionMode => IsInspectorMode || IsSelectionMode || IsCropMode || IsExposureBrushMode || IsRedEyeCorrectionMode || IsRetouchMode;
    public string CropModeText => IsCropMode ? Strings.MainCropOn : Strings.MainCropOff;
    public string CropModeHelpText => CropBlockedText ?? (IsCropMode
        ? Strings.MainCropActiveHelp
        : Strings.MainCropInactiveHelp);
    public string CropSelectionText => CropSelection?.DisplayText ?? Strings.MainCropNoSelection;
    public string CropAspectText => EffectiveCropAspectPreset?.Label ?? Strings.MainCropCustomRatio;
    public string CropAspectHelpText => EffectiveCropAspectPreset?.Description ?? Strings.MainCropCustomHelp;

    // Crops, selections and measurements can all be made without dragging: number fields, a
    // whole-picture button and two-click measuring. A press only becomes a region once the
    // pointer reaches another pixel, so a stray click never leaves a live crop that Enter saves.
    public string CropFieldLeft { get => RegionFieldText(CropSelection, RegionField.Left); set => SetCropField(RegionField.Left, value); }
    public string CropFieldTop { get => RegionFieldText(CropSelection, RegionField.Top); set => SetCropField(RegionField.Top, value); }
    public string CropFieldWidth { get => RegionFieldText(CropSelection, RegionField.Width); set => SetCropField(RegionField.Width, value); }
    public string CropFieldHeight { get => RegionFieldText(CropSelection, RegionField.Height); set => SetCropField(RegionField.Height, value); }
    public string SelectionFieldLeft { get => RegionFieldText(CanvasSelection, RegionField.Left); set => SetSelectionField(RegionField.Left, value); }
    public string SelectionFieldTop { get => RegionFieldText(CanvasSelection, RegionField.Top); set => SetSelectionField(RegionField.Top, value); }
    public string SelectionFieldWidth { get => RegionFieldText(CanvasSelection, RegionField.Width); set => SetSelectionField(RegionField.Width, value); }
    public string SelectionFieldHeight { get => RegionFieldText(CanvasSelection, RegionField.Height); set => SetSelectionField(RegionField.Height, value); }

    private static string RegionFieldText(PixelSelection? region, RegionField field)
        => region is not { } value
            ? ""
            : (field switch
            {
                RegionField.Left => value.X,
                RegionField.Top => value.Y,
                RegionField.Width => value.Width,
                _ => value.Height,
            }).ToString(CultureInfo.CurrentCulture);

    private void SetCropField(RegionField field, string text)
    {
        if (CanUseCrop && PixelWidth > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value))
        {
            IsCropMode = true;
            if (EffectiveCropAspectPreset is { } aspect)
                UpdateCropSelection(CropSelectionService.WithField(CropSelection, field, value, PixelWidth, PixelHeight, aspect.Ratio));
            else
                CropStatusText = Strings.MainCropCustomAspectError;
        }

        RaiseCropSelectionState();
    }

    private void SetSelectionField(RegionField field, string text)
    {
        if (CanUseSelection && PixelWidth > 0 && int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value))
        {
            IsSelectionMode = true;
            UpdateCanvasSelection(CropSelectionService.WithField(CanvasSelection, field, value, PixelWidth, PixelHeight, 0));
        }

        RaiseSelectionState();
    }

    private void CropWholePicture()
    {
        if (!CanUseCrop || PixelWidth <= 0)
            return;

        IsCropMode = true;
        if (EffectiveCropAspectPreset is { } aspect)
            UpdateCropSelection(CropSelectionService.Largest(aspect.Ratio, PixelWidth, PixelHeight));
        else
            CropStatusText = Strings.MainCropCustomAspectError;
    }

    private void SelectWholePicture()
    {
        if (!CanUseSelection || PixelWidth <= 0)
            return;

        IsSelectionMode = true;
        UpdateCanvasSelection(new PixelSelection(0, 0, PixelWidth, PixelHeight));
    }

    private PixelCoordinate? _cropPressStart;
    private bool _cropPressMoved;
    private PixelCoordinate? _selectionPressStart;
    private bool _selectionPressMoved;

    public void PressCrop(PixelCoordinate at)
    {
        _cropPressStart = at;
        _cropPressMoved = false;
    }

    public void DragCrop(PixelCoordinate at)
    {
        if (_cropPressStart is not { } start || (!_cropPressMoved && at == start))
            return;

        _cropPressMoved = true;
        UpdateCropSelection(start, at);
    }

    public void ReleaseCrop(PixelCoordinate? at)
    {
        if (at is { } end)
            DragCrop(end);
        _cropPressStart = null;
        _cropPressMoved = false;
    }

    public void PressSelection(PixelCoordinate at)
    {
        _selectionPressStart = at;
        _selectionPressMoved = false;
    }

    public void DragSelection(PixelCoordinate at)
    {
        if (_selectionPressStart is not { } start || (!_selectionPressMoved && at == start))
            return;

        _selectionPressMoved = true;
        UpdateCanvasSelection(start, at);
    }

    public void ReleaseSelection(PixelCoordinate? at)
    {
        if (at is { } end)
            DragSelection(end);
        _selectionPressStart = null;
        _selectionPressMoved = false;
    }

    private PixelCoordinate? _measureFirstPoint;
    private bool _isMeasuringByClicks;
    public bool IsMeasuringByClicks
    {
        get => _isMeasuringByClicks;
        private set
        {
            if (Set(ref _isMeasuringByClicks, value))
                Raise(nameof(MeasureByClicksText));
        }
    }

    public string MeasureByClicksText => IsMeasuringByClicks ? Strings.Cancel : Strings.MainMeasureByClicks;

    private void ToggleMeasureByClicks()
    {
        _measureFirstPoint = null;
        if (IsMeasuringByClicks)
        {
            IsMeasuringByClicks = false;
            InspectorStatusText = Strings.MainInspectorReady;
            return;
        }

        IsInspectorMode = true;
        IsMeasuringByClicks = true;
        InspectorStatusText = Strings.MainMeasureFirstPoint;
    }

    /// <summary>Takes a click as a measuring point; false when two-click measuring is off.</summary>
    public bool AddMeasurePoint(PixelCoordinate at)
    {
        if (!IsMeasuringByClicks)
            return false;

        if (_measureFirstPoint is not { } first)
        {
            _measureFirstPoint = at;
            InspectorStatusText = Strings.MainMeasureSecondPoint;
            return true;
        }

        _measureFirstPoint = null;
        IsMeasuringByClicks = false;
        UpdateInspectorSelection(PixelInspectorService.CalculateSelection(first, at));
        return true;
    }
    public bool ShowCustomCropAspect => SelectedCropAspectPreset.Id.Equals(CropSelectionService.CustomAspectPresetId, StringComparison.OrdinalIgnoreCase);

    private bool _isExposureBrushMode;
    public bool IsExposureBrushMode
    {
        get => _isExposureBrushMode;
        set
        {
            if (!Set(ref _isExposureBrushMode, value))
                return;

            if (value)
            {
                IsInspectorMode = false;
                IsSelectionMode = false;
                IsCropMode = false;
                _ocrWorkflow.Clear(cancelExtraction: true);
                IsRedEyeCorrectionMode = false;
                IsRetouchMode = false;
                ClearCanvasSelection();
                ClearRedEyeCorrectionMarks(showToast: false);
                ClearRetouchState(showToast: false);
                ClearCropSelection();
                ExposureBrushStatusText = Strings.MainExposureActiveStatus;
            }
            else if (!HasExposureBrushStrokes)
            {
                ExposureBrushStatusText = Strings.MainExposureInactiveStatus;
            }

            RaiseExposureBrushModeState();
        }
    }

    public ObservableCollection<LocalExposureBrushStroke> ExposureBrushStrokes { get; } = [];

    private double _exposureBrushRadius = 48;
    public double ExposureBrushRadius
    {
        get => _exposureBrushRadius;
        set
        {
            var radius = Math.Clamp(double.IsFinite(value) ? value : 48, LocalExposureBrushService.MinRadius, LocalExposureBrushService.MaxRadius);
            if (Set(ref _exposureBrushRadius, radius))
                RaiseExposureBrushSettingsState();
        }
    }

    private double _exposureBrushStrength = 28;
    public double ExposureBrushStrength
    {
        get => _exposureBrushStrength;
        set
        {
            var strength = Math.Clamp(double.IsFinite(value) ? value : 28, 1, 100);
            if (Set(ref _exposureBrushStrength, strength))
                RaiseExposureBrushSettingsState();
        }
    }

    private bool _isExposureBrushBurn;
    public bool IsExposureBrushBurn
    {
        get => _isExposureBrushBurn;
        private set
        {
            if (Set(ref _isExposureBrushBurn, value))
                RaiseExposureBrushSettingsState();
        }
    }

    private string _exposureBrushStatusText = Strings.MainExposureInactiveStatus;
    public string ExposureBrushStatusText
    {
        get => _exposureBrushStatusText;
        private set => Set(ref _exposureBrushStatusText, value);
    }

    public string ExposureBrushModeText => IsExposureBrushMode ? Strings.MainExposureOn : Strings.MainExposureOff;
    public string ExposureBrushModeHelpText => IsExposureBrushMode
        ? Strings.MainExposureActiveHelp
        : Strings.MainExposureInactiveHelp;
    public string ExposureBrushToneText => IsExposureBrushBurn ? Strings.MainExposureBurnText : Strings.MainExposureDodgeText;
    public string ExposureBrushRadiusText => string.Create(CultureInfo.InvariantCulture, $"{ExposureBrushRadius:0} px");
    public string ExposureBrushStrengthText => string.Create(CultureInfo.InvariantCulture, $"{ExposureBrushStrength:0}%");
    public string ExposureBrushStrokeText => HasExposureBrushStrokes
        ? LocalExposureBrushService.CreateSummary(ExposureBrushStrokes.ToList())
        : Strings.MainExposureNoStrokes;
    public bool HasExposureBrushStrokes => ExposureBrushStrokes.Count > 0;
    public bool CanApplyExposureBrush => IsExposureBrushMode && HasExposureBrushStrokes && CanUseExposureBrush;
    public bool ShowExposureBrushOverlay => IsExposureBrushMode || HasExposureBrushStrokes;
    private double ExposureBrushSignedStrength => (IsExposureBrushBurn ? -1 : 1) * Math.Clamp(ExposureBrushStrength / 100, 0.01, 1);

    private bool _isRedEyeCorrectionMode;
    public bool IsRedEyeCorrectionMode
    {
        get => _isRedEyeCorrectionMode;
        set
        {
            if (!Set(ref _isRedEyeCorrectionMode, value))
                return;

            if (value)
            {
                IsInspectorMode = false;
                IsSelectionMode = false;
                IsCropMode = false;
                IsExposureBrushMode = false;
                IsRetouchMode = false;
                _ocrWorkflow.Clear(cancelExtraction: true);
                ClearCanvasSelection();
                ClearCropSelection();
                ClearExposureBrushStrokes(showToast: false);
                ClearRetouchState(showToast: false);
                RedEyeCorrectionStatusText = Strings.MainRedEyeActiveStatus;
            }
            else if (!HasRedEyeCorrectionMarks)
            {
                RedEyeCorrectionStatusText = Strings.MainRedEyeInactiveStatus;
            }

            RaiseRedEyeCorrectionModeState();
        }
    }

    public ObservableCollection<RedEyeCorrectionMark> RedEyeCorrectionMarks { get; } = [];

    private double _redEyeCorrectionRadius = 24;
    public double RedEyeCorrectionRadius
    {
        get => _redEyeCorrectionRadius;
        set
        {
            var radius = Math.Clamp(double.IsFinite(value) ? value : 24, RedEyeCorrectionService.MinRadius, RedEyeCorrectionService.MaxRadius);
            if (Set(ref _redEyeCorrectionRadius, radius))
                RaiseRedEyeCorrectionSettingsState();
        }
    }

    private double _redEyeCorrectionStrength = 85;
    public double RedEyeCorrectionStrength
    {
        get => _redEyeCorrectionStrength;
        set
        {
            var strength = Math.Clamp(double.IsFinite(value) ? value : 85, 5, 100);
            if (Set(ref _redEyeCorrectionStrength, strength))
                RaiseRedEyeCorrectionSettingsState();
        }
    }

    private double _redEyeCorrectionThreshold = 35;
    public double RedEyeCorrectionThreshold
    {
        get => _redEyeCorrectionThreshold;
        set
        {
            var threshold = Math.Clamp(double.IsFinite(value) ? value : 35, 0, 100);
            if (Set(ref _redEyeCorrectionThreshold, threshold))
                RaiseRedEyeCorrectionSettingsState();
        }
    }

    private string _redEyeCorrectionStatusText = Strings.MainRedEyeInactiveStatus;
    public string RedEyeCorrectionStatusText
    {
        get => _redEyeCorrectionStatusText;
        private set => Set(ref _redEyeCorrectionStatusText, value);
    }

    public string RedEyeCorrectionModeText => IsRedEyeCorrectionMode ? Strings.MainRedEyeOn : Strings.MainRedEyeOff;
    public string RedEyeCorrectionModeHelpText => IsRedEyeCorrectionMode
        ? Strings.MainRedEyeActiveHelp
        : Strings.MainRedEyeInactiveHelp;
    public string RedEyeCorrectionRadiusText => string.Create(CultureInfo.InvariantCulture, $"{RedEyeCorrectionRadius:0} px");
    public string RedEyeCorrectionStrengthText => string.Create(CultureInfo.InvariantCulture, $"{RedEyeCorrectionStrength:0}%");
    public string RedEyeCorrectionThresholdText => string.Create(CultureInfo.InvariantCulture, $"{RedEyeCorrectionThreshold:0}%");
    public string RedEyeCorrectionMarkText => HasRedEyeCorrectionMarks
        ? RedEyeCorrectionService.CreateSummary(RedEyeCorrectionMarks.ToList())
        : Strings.MainRedEyeNoMarks;
    public bool HasRedEyeCorrectionMarks => RedEyeCorrectionMarks.Count > 0;
    public bool CanApplyRedEyeCorrection => IsRedEyeCorrectionMode && HasRedEyeCorrectionMarks && CanUseRedEyeCorrection;
    public bool ShowRedEyeCorrectionOverlay => IsRedEyeCorrectionMode || HasRedEyeCorrectionMarks;
    private double RedEyeCorrectionNormalizedStrength => Math.Clamp(RedEyeCorrectionStrength / 100, RedEyeCorrectionService.MinStrength, RedEyeCorrectionService.MaxStrength);
    private double RedEyeCorrectionNormalizedThreshold => Math.Clamp(RedEyeCorrectionThreshold / 100, RedEyeCorrectionService.MinThreshold, RedEyeCorrectionService.MaxThreshold);

    private bool _isRetouchMode;
    public bool IsRetouchMode
    {
        get => _isRetouchMode;
        set
        {
            if (!Set(ref _isRetouchMode, value))
                return;

            if (value)
            {
                IsInspectorMode = false;
                IsSelectionMode = false;
                IsCropMode = false;
                IsExposureBrushMode = false;
                IsRedEyeCorrectionMode = false;
                _ocrWorkflow.Clear(cancelExtraction: true);
                ClearCanvasSelection();
                ClearCropSelection();
                ClearExposureBrushStrokes(showToast: false);
                ClearRedEyeCorrectionMarks(showToast: false);
                RetouchStatusText = HasRetouchSource
                    ? Strings.MainRetouchActiveWithSource
                    : Strings.MainRetouchActiveNoSource;
            }
            else if (!HasRetouchStrokes)
            {
                RetouchStatusText = Strings.MainRetouchInactiveStatus;
            }

            RaiseRetouchModeState();
        }
    }

    public ObservableCollection<RetouchBrushStroke> RetouchStrokes { get; } = [];

    private PixelCoordinate? _retouchSource;
    private PixelCoordinate? _retouchStrokeSourceAnchor;
    private PixelCoordinate? _retouchStrokeTargetAnchor;
    public bool HasRetouchSource => _retouchSource is not null;
    public string RetouchSourceText => _retouchSource is { } source
        ? Strings.Format(nameof(Strings.MainRetouchSourceFormat), source.X, source.Y)
        : Strings.MainRetouchNoSource;

    private double _retouchRadius = 28;
    public double RetouchRadius
    {
        get => _retouchRadius;
        set
        {
            var radius = Math.Clamp(double.IsFinite(value) ? value : 28, RetouchBrushService.MinRadius, RetouchBrushService.MaxRadius);
            if (Set(ref _retouchRadius, radius))
                RaiseRetouchSettingsState();
        }
    }

    private double _retouchStrength = 85;
    public double RetouchStrength
    {
        get => _retouchStrength;
        set
        {
            var strength = Math.Clamp(double.IsFinite(value) ? value : 85, 5, 100);
            if (Set(ref _retouchStrength, strength))
                RaiseRetouchSettingsState();
        }
    }

    private bool _isRetouchHealing;
    public bool IsRetouchHealing
    {
        get => _isRetouchHealing;
        private set
        {
            if (Set(ref _isRetouchHealing, value))
                RaiseRetouchSettingsState();
        }
    }

    private string _retouchStatusText = Strings.MainRetouchInactiveStatus;
    public string RetouchStatusText
    {
        get => _retouchStatusText;
        private set => Set(ref _retouchStatusText, value);
    }

    public string RetouchModeText => IsRetouchMode ? Strings.MainRetouchOn : Strings.MainRetouchOff;
    public string RetouchModeHelpText => IsRetouchMode
        ? Strings.MainRetouchActiveHelp
        : Strings.MainRetouchInactiveHelp;
    public string RetouchBrushModeText => IsRetouchHealing ? Strings.MainRetouchHealingBrush : Strings.MainRetouchCloneStamp;
    public string RetouchRadiusText => string.Create(CultureInfo.InvariantCulture, $"{RetouchRadius:0} px");
    public string RetouchStrengthText => string.Create(CultureInfo.InvariantCulture, $"{RetouchStrength:0}%");
    public string RetouchStrokeText => HasRetouchStrokes
        ? RetouchBrushService.CreateSummary(RetouchStrokes.ToList())
        : Strings.MainRetouchNoStrokes;
    public bool HasRetouchStrokes => RetouchStrokes.Count > 0;
    public bool CanApplyRetouch => IsRetouchMode && HasRetouchStrokes && CanUseRetouch;
    public bool ShowRetouchOverlay => IsRetouchMode || HasRetouchStrokes;
    private double RetouchNormalizedStrength => Math.Clamp(RetouchStrength / 100, RetouchBrushService.MinStrength, RetouchBrushService.MaxStrength);

    // -------------------- Slideshow (V30-33) --------------------
    // V110-09: the state, timer and stepping live in SlideshowController.

    public bool IsSlideshowActive => _slideshow.IsActive;

    public bool IsSlideshowPaused => _slideshow.IsPaused;

    public int SlideshowIntervalSeconds
    {
        get => _slideshow.IntervalSeconds;
        set => _slideshow.IntervalSeconds = value;
    }

    public bool SlideshowShuffle
    {
        get => _slideshow.Shuffle;
        set => _slideshow.Shuffle = value;
    }

    public bool SlideshowLoop
    {
        get => _slideshow.Loop;
        set => _slideshow.Loop = value;
    }

    public string SlideshowStatusText => _slideshow.StatusText;

    public ICommand ToggleSlideshowCommand { get; }
    public ICommand StartSlideshowCommand { get; }
    public ICommand StopSlideshowCommand { get; }
    public ICommand PauseSlideshowCommand { get; }
    public ICommand IncreaseSlideshowIntervalCommand { get; }
    public ICommand DecreaseSlideshowIntervalCommand { get; }
    public ICommand ToggleSlideshowShuffleCommand { get; }

    private void StartSlideshow()
    {
        if (!HasImage) return;
        _slideshow.Start();
    }

    public void StopSlideshow()
        => StopSlideshow(showToast: true);

    private void StopSlideshow(bool showToast) => _slideshow.Stop(showToast);

    private void ToggleSlideshow()
    {
        if (IsSlideshowActive) StopSlideshow();
        else StartSlideshow();
    }

    public void PauseResumeSlideshow() => _slideshow.PauseResume();

    /// <summary>
    /// V30-33: temporarily pauses the slideshow timer when the mouse hovers over the
    /// slideshow indicator chip. Resumes on mouse leave only if the pause was hover-initiated.
    /// </summary>
    public void SlideshowHoverPause() => _slideshow.HoverPause();

    public void SlideshowHoverResume() => _slideshow.HoverResume();

    private void ToggleSlideshowShuffle() => _slideshow.ToggleShuffle();

    // One slideshow step: move the navigator and load the picture it lands on.
    private async Task<bool> MoveSlideshowAsync(SlideshowStep step, int index)
    {
        // V140-306: the step used to move and then skip the load when the app was busy, so the
        // picture on screen no longer matched the position. A step during a slow decode now
        // replaces that load, as next does. Any other busy operation holds the step back, and the
        // show tries again on its next tick.
        var replacing = _replaceableLoad;
        if (IsOperationBusy && replacing is null)
            return true;

        var moved = step switch
        {
            SlideshowStep.First => _nav.MoveFirst(),
            SlideshowStep.Next => _nav.MoveNext(),
            _ => _nav.MoveToIndex(index)
        };
        if (!moved)
            return false;

        ResetPageState();
        var detail = BuildDecodeOperationDetail(_nav.CurrentPath ?? "");
        if (replacing is not null)
        {
            ReplaceRunningLoad(replacing, Strings.MainOpLoadingNext, detail);
            return true;
        }

        await LoadCurrentWithOperationStatusAsync(Strings.MainOpLoadingNext, detail);
        return true;
    }

    // -------------------- Rename editor state --------------------
    // V110-09: the state and its commit debounce live in RenameEditorController.

    public string EditableStem
    {
        get => _renameEditor.EditableStem;
        set => _renameEditor.EditableStem = value;
    }

    public string Extension
    {
        get => _renameEditor.Extension;
        set => _renameEditor.Extension = value;
    }

    public bool IsExtensionUnlocked
    {
        get => _renameEditor.IsExtensionUnlocked;
        set => _renameEditor.IsExtensionUnlocked = value;
    }

    public string ExtensionLockText => _renameEditor.ExtensionLockText;

    public string ExtensionLockHelpText => _renameEditor.ExtensionLockHelpText;

    /// <summary>
    /// Preview of what the target name will be after commit, including any " (2)" conflict suffix.
    /// </summary>
    public string RenamePreview => _renameEditor.RenamePreview;

    public enum RenameStatusKind { Idle, Pending, Saved, Conflict, Error }

    public RenameStatusKind RenameStatus
    {
        get => _renameEditor.RenameStatus;
        set => _renameEditor.RenameStatus = value;
    }

    public string RenameStatusText => _renameEditor.RenameStatusText;

    // -------------------- Recent folders (V20-02 UI consumer) --------------------

    // Mirror of SettingsService.GetRecentFolders() for ItemsControl binding. Refreshed on
    // construction and after every OpenFile. A folder that doesn't answer keeps its place in the
    // list, marked unavailable.
    public ObservableCollection<RecentFolderEntry> RecentFolders { get; } = new();

    private readonly Dictionary<string, bool> _recentFolderAnswers = new(StringComparer.OrdinalIgnoreCase);
    private bool _recentFolderCheckRunning;
    private bool _recentFolderCheckOwed;

    private void RefreshRecentFolders()
    {
        var stored = _settings.GetRecentFolders();
        RecentFolders.Clear();
        foreach (var folder in stored)
            RecentFolders.Add(new RecentFolderEntry(folder) { IsAvailable = _recentFolderAnswers.GetValueOrDefault(folder, true) });
        _ = CheckRecentFoldersAsync();
    }

    // Asking whether a folder exists can take many seconds on a share that is switched off, once
    // per folder. So the list shows straight away, and each folder is asked on a worker thread,
    // one at a time, and marked when its answer comes back.
    private async Task CheckRecentFoldersAsync()
    {
        if (_recentFolderCheckRunning)
        {
            _recentFolderCheckOwed = true;
            return;
        }

        _recentFolderCheckRunning = true;
        try
        {
            do
            {
                _recentFolderCheckOwed = false;
                foreach (var folder in RecentFolders.Select(entry => entry.Folder).ToArray())
                {
                    var answers = await Task.Run(() => FolderAnswers(folder));
                    MarkRecentFolder(folder, answers);
                }
            }
            while (_recentFolderCheckOwed);
        }
        finally
        {
            _recentFolderCheckRunning = false;
        }
    }

    private bool FolderAnswers(string folder)
    {
        try
        {
            return _folderExists(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void MarkRecentFolder(string folder, bool available)
    {
        _recentFolderAnswers[folder] = available;
        foreach (var entry in RecentFolders)
        {
            if (string.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase))
                entry.IsAvailable = available;
        }
    }

    public ObservableCollection<string> RecentTransferFolders { get; } = new();

    private void RefreshRecentTransferFolders()
    {
        var fresh = _settings.GetRecentTransferFolders();
        RecentTransferFolders.Clear();
        foreach (var f in fresh) RecentTransferFolders.Add(f);
    }

    // V110-09: the reading modes, their saved settings, labels, the continuous page list and the
    // read history live in ArchiveReaderController; what a change does to the open book (reload,
    // toast, page span) stays here.
    public ObservableCollection<ArchiveReadPositionService.ArchiveReadHistoryItem> RecentArchiveBooks => _archiveReader.RecentArchiveBooks;
    public ObservableCollection<ArchiveContinuousPageItem> ContinuousArchivePages => _archiveReader.ContinuousArchivePages;

    public bool ArchiveRightToLeft
    {
        get => _archiveReader.ArchiveRightToLeft;
        set
        {
            if (!_archiveReader.SetRightToLeft(value)) return;

            Raise(nameof(CanTurnLeftBookPage));
            Raise(nameof(CanTurnRightBookPage));
            CommandManager.InvalidateRequerySuggested();

            if (ArchiveSpreadModeEnabled && IsArchiveBook && HasDisplayImage && !IsOperationBusy)
                ReloadCurrentPreservingViewState(resetPreload: false);
        }
    }

    public bool ArchiveOldScanFilterEnabled
    {
        get => _archiveReader.ArchiveOldScanFilterEnabled;
        set
        {
            if (!_archiveReader.SetOldScanFilter(value)) return;

            if (IsArchiveBook && HasDisplayImage && !IsOperationBusy)
            {
                ReloadCurrentPreservingViewState(resetPreload: false);
                Toast(value ? Strings.MainToastCleanScanOn : Strings.MainToastCleanScanOff);
            }
        }
    }

    public bool ArchiveSpreadModeEnabled
    {
        get => _archiveReader.ArchiveSpreadModeEnabled;
        set
        {
            if (!_archiveReader.SetSpreadMode(value, out var endedContinuous)) return;

            if (endedContinuous)
                RaiseContinuousArchiveModeState();

            if (IsArchiveBook && HasDisplayImage && !IsOperationBusy)
            {
                ReloadCurrentPreservingViewState(resetPreload: false);
                Toast(value ? Strings.MainToastTwoPageOn : Strings.MainToastTwoPageOff);
            }
        }
    }

    private bool _wholeSlidesListed;
    private bool _hdrOcioViewApplied;
    private OcioDisplay _hdrOcioDisplayApplied;
    public bool ArchiveContinuousModeEnabled
    {
        get => _archiveReader.ArchiveContinuousModeEnabled;
        set
        {
            if (!_archiveReader.SetContinuousMode(value, out var wasSpread)) return;

            PageSpan = 1;
            RaiseContinuousArchiveModeState();

            if (IsArchiveBook && HasDisplayImage && !IsOperationBusy)
            {
                if (value && !wasSpread)
                    RebuildContinuousArchivePages();
                else
                {
                    ClearContinuousArchivePages();
                    ReloadCurrentPreservingViewState(resetPreload: false);
                }

                Toast(value ? Strings.MainToastContinuousReadingOn : Strings.MainToastContinuousReadingOff);
            }
            else if (!value)
            {
                ClearContinuousArchivePages();
            }
        }
    }

    private void RaiseContinuousArchiveModeState()
    {
        Raise(nameof(ArchiveContinuousModeEnabled));
        Raise(nameof(ArchiveContinuousModeText));
        Raise(nameof(ArchiveContinuousModeHint));
        Raise(nameof(ShowArchiveContinuousReader));
        Raise(nameof(ShowArchivePagedControls));
        Raise(nameof(ShowPrimaryImageCanvas));
        CommandManager.InvalidateRequerySuggested();
    }

    public void UpdateContinuousArchivePosition(int pageIndex)
    {
        if (!ArchiveContinuousModeEnabled || !IsArchiveBook || PageCount < 1)
            return;

        var target = Math.Clamp(pageIndex, 0, PageCount - 1);
        PageSpan = 1;
        if (target == PageIndex)
            return;

        PageIndex = target;
        if (CurrentPath is { } path)
        {
            ArchiveReadPositionService.SaveLastPageIndex(_settings, path, PageIndex, PageCount);
            RefreshArchiveReadHistory();
        }
    }

    private void RebuildContinuousArchivePages()
    {
        if (!ArchiveContinuousModeEnabled || CurrentPath is not { } path || !IsArchiveBook)
            ClearContinuousArchivePages();
        else
            _archiveReader.RebuildContinuousPages(path, PageCount, PageIndex, CurrentImage as BitmapSource, _currentArchivePassword);

        Raise(nameof(ShowArchiveContinuousReader));
        Raise(nameof(ShowPrimaryImageCanvas));
    }

    private void ClearContinuousArchivePages() => _archiveReader.ClearContinuousPages();

    private void RefreshArchiveReadHistory() => _archiveReader.RefreshReadHistory();

    // -------------------- Recent renames --------------------

    public ObservableCollection<RenameService.UndoEntry> RecentRenames { get; } = new();

    // -------------------- Photo metadata --------------------

    public ObservableCollection<MetadataFact> PhotoMetadataRows => _photoMetadata.Rows;

    public ObservableCollection<GenerationFact> GenerationRows => _photoMetadata.GenerationRows;

    /// <summary>The open photo's editable details, and metadata templates written to it or its folder.</summary>
    public MetadataEditorController MetadataEditor => _metadataEditor;

    // The watcher would take Images' own write for someone else's edit and reload the picture.
    private void BeforeMetadataWrite(IReadOnlyCollection<string> paths)
    {
        if (CurrentPath is { } current && paths.Contains(current, StringComparer.OrdinalIgnoreCase))
            _externalEditReload.Disarm();
    }

    private void AfterMetadataWrite(IReadOnlyCollection<string> paths)
    {
        foreach (var path in paths.Where(MetadataWriteService.WritesEmbedded))
            ShellChangeNotificationService.NotifyFileUpdated(path);

        if (_isDisposed || CurrentPath is not { } current || !paths.Contains(current, StringComparer.OrdinalIgnoreCase))
            return;

        _externalEditReload.Arm(current);
        _photoMetadata.Refresh(current);
    }

    public string MetadataStatusText => _photoMetadata.StatusText;

    public bool ShowMetadataStatus =>
        !string.IsNullOrWhiteSpace(MetadataStatusText) &&
        !string.Equals(MetadataStatusText, PhotoMetadataController.EmptyStatusText, StringComparison.Ordinal);

    public bool IsMetadataLoading => _photoMetadata.IsLoading;

    public bool CanToggleMetadataHud => HasDisplayImage && !IsPeekMode;

    public bool IsMetadataHudVisible
    {
        get => _isMetadataHudVisible;
        private set
        {
            if (Set(ref _isMetadataHudVisible, value))
            {
                _settings.SetBool(Keys.MetadataHudVisible, value);
                Raise(nameof(ShowMetadataHud));
                Raise(nameof(MetadataHudToggleTooltip));
            }
        }
    }

    public bool ShowMetadataHud => CanToggleMetadataHud && IsMetadataHudVisible;

    public string MetadataHudToggleTooltip => IsMetadataHudVisible
        ? Strings.MainMetadataHudHide
        : Strings.MainMetadataHudShow;

    private void ToggleMetadataHud()
    {
        if (!CanToggleMetadataHud) return;

        IsMetadataHudVisible = !IsMetadataHudVisible;
        Toast(IsMetadataHudVisible ? Strings.MainToastMetadataHudOn : Strings.MainToastMetadataHudOff);
    }

    // RD-05: keep the current zoom factor across image navigation.
    public bool IsZoomLocked
    {
        get => _isZoomLocked;
        set
        {
            if (Set(ref _isZoomLocked, value))
                _settings.SetBool(Keys.ZoomLock, value);
        }
    }

    // Loupe magnification (Settings-adjustable); bound to ZoomPanImage.LoupeFactor.
    public double LoupeMagnification => _settings.GetDouble(Keys.LoupeFactor, 2.0);

    private void ToggleZoomLock()
    {
        IsZoomLocked = !IsZoomLocked;
        Toast(IsZoomLocked ? Strings.MainToastZoomLockOn : Strings.MainToastZoomLockOff);
    }

    // RD-04: checkerboard behind transparent images.
    public bool ShowTransparencyGrid
    {
        get => _showTransparencyGrid;
        set
        {
            if (Set(ref _showTransparencyGrid, value))
                _settings.SetBool(Keys.TransparencyGrid, value);
        }
    }

    private void ToggleTransparencyGrid()
    {
        ShowTransparencyGrid = !ShowTransparencyGrid;
        Toast(ShowTransparencyGrid ? Strings.MainToastTransparencyGridOn : Strings.MainToastTransparencyGridOff);
    }

    private bool _isColorInverted;
    // Momentary, per-image display toggle: not persisted, and reset on every navigation/clear.
    public bool IsColorInverted
    {
        get => _isColorInverted;
        set => Set(ref _isColorInverted, value);
    }

    private void ToggleInvertColors()
    {
        IsColorInverted = !IsColorInverted;
        Toast(IsColorInverted ? Strings.MainToastInvertColorsOn : Strings.MainToastInvertColorsOff);
    }

    // V140-131: soft proof. A view mode for the session, kept across pictures and not saved.
    private SoftProofSettings? _currentSoftProof;
    private string? _softProofKey;

    public bool IsSoftProofOn => _currentSoftProof is not null;

    /// <summary>The output the canvas proofs against, or null when the proof is off.</summary>
    public SoftProofSettings? CurrentSoftProof
    {
        get => _currentSoftProof;
        private set
        {
            if (!Set(ref _currentSoftProof, value))
                return;
            Raise(nameof(IsSoftProofOn));
            Raise(nameof(SoftProofChipText));
        }
    }

    public string SoftProofChipText => _currentSoftProof is { } proof
        ? Strings.Format(nameof(Strings.MainSoftProofChipFormat), proof.ProfileName)
        : string.Empty;

    private void ToggleSoftProof()
    {
        if (IsSoftProofOn)
        {
            CurrentSoftProof = null;
            _softProofKey = null;
            Toast(Strings.MainToastSoftProofOff);
            return;
        }

        if (LoadSoftProof(out var key, out var problem) is not { } proof)
        {
            Toast(problem);
            return;
        }

        _softProofKey = key;
        CurrentSoftProof = proof;
        Toast(IsTilePyramidActive
            ? Strings.MainSoftProofTilesUnsupported
            : Strings.Format(nameof(Strings.MainToastSoftProofOnFormat), proof.ProfileName));
    }

    private SoftProofSettings? LoadSoftProof(out string key, out string problem)
    {
        var path = _settings.GetString(Keys.SoftProofProfile, string.Empty).Trim();
        var intent = Enum.TryParse<SoftProofIntent>(_settings.GetString(Keys.SoftProofIntent, nameof(SoftProofIntent.RelativeColorimetric)), out var parsed)
            ? parsed
            : SoftProofIntent.RelativeColorimetric;
        var blackPoint = _settings.GetBool(Keys.SoftProofBlackPoint, true);
        var gamutWarning = _settings.GetBool(Keys.SoftProofGamutWarning, false);
        var display = ImageLoader.DisplayProfileForProof();
        key = $"{path}|{intent}|{blackPoint}|{gamutWarning}|{display?.Length ?? 0}";
        problem = string.Empty;
        if (path.Length == 0)
        {
            problem = Strings.MainSoftProofNoProfile;
            return null;
        }

        var proof = SoftProofService.Load(path, intent, blackPoint, gamutWarning, display, out var reason);
        if (proof is null)
            problem = Strings.Format(nameof(Strings.MainSoftProofProfileProblemFormat), reason ?? string.Empty);
        return proof;
    }

    /// <summary>After Settings closes: a proof that's on picks up a changed profile, intent or display.</summary>
    private void RefreshSoftProof()
    {
        if (!IsSoftProofOn)
            return;

        var proof = LoadSoftProof(out var key, out var problem);
        if (key == _softProofKey && proof is not null)
            return;

        _softProofKey = proof is null ? null : key;
        CurrentSoftProof = proof;
        if (proof is null)
            Toast(problem);
    }

    /// <summary>V50-07: one watched file was done or failed, or a watched folder couldn't start.</summary>
    internal void ShowWatchFolderReport(WatchFolderReport report)
        => Toast(report.Outcome switch
        {
            WatchFolderOutcome.Processed => Strings.Format(nameof(Strings.MainWatchFolderProcessedFormat), Path.GetFileName(report.Path)),
            WatchFolderOutcome.Failed => Strings.Format(nameof(Strings.MainWatchFolderFailedFormat), Path.GetFileName(report.Path), report.Detail ?? string.Empty),
            _ => Strings.Format(nameof(Strings.MainWatchFolderRuleOffFormat), report.Path, report.Detail ?? string.Empty),
        });

    /// <summary>The canvas couldn't make the proof; the picture stays as it is.</summary>
    internal void ReportSoftProofFailure(string reason)
        => Toast(Strings.Format(nameof(Strings.MainSoftProofFailedFormat), reason));

    private BitmapSource? _photoCullingOverlay;
    public BitmapSource? PhotoCullingOverlay
    {
        get => _photoCullingOverlay;
        private set
        {
            if (Set(ref _photoCullingOverlay, value))
                Raise(nameof(ShowPhotoCullingOverlayStatus));
        }
    }

    public bool IsFocusPeakingEnabled
    {
        get => _isFocusPeakingEnabled;
        private set
        {
            if (!Set(ref _isFocusPeakingEnabled, value))
                return;

            _settings.SetBool(Keys.FocusPeaking, value);
            Raise(nameof(PhotoCullingOverlayStatusText));
            Raise(nameof(ShowPhotoCullingOverlayStatus));
            RefreshPhotoCullingOverlay();
        }
    }

    public bool IsExposureClippingEnabled
    {
        get => _isExposureClippingEnabled;
        private set
        {
            if (!Set(ref _isExposureClippingEnabled, value))
                return;

            _settings.SetBool(Keys.ExposureClipping, value);
            Raise(nameof(PhotoCullingOverlayStatusText));
            Raise(nameof(ShowPhotoCullingOverlayStatus));
            RefreshPhotoCullingOverlay();
        }
    }

    public bool ShowPhotoCullingOverlayStatus =>
        !IsCompareMode && PhotoCullingOverlay is not null &&
        (IsFocusPeakingEnabled || IsExposureClippingEnabled);

    public string PhotoCullingOverlayStatusText
    {
        get
        {
            var status = (IsFocusPeakingEnabled, IsExposureClippingEnabled) switch
            {
                (true, true) => Strings.MainPhotoCullingBothStatus,
                (true, false) => Strings.MainFocusPeakingStatus,
                (false, true) => Strings.MainExposureClippingStatus,
                _ => string.Empty,
            };
            return IsFocusPeakingEnabled && _photoPossiblyOutOfFocus ? $"{status} · {Strings.MainPossiblyOutOfFocus}" : status;
        }
    }

    // V140-370: focus peaking also says when even the sharpest part of the photo is soft.
    private bool _photoPossiblyOutOfFocus;

    private void SetPhotoPossiblyOutOfFocus(bool soft)
    {
        if (_photoPossiblyOutOfFocus == soft) return;
        _photoPossiblyOutOfFocus = soft;
        Raise(nameof(PhotoCullingOverlayStatusText));
    }

    private void ToggleFocusPeaking()
    {
        if (!CanUsePhotoCullingOverlays)
            return;

        IsFocusPeakingEnabled = !IsFocusPeakingEnabled;
        Toast(IsFocusPeakingEnabled ? Strings.MainToastFocusPeakingOn : Strings.MainToastFocusPeakingOff);
    }

    private void ToggleExposureClipping()
    {
        if (!CanUsePhotoCullingOverlays)
            return;

        IsExposureClippingEnabled = !IsExposureClippingEnabled;
        Toast(IsExposureClippingEnabled ? Strings.MainToastExposureClippingOn : Strings.MainToastExposureClippingOff);
    }

    private async void RefreshPhotoCullingOverlay()
    {
        var previous = _photoCullingOverlayCts;
        _photoCullingOverlayCts = null;
        previous?.Cancel();
        previous?.Dispose();

        var mode = PhotoCullingOverlayMode.None;
        if (IsFocusPeakingEnabled)
            mode |= PhotoCullingOverlayMode.FocusPeaking;
        if (IsExposureClippingEnabled)
            mode |= PhotoCullingOverlayMode.ExposureClipping;

        if (_isDisposed || mode == PhotoCullingOverlayMode.None ||
            CurrentImage is not BitmapSource bitmap || IsTilePyramidActive || IsCompareMode || IsAnimated)
        {
            PhotoCullingOverlay = null;
            SetPhotoPossiblyOutOfFocus(false);
            return;
        }

        BitmapSource source = bitmap;
        if (!source.IsFrozen)
        {
            source = source.Clone();
            source.Freeze();
        }

        var cancellation = new CancellationTokenSource();
        _photoCullingOverlayCts = cancellation;
        try
        {
            var (overlay, soft) = await Task.Run(
                () => (PhotoCullingOverlayService.CreateOverlay(source, mode, cancellation.Token),
                    mode.HasFlag(PhotoCullingOverlayMode.FocusPeaking) &&
                    PhotoCullingOverlayService.IsPossiblyOutOfFocus(source, cancellation.Token)),
                cancellation.Token);
            if (!_isDisposed && ReferenceEquals(_photoCullingOverlayCts, cancellation) && !cancellation.IsCancellationRequested)
            {
                PhotoCullingOverlay = overlay;
                SetPhotoPossiblyOutOfFocus(soft);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Image navigation and rapid toggle changes supersede stale analysis work.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_photoCullingOverlayCts, cancellation))
            {
                PhotoCullingOverlay = null;
                SetPhotoPossiblyOutOfFocus(false);
            }
            _log.LogWarning(ex, "Photo-culling overlay generation failed");
        }
        finally
        {
            if (ReferenceEquals(_photoCullingOverlayCts, cancellation))
                _photoCullingOverlayCts = null;
            cancellation.Dispose();
        }
    }

    private void RefreshPhotoMetadata(string path)
    {
        HideGainMapOverlay();
        _photoMetadata.Refresh(path);
        _ = _metadataEditor.LoadDetailsAsync(path);
    }

    public ICommand ToggleGainMapOverlayCommand { get; }

    /// <summary>The open JPEG carries a gain map picture that can be shown over it.</summary>
    public bool CanShowGainMap =>
        HasImage && !IsCompareMode && GainMapInspectionService.CanExtract(_photoMetadata.GainMap, CurrentPath);

    private BitmapSource? _gainMapOverlay;
    public BitmapSource? GainMapOverlay
    {
        get => _gainMapOverlay;
        private set
        {
            if (Set(ref _gainMapOverlay, value))
                Raise(nameof(IsGainMapOverlayVisible));
        }
    }

    public bool IsGainMapOverlayVisible => GainMapOverlay is not null;

    private int _gainMapRequest;

    private void HideGainMapOverlay()
    {
        _gainMapRequest++;
        GainMapOverlay = null;
    }

    private async void ToggleGainMapOverlay()
    {
        if (IsGainMapOverlayVisible)
        {
            HideGainMapOverlay();
            Toast(Strings.MainToastGainMapOff);
            return;
        }

        var path = CurrentPath;
        if (!CanShowGainMap || path is null)
            return;

        var request = ++_gainMapRequest;
        BitmapSource? map = null;
        try
        {
            map = await Task.Run(() => GainMapInspectionService.ExtractGainMap(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageMagick.MagickException or InvalidOperationException or ArgumentException)
        {
            _log.LogWarning(ex, "Gain map could not be read from a {Extension} file", Path.GetExtension(path));
        }

        if (_isDisposed || request != _gainMapRequest || !string.Equals(path, CurrentPath, StringComparison.OrdinalIgnoreCase))
            return;

        GainMapOverlay = map;
        Toast(map is null ? Strings.MainToastGainMapUnreadable : Strings.MainToastGainMapOn);
    }

    private void ClearPhotoMetadata()
    {
        HideGainMapOverlay();
        _photoMetadata.Clear();
        _metadataEditor.ClearDetails();
    }

    // The metadata is read again only once the picture has loaded. Until then the last photo's
    // description would be read out for this one.
    private void ClearPhotoMetadataOfOtherFile(string path)
    {
        if (!string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            ClearPhotoMetadata();
    }

    private void RaisePhotoMetadataState()
    {
        Raise(nameof(CanShowGainMap));
        Raise(nameof(IsMetadataLoading));
        Raise(nameof(MetadataStatusText));
        Raise(nameof(ShowMetadataStatus));
        Raise(nameof(ImageAccessibleName));
        Raise(nameof(ImageAccessibleDescription));
    }

    public ObservableCollection<MetadataFact> ColorAnalysisRows => _colorAnalysis.Rows;

    public bool IsColorAnalysisLoading => _colorAnalysis.IsLoading;

    public string ColorAnalysisStatusText => _colorAnalysis.StatusText;

    public string ColorAnalysisWarningText => _colorAnalysis.WarningText;

    public bool ShowColorAnalysisPanel =>
        ColorAnalysisRows.Count > 0 ||
        !string.IsNullOrWhiteSpace(ColorAnalysisStatusText) ||
        !string.IsNullOrWhiteSpace(ColorAnalysisWarningText);

    private void RefreshColorAnalysis(string path)
    {
        _colorAnalysis.Refresh(path);
    }

    private void ClearColorAnalysis()
    {
        _colorAnalysis.Clear();
    }

    private void RaiseColorAnalysisState()
    {
        Raise(nameof(IsColorAnalysisLoading));
        Raise(nameof(ColorAnalysisStatusText));
        Raise(nameof(ColorAnalysisWarningText));
        Raise(nameof(ShowColorAnalysisPanel));
    }

    // -------------------- C2PA content credentials --------------------

    /// <summary>Z, time and channel controls for an OME-TIFF or ImageJ hyperstack.</summary>
    public StackNavigationController Stack => _stack;

    private void RefreshStack(string path)
    {
        var extension = Path.GetExtension(path);
        var tiffPath = PageCount < 2 || IsTilePyramidActive
            ? null
            : extension.Equals(".tif", StringComparison.OrdinalIgnoreCase) || extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase)
                ? path
                : BioFormatsBridge.IsBioFormatsExtension(extension) ? BioFormatsBridge.CachedOmeTiff(path) : null;
        if (tiffPath is null)
            _stack.Clear();
        else
            _stack.Refresh(path, tiffPath, PageIndex, PageCount);
    }

    /// <summary>OpenImageIO is on and staged, so idiff can measure the open picture against another file.</summary>
    public bool ShowMeasureDifference => OiioToolRuntime.IsActive && CurrentPath is not null;

    private string? _oiioInfoText;
    private int _oiioInfoGeneration;

    /// <summary>oiiotool's header listing for an open DPX or Cineon file.</summary>
    public string? OiioInfoText
    {
        get => _oiioInfoText;
        private set
        {
            if (Set(ref _oiioInfoText, value))
                Raise(nameof(HasOiioInfo));
        }
    }

    public bool HasOiioInfo => !string.IsNullOrEmpty(OiioInfoText);

    private void RefreshOiioInfo(string? path)
    {
        var generation = ++_oiioInfoGeneration;
        OiioInfoText = null;
        Raise(nameof(ShowMeasureDifference));
        if (path is null || !OiioToolRuntime.IsActive || !OiioToolRuntime.IsDpxOrCineon(path))
            return;

        _ = Task.Run(() => OiioToolRuntime.ReadInfo(path)).ContinueWith(task => _uiDispatcher.BeginInvoke(() =>
        {
            if (generation == _oiioInfoGeneration && !_isDisposed && task.IsCompletedSuccessfully)
                OiioInfoText = task.Result;
        }), TaskScheduler.Default);
    }

    private async Task MeasureDifferenceAsync()
    {
        if (CurrentPath is not { } current || PickCompareFile() is not { } other)
            return;

        var first = Path.GetFileName(current);
        var second = Path.GetFileName(other);
        try
        {
            var result = await Task.Run(() => OiioToolRuntime.Compare(current, other));
            if (result.Passed)
                Toast(Strings.Format(nameof(Strings.OiioCompareMatchFormat), first, second));
            else if (result.ExitCode is 1 or 2 && result.MaxErrorAt is { } at)
                Toast(Strings.Format(nameof(Strings.OiioCompareDifferFormat), first, second,
                    result.MaxError.ToString("G4", System.Globalization.CultureInfo.CurrentCulture), at));
            else
                Toast(Strings.Format(nameof(Strings.OiioCompareFailedFormat), first, second,
                    result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            _log.LogWarning(ex, "idiff could not compare {First} and {Second}", first, second);
            Toast(Strings.Format(nameof(Strings.OiioCompareFailedFormat), first, second, ex.Message));
        }
    }

    private void OnStackCompositeReady(object? sender, StackCompositeReadyEventArgs e)
    {
        if (!string.Equals(e.Path, CurrentPath, StringComparison.OrdinalIgnoreCase) || IsTilePyramidActive || IsImageLoading)
            return;

        CurrentImage = e.Image;
        if (e.Page is { } page && page < PageCount)
            PageIndex = page;
    }

    public C2paInspectionResult? C2paResult => _c2paInspection.Result;

    public bool IsC2paLoading => _c2paInspection.IsLoading;

    public bool HasC2paCredentials => _c2paInspection.HasCredentials;

    public string C2paTrustBadgeText => _c2paInspection.TrustBadgeText;

    public string C2paTrustBadgeTooltip => _c2paInspection.TrustBadgeTooltip;

    public string C2paIdentityStatusText => _c2paInspection.IdentityStatusText;

    public string C2paStatusText => _c2paInspection.StatusText;

    public string C2paCredentialsNoteText => _c2paInspection.CredentialsNoteText;

    public bool ShowC2paPanel => _c2paInspection.ShowsPanel;

    public string C2paClaimGeneratorText
    {
        get
        {
            if (C2paResult?.Claims is not { Count: > 0 } claims) return "";
            var active = C2paResult.ActiveManifestLabel is not null
                ? claims.FirstOrDefault(c => c.Label == C2paResult.ActiveManifestLabel) ?? claims[^1]
                : claims[^1];
            return active.ClaimGenerator ?? "";
        }
    }

    public string C2paSignatureDateText
    {
        get
        {
            if (C2paResult?.Claims is not { Count: > 0 } claims) return "";
            var active = C2paResult.ActiveManifestLabel is not null
                ? claims.FirstOrDefault(c => c.Label == C2paResult.ActiveManifestLabel) ?? claims[^1]
                : claims[^1];
            return active.SignatureDate ?? "";
        }
    }

    public string C2paAssertionsSummaryText
    {
        get
        {
            if (C2paResult?.Claims is not { Count: > 0 } claims) return "";
            var active = C2paResult.ActiveManifestLabel is not null
                ? claims.FirstOrDefault(c => c.Label == C2paResult.ActiveManifestLabel) ?? claims[^1]
                : claims[^1];
            if (active.Assertions.Count == 0) return "";
            return string.Join("; ", active.Assertions.Select(a => a.Summary).Distinct());
        }
    }

    public string C2paIngredientsSummaryText
    {
        get
        {
            if (C2paResult?.Claims is not { Count: > 0 } claims) return "";
            var active = C2paResult.ActiveManifestLabel is not null
                ? claims.FirstOrDefault(c => c.Label == C2paResult.ActiveManifestLabel) ?? claims[^1]
                : claims[^1];
            if (active.Ingredients.Count == 0) return "";
            return string.Join(", ", active.Ingredients.Select(i =>
                $"{i.Title} ({i.Relationship})"));
        }
    }

    /// <summary>V140-182: what the manifest's AI disclosure says, one fact per line.</summary>
    public string C2paAiDisclosureText
    {
        get
        {
            if (ActiveC2paClaim()?.AiDisclosure is not { } disclosure) return "";
            var lines = new List<string>();
            if (disclosure.ModelName is { } name) lines.Add(Strings.Format("C2paAiModelFormat", name));
            lines.Add(Strings.Format("C2paAiModelTypeFormat", disclosure.ModelType));
            if (disclosure.ModelIdentifier is { } link) lines.Add(Strings.Format("C2paAiModelLinkFormat", link));
            if (disclosure.HumanOversightLevel is { } level) lines.Add(Strings.Format("C2paAiOversightFormat", level.Replace('_', ' ')));
            if (disclosure.ScientificDomains.Count > 0) lines.Add(Strings.Format("C2paAiDomainsFormat", string.Join(", ", disclosure.ScientificDomains)));
            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasC2paRegions => ActiveC2paClaim()?.Regions.Count > 0;

    private bool _showC2paRegions = true;

    /// <summary>Whether the areas the manifest says were changed are outlined on the picture.</summary>
    public bool ShowC2paRegions
    {
        get => _showC2paRegions;
        set
        {
            if (Set(ref _showC2paRegions, value))
                Raise(nameof(C2paRegionOutlines));
        }
    }

    public IReadOnlyList<C2paRegionOutline>? C2paRegionOutlines
    {
        get
        {
            if (!ShowC2paRegions || ActiveC2paClaim() is not { Regions.Count: > 0 } claim) return null;
            var (width, height) = C2paResult?.AssetSize ?? (PixelWidth, PixelHeight);
            return claim.Regions
                .Select(region => new C2paRegionOutline(region.Name, region.Outline(width, height)))
                .Where(outline => outline.Points.Count >= 3)
                .ToList();
        }
    }

    private C2paClaim? ActiveC2paClaim()
    {
        if (C2paResult?.Claims is not { Count: > 0 } claims) return null;
        return C2paResult.ActiveManifestLabel is not null
            ? claims.FirstOrDefault(c => c.Label == C2paResult.ActiveManifestLabel) ?? claims[^1]
            : claims[^1];
    }

    private void RefreshC2paInspection(string path) => _c2paInspection.Refresh(path);

    private void ClearC2paInspection() => _c2paInspection.Clear();

    private void RaiseC2paInspectionState()
    {
        Raise(nameof(IsC2paLoading));
        Raise(nameof(HasC2paCredentials));
        Raise(nameof(C2paTrustBadgeText));
        Raise(nameof(C2paTrustBadgeTooltip));
        Raise(nameof(C2paIdentityStatusText));
        Raise(nameof(C2paCredentialsNoteText));
        Raise(nameof(C2paStatusText));
        Raise(nameof(ShowC2paPanel));
        Raise(nameof(C2paResult));
        Raise(nameof(C2paClaimGeneratorText));
        Raise(nameof(C2paSignatureDateText));
        Raise(nameof(C2paAssertionsSummaryText));
        Raise(nameof(C2paIngredientsSummaryText));
        Raise(nameof(C2paAiDisclosureText));
        Raise(nameof(HasC2paRegions));
        Raise(nameof(C2paRegionOutlines));
    }

    // -------------------- Folder preview strip --------------------

    public ObservableCollection<FolderPreviewItem> FolderPreviewItems => _folderPreview.Items;
    public BulkObservableCollection<FolderPreviewItem> GalleryItems { get; } = [];
    private IReadOnlyList<AssetSmartFilterItem> _gallerySmartFilterIndex = [];
    private string _gallerySmartFilterSignature = "";
    private string? _gallerySmartFilterPendingSignature;
    private int _gallerySmartFilterGeneration;
    private string _galleryFilterSummaryText = "";
    private bool _isGallerySmartFilterIndexing;

    private double _galleryTileSize = 180;
    public double GalleryTileSize
    {
        get => _galleryTileSize;
        set
        {
            if (Set(ref _galleryTileSize, Math.Clamp(value, 80, 320)))
            {
                Raise(nameof(GalleryTileImageHeight));
                Raise(nameof(GalleryTileStrideWidth));
                Raise(nameof(GalleryTileStrideHeight));
                _settings.SetString(Keys.GalleryTileSize, value.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
    public double GalleryTileImageHeight => Math.Round(_galleryTileSize * 0.7);
    public double GalleryTileStrideWidth => _galleryTileSize + 10;
    public double GalleryTileStrideHeight => GalleryTileImageHeight + 72;

    private bool _isGalleryOpen;
    public bool IsGalleryOpen
    {
        get => _isGalleryOpen;
        set
        {
            if (!Set(ref _isGalleryOpen, value)) return;

            if (value)
            {
                RefreshGalleryItems();
                SelectedGalleryItem = StackTileFor(CurrentFolderPreviewItem?.Path) ?? CurrentFolderPreviewItem ?? GalleryItems.FirstOrDefault() ?? FolderPreviewItems.FirstOrDefault();
                if (ShowGalleryMarks)
                    _folderPreview.EnsureMarksForShownTiles();
            }

            Raise(nameof(CanToggleGallery));
            Raise(nameof(ShowGallery));
            Raise(nameof(ShowGalleryFilterEmpty));
            Raise(nameof(GalleryStatusText));
            Raise(nameof(GalleryToggleTooltip));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private FolderPreviewItem? _selectedGalleryItem;
    public FolderPreviewItem? SelectedGalleryItem
    {
        get => _selectedGalleryItem;
        set
        {
            if (Set(ref _selectedGalleryItem, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool CanToggleGallery => IsGalleryOpen || (HasImage && !IsPeekMode);
    public bool ShowGallery => IsGalleryOpen && HasImage && FolderPreviewItems.Count > 0 && !IsPeekMode;
    public string GalleryToggleTooltip => IsGalleryOpen ? Strings.MainGalleryCloseTooltip : Strings.MainGalleryOpenTooltip;
    public string GalleryStatusText
    {
        get
        {
            var total = FolderPreviewItems.Count;
            var smartSummary = string.IsNullOrWhiteSpace(GalleryFilterSummaryText)
                ? ""
                : $" · {GalleryFilterSummaryText}";

            if (HasGalleryFilter)
                return Strings.FormatPlural("MainGalleryStatusFilteredFormat", total, _galleryFilteredPaths.Length, total, FolderSortLabel, smartSummary);

            return Strings.FormatPlural("MainGalleryStatusFormat", total, total, FolderSortLabel);
        }
    }
    public bool HasGalleryFilter => !string.IsNullOrWhiteSpace(GalleryFilterText);
    public bool ShowGalleryFilterEmpty => ShowGallery && HasGalleryFilter && !IsGallerySmartFilterIndexing && GalleryItems.Count == 0;
    public bool IsGallerySmartFilterIndexing
    {
        get => _isGallerySmartFilterIndexing;
        private set
        {
            if (!Set(ref _isGallerySmartFilterIndexing, value))
                return;

            Raise(nameof(ShowGalleryFilterEmpty));
            Raise(nameof(GalleryStatusText));
        }
    }
    public string GalleryFilterSummaryText => _galleryFilterSummaryText;
    public string GalleryFilterTooltip => Strings.MainGalleryFilterTooltip;

    private string _galleryFilterText = "";
    public string GalleryFilterText
    {
        get => _galleryFilterText;
        set
        {
            var normalized = value ?? "";
            if (!Set(ref _galleryFilterText, normalized)) return;

            RefreshGalleryItems();
            Raise(nameof(HasGalleryFilter));
            Raise(nameof(ShowGalleryFilterEmpty));
            Raise(nameof(GalleryStatusText));
            Raise(nameof(GalleryFilterSummaryText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public FolderPreviewItem? CurrentFolderPreviewItem
        => FolderPreviewItems.FirstOrDefault(item => item.IsCurrent);

    public bool IsFilmstripVisible
    {
        get => _isFilmstripVisible;
        private set
        {
            if (!Set(ref _isFilmstripVisible, value)) return;
            _settings.SetBool(Keys.FilmstripVisible, value);
            RaiseFolderPreviewState();
        }
    }

    public bool CanToggleFilmstrip => _nav.Count > 1;

    public bool ShowFilmstrip => IsFilmstripVisible && FolderPreviewItems.Count > 0;

    public bool ShowSideFolderPreview => !IsFilmstripVisible && FolderPreviewItems.Count > 0;

    public string FilmstripToggleTooltip => IsFilmstripVisible ? Strings.MainFilmstripHideTooltip : Strings.MainFilmstripShowTooltip;

    public DirectorySortMode CurrentSortMode => _nav.SortMode;

    public string FolderSortLabel => DirectorySortModeInfo.ShortLabel(_nav.SortMode);

    public string FolderSortTooltip => Strings.Format(nameof(Strings.MainFolderSortTooltipFormat), DirectorySortModeInfo.DisplayName(_nav.SortMode));

    public int ThumbnailFailureCount => _folderPreview.ThumbnailFailureCount;
    public bool HasThumbnailFailures => _folderPreview.HasThumbnailFailures;
    public string ThumbnailFailureStatusText => _folderPreview.ThumbnailFailureStatusText;

    private void RefreshFolderPreview()
    {
        _folderPreview.Refresh(_nav.Files, _nav.CurrentIndex, path => _nav.GetPairCompanion(path) is not null, _nav.IsHeifPair);
    }

    private void EnsurePreviewThumbnail(FolderPreviewItem? item)
    {
        _folderPreview.EnsureThumbnail(item);
        if (ShowGalleryMarks && IsGalleryOpen)
            _folderPreview.EnsureMarks(item);
    }

    private bool? _showGalleryMarks;

    /// <summary>
    /// Gallery tiles show stars, a color label and a reject mark (V140-268). Turning it off takes
    /// the marks off every tile; turning it on reads them again for the tiles already shown.
    /// </summary>
    public bool ShowGalleryMarks
    {
        get => _showGalleryMarks ??= _settings.GetBool(Keys.GalleryShowMarks, true);
        internal set
        {
            if (_showGalleryMarks == value) return;
            _showGalleryMarks = value;
            Raise(nameof(ShowGalleryMarks));
            if (!value)
                _folderPreview.ClearMarks();
            else if (IsGalleryOpen)
                _folderPreview.EnsureMarksForShownTiles();
        }
    }

    private void OpenPreviewItem(FolderPreviewItem? item)
    {
        if (item is null || !File.Exists(item.Path)) return;
        BeginOpenFile(item.Path);
    }

    private void RevealPreviewItem(FolderPreviewItem? item)
    {
        RevealPathInExplorer(item?.Path);
    }

    private void CopyPreviewPath(FolderPreviewItem? item)
    {
        CopyPath(item?.Path);
    }

    private void ToggleFilmstrip()
    {
        if (!CanToggleFilmstrip) return;

        IsFilmstripVisible = !IsFilmstripVisible;
        Toast(IsFilmstripVisible ? Strings.MainToastFilmstripShown : Strings.MainToastFilmstripHidden);
    }

    private void SetFolderSort(object? parameter)
    {
        if (!DirectorySortModeInfo.TryParseCommandParameter(parameter, out var mode)) return;
        if (!_nav.SetSortMode(mode, resortExplicitList: true)) return;

        _settings.SetString(Keys.ViewerSortMode, mode.ToString());
        RaiseFolderPreviewState();
        Toast(Strings.Format(nameof(Strings.MainToastSortedByFormat), DirectorySortModeInfo.DisplayName(mode)));
    }

    /// <summary>
    /// Uses the sort of the Explorer window a file was opened from. The saved sort stays as it is,
    /// and picking a sort here still replaces this one.
    /// </summary>
    private bool? _wheelNavigation;

    /// <summary>When on, the wheel steps through the folder and Ctrl with the wheel zooms.</summary>
    public bool WheelNavigation
    {
        get => _wheelNavigation ??= _settings.GetBool(Keys.WheelNavigation, false);
        private set
        {
            if (_wheelNavigation == value) return;
            _wheelNavigation = value;
            Raise(nameof(WheelNavigation));
        }
    }

    private bool? _dontEnlargeSmallPictures;

    /// <summary>When on, Fit stops at 100%, so a picture smaller than the window opens at its own size.</summary>
    public bool DontEnlargeSmallPictures
    {
        get => _dontEnlargeSmallPictures ??= _settings.GetBool(Keys.DontEnlargeSmallPictures, false);
        private set
        {
            if (_dontEnlargeSmallPictures == value) return;
            _dontEnlargeSmallPictures = value;
            Raise(nameof(DontEnlargeSmallPictures));
        }
    }

    public void FollowExplorerSort(DirectorySortMode mode)
    {
        if (_nav.SetSortMode(mode))
            RaiseFolderPreviewState();
    }

    private void RestorePersistedSortMode()
    {
        var raw = _settings.GetString(Keys.ViewerSortMode);
        if (raw is not null && Enum.TryParse<DirectorySortMode>(raw, ignoreCase: true, out var mode))
            _nav.SetSortMode(mode);
    }

    private void RestorePersistedGalleryTileSize()
    {
        var raw = _settings.GetString(Keys.GalleryTileSize);
        if (raw is not null && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var size))
            _galleryTileSize = Math.Clamp(size, 80, 320);
    }

    private void ToggleGallery()
    {
        if (IsGalleryOpen)
        {
            IsGalleryOpen = false;
            Toast(Strings.MainToastGalleryClosed);
            return;
        }

        if (FolderPreviewItems.Count == 0)
        {
            Toast(Strings.MainToastGalleryOpenFolder);
            return;
        }

        IsGalleryOpen = true;
        Toast(Strings.MainToastGalleryOpen);
    }

    private void OpenSelectedGalleryItem()
    {
        OpenPreviewItem(SelectedGalleryItem);
        IsGalleryOpen = false;
    }

    private void ApplyGallerySmartFilter(object? parameter)
    {
        if (parameter is not string token || string.IsNullOrWhiteSpace(token))
            return;

        var parts = GalleryFilterText
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var existingIndex = parts.FindIndex(part => part.Equals(token, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
            parts.RemoveAt(existingIndex);
        else
            parts.Add(token);

        GalleryFilterText = string.Join(' ', parts);
    }

    private void InvalidateGallerySmartFilterIndex()
    {
        _gallerySmartFilterGeneration++;
        _gallerySmartFilterSignature = "";
        _gallerySmartFilterPendingSignature = null;
        _gallerySmartFilterIndex = [];
        IsGallerySmartFilterIndexing = false;
        if (IsGalleryOpen || HasGalleryFilter)
            RefreshGalleryItems();
        Raise(nameof(GalleryStatusText));
        Raise(nameof(GalleryFilterSummaryText));
    }

    private void RaiseFolderPreviewState()
    {
        if (IsGalleryOpen || HasGalleryFilter)
            RefreshGalleryItems();
        Raise(nameof(CurrentFolderPreviewItem));
        Raise(nameof(CanToggleFilmstrip));
        Raise(nameof(ShowFilmstrip));
        Raise(nameof(ShowSideFolderPreview));
        Raise(nameof(CanToggleGallery));
        Raise(nameof(ShowGallery));
        Raise(nameof(HasGalleryFilter));
        Raise(nameof(ShowGalleryFilterEmpty));
        Raise(nameof(GalleryStatusText));
        Raise(nameof(GalleryToggleTooltip));
        Raise(nameof(FilmstripToggleTooltip));
        Raise(nameof(CurrentSortMode));
        Raise(nameof(FolderSortLabel));
        Raise(nameof(FolderSortTooltip));
        Raise(nameof(CanRefreshFolder));
        RaiseThumbnailFailureState();
        CommandManager.InvalidateRequerySuggested();
    }

    // A thumbnail failing (or coming back) changes the count and the status line, never the tiles,
    // so the gallery isn't refreshed for it: that ran once per failed tile while the keyboard moved.
    private void RaiseThumbnailFailureState()
    {
        Raise(nameof(ThumbnailFailureCount));
        Raise(nameof(HasThumbnailFailures));
        Raise(nameof(ThumbnailFailureStatusText));
        SyncFolderPreviewSecondaryStatus();
    }

    // V140-362: the photos the filter let through, before closed stacks fold into one tile each. The
    // status counts these and the contact sheet, print layout and slideshow export take them.
    private string[] _galleryFilteredPaths = [];

    private void RefreshGalleryItems()
    {
        var previousSelectedPath = SelectedGalleryItem?.Path;
        var filter = GalleryFilterText.Trim();

        IReadOnlyList<FolderPreviewItem> visible;
        if (string.IsNullOrEmpty(filter))
        {
            visible = FolderPreviewItems.ToList();
            SetGallerySmartFilterSummary("");
        }
        else if (!EnsureGallerySmartFilterIndex())
        {
            visible = FolderPreviewItems.ToList();
            SetGallerySmartFilterSummary("");
        }
        else
        {
            var result = AssetSmartFilterService.Filter(_gallerySmartFilterIndex, filter);
            var visiblePaths = result.Items
                .Select(item => item.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            visible = FolderPreviewItems
                .Where(item => visiblePaths.Contains(item.Path))
                .ToList();
            SetGallerySmartFilterSummary(result.Summary);
        }

        _galleryFilteredPaths = visible.Select(item => item.Path).ToArray();
        ApplyGalleryItems(ApplyGalleryStacks(visible));

        var selected =
            GalleryItems.FirstOrDefault(item => string.Equals(item.Path, previousSelectedPath, StringComparison.OrdinalIgnoreCase)) ??
            StackTileFor(previousSelectedPath) ??
            GalleryItems.FirstOrDefault(item => item.IsCurrent) ??
            StackTileFor(CurrentFolderPreviewItem?.Path) ??
            GalleryItems.FirstOrDefault();

        if (!ReferenceEquals(SelectedGalleryItem, selected))
            SelectedGalleryItem = selected;
    }

    private bool EnsureGallerySmartFilterIndex()
    {
        var paths = FolderPreviewItems.Select(item => item.Path).ToArray();
        var signature = string.Join('\u001f', paths);
        if (signature.Equals(_gallerySmartFilterSignature, StringComparison.Ordinal))
            return true;

        if (string.Equals(_gallerySmartFilterPendingSignature, signature, StringComparison.Ordinal))
            return false;

        var generation = ++_gallerySmartFilterGeneration;
        _gallerySmartFilterPendingSignature = signature;
        IsGallerySmartFilterIndexing = true;
        _ = BuildGallerySmartFilterIndexAsync(paths, signature, generation);
        return false;
    }

    private async Task BuildGallerySmartFilterIndexAsync(string[] paths, string signature, int generation)
    {
        IReadOnlyList<AssetSmartFilterItem> index = [];
        Exception? failure = null;

        try
        {
            index = await Task.Run(() => AssetSmartFilterService.BuildIndex(paths)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            failure = ex;
        }

        if (_isDisposed)
            return;

        try
        {
            await _uiDispatcher.InvokeAsync(
                () =>
                {
                    if (_isDisposed || generation != _gallerySmartFilterGeneration)
                        return;

                    if (failure is not null)
                        _log.LogWarning(failure, "Could not build gallery smart-filter index.");

                    _gallerySmartFilterIndex = failure is null ? index : [];
                    _gallerySmartFilterSignature = signature;
                    _gallerySmartFilterPendingSignature = null;
                    IsGallerySmartFilterIndexing = false;
                    RefreshGalleryItems();
                },
                DispatcherPriority.Background);
        }
        catch (TaskCanceledException)
        {
        }
        catch (InvalidOperationException) when (_isDisposed)
        {
        }
    }

    private void ApplyGalleryItems(IReadOnlyList<FolderPreviewItem> visible)
        => PathListReconciler.Apply(GalleryItems, visible, item => item.Path);

    // -------------------- Gallery stacks (V140-269) --------------------

    private readonly GalleryStackState _galleryStacks;
    private int _galleryStackListVersion = -1;
    // The photos the stacks were worked out for, and those of the build under way (V140-343): a
    // re-sort or a refresh with the same photos needs no new build.
    private HashSet<string>? _galleryStackPaths;
    private HashSet<string>? _galleryStackPendingPaths;
    private int _galleryStackBuild;
    private bool _galleryStacksFolding;
    private CancellationTokenSource? _galleryStackCts;
    private bool? _stackGalleryBursts;

    public ICommand ToggleGalleryStackCommand { get; }
    public ICommand UseAsStackCoverCommand { get; }

    /// <summary>Works out the near-duplicate stacks of a folder's photos on a worker; tests swap it.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, IReadOnlyList<NearDuplicateStack>> GalleryStackBuilder { get; set; }
        = new GalleryStackService().Build;

    /// <summary>The gallery folds each burst of near-identical photos into one tile with a count.</summary>
    public bool StackGalleryBursts
    {
        get => _stackGalleryBursts ??= _settings.GetBool(Keys.GalleryStackBursts, true);
        internal set
        {
            if (_stackGalleryBursts == value) return;
            _stackGalleryBursts = value;
            Raise(nameof(StackGalleryBursts));
            if (!value)
            {
                _galleryStackCts?.Cancel();
                _galleryStackCts = null;
                _galleryStacks.Clear();
                _galleryStackListVersion = -1;
                _galleryStackPaths = null;
                _galleryStackPendingPaths = null;
                _galleryStackBuild++;
            }

            if (IsGalleryOpen || HasGalleryFilter)
                RefreshGalleryItems();
        }
    }

    private IReadOnlyList<FolderPreviewItem> ApplyGalleryStacks(IReadOnlyList<FolderPreviewItem> visible)
    {
        _galleryStacksFolding = StackGalleryBursts && EnsureGalleryStacks();
        if (!_galleryStacksFolding)
        {
            _galleryStacks.Reset(FolderPreviewItems);
            return visible;
        }

        return _galleryStacks.Apply(FolderPreviewItems, visible);
    }

    // True when there are stacks to fold. When the folder's photos changed, the stacks are worked
    // out again on a worker, and meanwhile the old ones fold what is still there (V140-343), so a
    // rename or a new file doesn't open every stack and move the scroll position.
    private bool EnsureGalleryStacks()
    {
        var version = _folderPreview.ListVersion;
        if (version == _galleryStackListVersion)
            return !_galleryStacks.IsEmpty;

        var paths = FolderPreviewItems.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_galleryStackPaths is not null && _galleryStackPaths.SetEquals(paths))
        {
            if (_galleryStackPendingPaths is not null)
            {
                _galleryStackCts?.Cancel();
                _galleryStackCts = null;
                _galleryStackPendingPaths = null;
                _galleryStackBuild++;
            }

            _galleryStackListVersion = version;
            return !_galleryStacks.IsEmpty;
        }

        if (_galleryStackPendingPaths is null || !_galleryStackPendingPaths.SetEquals(paths))
        {
            _galleryStackCts?.Cancel();
            var cts = new CancellationTokenSource();
            _galleryStackCts = cts;
            _galleryStackPendingPaths = paths;
            _ = BuildGalleryStacksAsync(paths.ToArray(), paths, ++_galleryStackBuild, cts.Token);
        }

        // What is folded now no longer matches a finished build, so only that build marks the stacks as fitting.
        _galleryStackPaths = null;
        _galleryStacks.KeepOnly(paths);
        return !_galleryStacks.IsEmpty;
    }

    private async Task BuildGalleryStacksAsync(string[] paths, HashSet<string> pathSet, int build, CancellationToken token)
    {
        IReadOnlyList<NearDuplicateStack> stacks;
        try
        {
            var builder = GalleryStackBuilder;
            stacks = await Task.Run(() => builder(paths, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
        {
            _log.LogWarning(ex, "Could not stack the gallery's bursts.");
            stacks = [];
        }

        if (_isDisposed || token.IsCancellationRequested)
            return;

        try
        {
            await _uiDispatcher.InvokeAsync(
                () =>
                {
                    if (_isDisposed || token.IsCancellationRequested || build != _galleryStackBuild)
                        return;

                    _galleryStacks.Use(stacks);
                    _galleryStackPaths = pathSet;
                    _galleryStackPendingPaths = null;
                    _galleryStackListVersion = -1;
                    if (IsGalleryOpen || HasGalleryFilter)
                        RefreshGalleryItems();
                },
                DispatcherPriority.Background);
        }
        catch (TaskCanceledException)
        {
        }
        catch (InvalidOperationException) when (_isDisposed)
        {
        }
    }

    /// <summary>The tile that shows a photo's closed stack, which is the photo itself when it is the one shown.</summary>
    private FolderPreviewItem? StackTileFor(string? path)
    {
        if (path is null || !_galleryStacksFolding ||
            !_galleryStacks.TryGet(path, out var stack) || _galleryStacks.IsExpanded(stack))
            return null;

        return GalleryItems.FirstOrDefault(tile => stack.Members.Contains(tile.Path));
    }

    private void ToggleGalleryStack(FolderPreviewItem? item)
    {
        if (item is null || !_galleryStacks.TryGet(item.Path, out var stack))
            return;

        _galleryStacks.Toggle(stack);
        RefreshGalleryItems();
        SelectedGalleryItem = GalleryItems.FirstOrDefault(tile => ReferenceEquals(tile, item)) ?? StackTileFor(item.Path) ?? SelectedGalleryItem;
    }

    private void UseAsStackCover(FolderPreviewItem? item)
    {
        if (item is null || !_galleryStacks.TryGet(item.Path, out var stack))
            return;

        var previous = _galleryStacks.CoverOf(stack);
        if (string.Equals(previous, item.Path, StringComparison.OrdinalIgnoreCase))
            return;

        _galleryStacks.SetCover(stack, item.Path);
        RefreshGalleryItems();
        ToastWithUndo(
            Strings.Format(nameof(Strings.MainToastStackCoverFormat), item.FileName),
            () =>
            {
                _galleryStacks.SetCover(stack, previous);
                RefreshGalleryItems();
                Toast(Strings.MainToastStackCoverUndone);
            });
    }

    private void SetGallerySmartFilterSummary(string summary)
    {
        if (_galleryFilterSummaryText.Equals(summary, StringComparison.Ordinal))
            return;

        _galleryFilterSummaryText = summary;
        Raise(nameof(GalleryFilterSummaryText));
        Raise(nameof(GalleryStatusText));
    }

    private void SyncFolderPreviewSecondaryStatus()
    {
        if (_folderPreview.HasThumbnailFailures)
        {
            ShowSecondaryStatus(
                Strings.MainSecondaryThumbnailFailure,
                Strings.Format(nameof(Strings.MainThumbnailFailureHintFormat), _folderPreview.ThumbnailFailureStatusText),
                SecondaryStatusToneKind.Warning,
                "\uE783",
                SecondaryStatusSource.FolderPreview);
            return;
        }

        ClearSecondaryStatus(SecondaryStatusSource.FolderPreview);
    }

    // V140-361: a chosen stack cover keeps standing for its stack under the photo's new name. Each
    // move goes from its FromPath to its ToPath, an undo's included.
    private void CarryStackCovers(RenameService.UndoEntry entry)
    {
        var moves = (entry.Batch ?? [entry])
            .SelectMany(move => move.Paired is { } paired ? new[] { move, paired } : [move])
            .Select(move => (move.FromPath, move.ToPath));
        try
        {
            GalleryStackCovers.Rename(_settings, moves);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _log.LogWarning(ex, "Could not move the chosen stack covers to their new names");
        }
    }

    private void PushUndoEntry(RenameService.UndoEntry entry)
    {
        RecentRenames.Insert(0, entry);
        while (RecentRenames.Count > 10) RecentRenames.RemoveAt(RecentRenames.Count - 1);
    }

    private void UndoOne(RenameService.UndoEntry? entry)
    {
        if (entry is null) return;
        try
        {
            var result = _rename.Revert(entry);
            if (result is null)
            {
                Toast(Strings.MainRenameUndoFailed);
                RecentRenames.Remove(entry);
                return;
            }

            RecentRenames.Remove(entry);
            CarryStackCovers(result);

            if (result.Batch is { } batch)
            {
                FollowBatchRename(batch);
                Toast(Strings.Format(nameof(Strings.MainToastBatchRevertedFormat), batch.Count));
                return;
            }

            // If the reverted file is the currently open one, follow it.
            // The open file sits at the entry's post-rename path (FromPath of the reverted entry).
            // A RAW+JPEG pair is reverted together, and either of its files can be the open one.
            var (shown, companion) = result.Paired is { } pairedResult &&
                string.Equals(CurrentPath, pairedResult.FromPath, StringComparison.OrdinalIgnoreCase)
                    ? (pairedResult, result)
                    : (result, result.Paired);
            if (string.Equals(CurrentPath, shown.FromPath, StringComparison.OrdinalIgnoreCase))
            {
                _nav.UpdateCurrentPath(shown.FromPath, shown.ToPath, companion?.ToPath);
                CurrentPath = shown.ToPath;
                _externalEditReload.Arm(shown.ToPath);
                SyncRenameEditorFromDisk();
            }
            var revertedNames = result.Paired is null
                ? Path.GetFileName(result.ToPath)
                : Strings.Format(nameof(Strings.MainRawJpegPairNamesFormat), Path.GetFileName(result.ToPath), Path.GetFileName(result.Paired.ToPath));
            Toast(Strings.Format(nameof(Strings.MainToastRevertedToFormat), revertedNames));
        }
        catch (RenameService.RenameUndoRefusedException ex)
        {
            Toast(ex.Message);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Undo rename", Strings.MainToastUndoFailed);
        }
    }

    // -------------------- Toast --------------------

    public enum ToastToneKind { Info, Success, Warning, Error }

    private string? _toast;
    public string? ToastMessage { get => _toast; private set => Set(ref _toast, value); }

    private ToastToneKind _toastTone = ToastToneKind.Info;
    public ToastToneKind ToastTone { get => _toastTone; private set => Set(ref _toastTone, value); }

    private static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan UndoToastDuration = TimeSpan.FromSeconds(10);

    private Action? _toastUndo;
    public bool HasToastUndo => _toastUndo is not null;
    public ICommand ToastUndoCommand { get; }

    private Action? _toastAction;
    public bool HasToastAction => _toastAction is not null;
    public ICommand ToastActionCommand { get; }

    /// <summary>The label of the toast's second button, which does the same thing another way.</summary>
    public string? ToastActionText { get; private set => Set(ref field, value); }

    private void Toast(string message) => ToastWithUndo(message, null);

    private void ToastWithUndo(string message, Action? undo, string? actionText = null, Action? action = null)
    {
        ToastTone = InferToastTone(Strings.English(message));
        ToastMessage = message;
        _toastUndo = undo;
        _toastAction = actionText is null ? null : action;
        ToastActionText = _toastAction is null ? null : actionText;
        Raise(nameof(HasToastUndo));
        Raise(nameof(HasToastAction));
        _toastTimer.Stop();
        _toastTimer.Interval = undo is null && _toastAction is null ? ToastDuration : UndoToastDuration;
        _toastTimer.Start();
    }

    private void UndoFromToast()
    {
        var undo = _toastUndo;
        DismissToast();
        undo?.Invoke();
    }

    private void RunToastAction()
    {
        var action = _toastAction;
        DismissToast();
        action?.Invoke();
    }

    private void ReportOperationFailure(Exception exception, string operation, string userMessage)
    {
        _log.LogWarning(exception, "{Operation} failed", operation);
        Toast(userMessage);
    }

    private static ToastToneKind InferToastTone(string message)
    {
        var m = message.ToLowerInvariant();
        if (m.Contains("failed") ||
            m.Contains("could not") ||
            m.Contains("cannot") ||
            m.Contains("unreachable") ||
            m.Contains("no longer exists") ||
            m.Contains("busy"))
            return ToastToneKind.Error;

        if (m.Contains("no images") ||
            m.Contains("no text") ||
            m.Contains("no gps") ||
            m.Contains("unavailable") ||
            m.Contains("canceled") ||
            m.Contains("choose a different") ||
            m.Contains("unsupported") ||
            m.Contains("name taken") ||
            m.Contains("new version"))
            return ToastToneKind.Warning;

        if (m.Contains("copied") ||
            m.Contains("saved") ||
            m.Contains("renamed") ||
            m.Contains("reverted") ||
            m.Contains("sent") ||
            m.Contains("set as wallpaper") ||
            m.Contains("reloaded") ||
            m.Contains("refreshed") ||
            m.Contains("latest version"))
            return ToastToneKind.Success;

        return ToastToneKind.Info;
    }

    public void DismissToast()
    {
        _toastTimer.Stop();
        ToastMessage = null;
        _toastUndo = null;
        _toastAction = null;
        ToastActionText = null;
        Raise(nameof(HasToastUndo));
        Raise(nameof(HasToastAction));
    }

    /// <summary>View-facing toast helper so the code-behind doesn't have to reach through Set().</summary>
    public void ShowToast(string message) => Toast(message);

    private void OnCommandFaulted(object? sender, CommandFaultedEventArgs e)
    {
        _log.LogError(e.Exception, "Command failed: {Message}", e.Exception.Message);
        Toast(Strings.MainToastCommandFailed);
    }

    private void ShowSecondaryStatus(
        string title,
        string detail,
        SecondaryStatusToneKind tone = SecondaryStatusToneKind.Info,
        string icon = "\uE946",
        SecondaryStatusSource source = SecondaryStatusSource.UserFlow)
    {
        SecondaryStatusTitle = title;
        SecondaryStatusDetail = detail;
        SecondaryStatusTone = tone;
        SecondaryStatusIcon = icon;
        _secondaryStatusSource = source;
    }

    private void ClearSecondaryStatus(SecondaryStatusSource? source = null)
    {
        if (source is not null && _secondaryStatusSource != source.Value)
            return;

        SecondaryStatusTitle = "";
        SecondaryStatusDetail = "";
        SecondaryStatusTone = SecondaryStatusToneKind.Info;
        SecondaryStatusIcon = "\uE946";
        _secondaryStatusSource = SecondaryStatusSource.None;
    }

    private static string FormatExtensionForMessage(string extension)
        => string.IsNullOrWhiteSpace(extension) ? Strings.MainThisFile : extension;

    private static string DisplayFolderName(string folder)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return string.IsNullOrWhiteSpace(name) ? folder : name;
    }

    // -------------------- Commands --------------------

    public ICommand OpenCommand { get; }
    public ICommand BrowseFolderCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PrevCommand { get; }
    public ICommand FirstCommand { get; }
    public ICommand LastCommand { get; }
    public ICommand NextPageCommand { get; }
    public ICommand PrevPageCommand { get; }
    public ICommand FirstPageCommand { get; }
    public ICommand LastPageCommand { get; }
    public ICommand LeftBookPageTurnCommand { get; }
    public ICommand RightBookPageTurnCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand SwitchRawJpegPairCommand { get; }
    public ICommand RotateCwCommand { get; }
    public ICommand RotateCcwCommand { get; }
    public ICommand Rotate180Command { get; }
    public ICommand ApplyRotationToFileCommand { get; }
    public ICommand CancelWritebackCommand { get; }

    // Crop and rotate save on a worker thread. Until the new file replaces the old one, the
    // status chip offers Cancel.
    private CancellationTokenSource? _writebackCts;
    public bool CanCancelWriteback => _writebackCts is { IsCancellationRequested: false };

    private CancellationToken BeginWriteback()
    {
        _writebackCts?.Dispose();
        _writebackCts = new CancellationTokenSource();
        Raise(nameof(CanCancelWriteback));
        CommandManager.InvalidateRequerySuggested();
        return _writebackCts.Token;
    }

    private void EndWriteback()
    {
        if (_writebackCts is null) return;
        _writebackCts.Dispose();
        _writebackCts = null;
        Raise(nameof(CanCancelWriteback));
        CommandManager.InvalidateRequerySuggested();
    }

    private void CancelWriteback()
    {
        _writebackCts?.Cancel();
        Raise(nameof(CanCancelWriteback));
    }
    public ICommand ToggleInspectorCommand { get; }
    public ICommand ToggleSelectionModeCommand { get; }
    public ICommand CopySelectionCommand { get; }
    public ICommand ClearSelectionCommand { get; }
    public ICommand SelectWholePictureCommand { get; }
    public ICommand CropWholePictureCommand { get; }
    public ICommand ResetStraightenCommand { get; }
    public ICommand MeasureByClicksCommand { get; }
    public ICommand CancelSelectionCommand { get; }
    public ICommand ToggleCropModeCommand { get; }
    public ICommand ApplyCropCommand { get; }
    public ICommand CancelCropCommand { get; }
    public ICommand SetCropAspectPresetCommand { get; }
    public ICommand OpenResizeDialogCommand { get; }
    public ICommand OpenAdjustmentsCommand { get; }
    public ICommand OpenEffectsCommand { get; }
    public ICommand OpenFilterPluginsCommand { get; }
    public ICommand OpenGmicFiltersCommand { get; }
    public ICommand StitchPanoramaCommand { get; }
    public ICommand MergeExposuresCommand { get; }
    public ICommand AutoEnhanceCommand { get; }
    public ICommand OpenAnnotationsCommand { get; }
    public ICommand OpenPerspectiveCommand { get; }
    public ICommand ToggleExposureBrushModeCommand { get; }
    public ICommand ApplyExposureBrushCommand { get; }
    public ICommand CancelExposureBrushCommand { get; }
    public ICommand ClearExposureBrushCommand { get; }
    public ICommand SetExposureBrushModeCommand { get; }
    public ICommand ToggleRedEyeModeCommand { get; }
    public ICommand ApplyRedEyeCorrectionCommand { get; }
    public ICommand CancelRedEyeCorrectionCommand { get; }
    public ICommand ClearRedEyeCorrectionCommand { get; }
    public ICommand ToggleRetouchModeCommand { get; }
    public ICommand ApplyRetouchCommand { get; }
    public ICommand CancelRetouchCommand { get; }
    public ICommand ClearRetouchCommand { get; }
    public ICommand SetRetouchModeCommand { get; }
    public ICommand ClearRetouchSourceCommand { get; }
    public ICommand CopyInspectorHexCommand { get; }
    public ICommand CopyInspectorRgbCommand { get; }
    public ICommand CopyInspectorHsvCommand { get; }
    public ICommand CopyInspectorSummaryCommand { get; }
    public ICommand ClearInspectorSelectionCommand { get; }
    public ICommand ToggleAnimationPlaybackCommand { get; }
    public ICommand PreviousAnimationFrameCommand { get; }
    public ICommand NextAnimationFrameCommand { get; }
    public ICommand FirstAnimationFrameCommand { get; }
    public ICommand LastAnimationFrameCommand { get; }
    public ICommand SetAnimationFrameCommand { get; }
    public ICommand CopyAnimationFrameCommand { get; }
    public ICommand ExportAnimationFrameCommand { get; }
    public ICommand FlipHorizontalCommand { get; }
    public ICommand FlipVerticalCommand { get; }
    public ICommand RevealCommand { get; }
    public ICommand CopyPathCommand { get; }
    public ICommand CopyGenerationFactCommand { get; }
    public ICommand CopyPhotoLocationCommand { get; }
    public ICommand OpenPhotoLocationMapCommand { get; }
    public ICommand CopyImageCommand { get; }
    public ICommand CopyImageAndPathCommand { get; }
    public ICommand CopyToFolderCommand { get; }
    public ICommand MoveToFolderCommand { get; }
    public ICommand SetAsWallpaperCommand { get; }

    /// <summary>Takes a <see cref="WallpaperMonitor"/>; the menu lists them when there's more than one.</summary>
    public ICommand SetWallpaperOnMonitorCommand { get; }

    internal Func<string, WallpaperMonitor, BitmapSource?, WallpaperSetResult> SetWallpaperOnMonitor { get; init; } = WallpaperService.SetOnMonitor;
    public ICommand ReloadCommand { get; }
    public ICommand PrintCommand { get; }
    public ICommand PrintDefaultCommand { get; }
    public ICommand SendToEmailCommand { get; }
    public ICommand RunExportActionCommand { get; }

    /// <summary>The export actions turned on in Settings, for the Output menu.</summary>
    public ObservableCollection<PluginMenuItem> ExportActions { get; } = new();
    public ICommand SaveAsCopyCommand { get; }
    public ICommand OpenExportWorkbenchCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand OpenLatestUpdateCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CommitRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }
    public ICommand UnlockExtensionCommand { get; }
    public ICommand UndoRenameCommand { get; }
    public ICommand AboutCommand { get; }
    public ICommand StartCompareCommand { get; }
    public ICommand CompareWithCommand { get; }
    public ICommand MeasureDifferenceCommand { get; }
    public ICommand ExitCompareCommand { get; }
    public ICommand SwapCompareCommand { get; }
    public ICommand ToggleCompareOverlayCommand { get; }
    public ICommand IncreaseCompareOpacityCommand { get; }
    public ICommand DecreaseCompareOpacityCommand { get; }
    public ICommand ToggleOverlayModeCommand { get; }
    public ICommand ExitOverlayModeCommand { get; }
    public ICommand OpenReferenceBoardCommand { get; }
    public ICommand OpenLightTableCommand { get; }

    public bool CanOpenLightTable => HasImage && _nav.Count >= LightTableSet.MinimumTiles && _nav.CurrentIndex >= 0 && !IsPeekMode;

    public ICommand SetRatingCommand { get; }
    public ICommand SetColorLabelCommand { get; }
    public ICommand TogglePickCommand { get; }
    public ICommand ToggleRejectCommand { get; }

    public bool CanSetPhotoFlags => HasImage && !IsPeekMode && !string.IsNullOrWhiteSpace(CurrentPath) && !SupportedImageFormats.IsArchive(CurrentPath);

    /// <summary>Writes ratings, labels, picks and rejects to the shared XMP sidecar; tests swap it.</summary>
    internal PhotoFlagService PhotoFlagWriter { get; set; } = new();

    public ICommand ClearContentKindCommand { get; }

    private Lazy<CatalogService?> _contentKindCatalog = new(OpenExistingCatalogForContentKind);
    private string? _contentKindLookupPath;
    private string? _contentKindLookup;

    /// <summary>V40-41: the catalog that holds the screenshot, receipt and document guesses. Never creates one; tests swap it.</summary>
    internal Func<CatalogService?> ContentKindCatalog
    {
        set
        {
            _contentKindCatalog = new Lazy<CatalogService?>(value);
            _contentKindLookupPath = null;
        }
    }

    /// <summary>The catalog's screenshot, receipt or document guess for the open file, or null.</summary>
    internal string? CurrentContentKind
    {
        get
        {
            var path = CanSetPhotoFlags ? CurrentPath : null;
            if (!string.Equals(path, _contentKindLookupPath, StringComparison.OrdinalIgnoreCase))
            {
                // Cached per file: command requeries run on every input event.
                _contentKindLookupPath = path;
                _contentKindLookup = path is null ? null : _contentKindCatalog.Value?.GetContentKind(path);
            }

            return _contentKindLookup;
        }
    }

    public bool CanClearContentKind => CurrentContentKind is not null;

    private static CatalogService? OpenExistingCatalogForContentKind()
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path) ? new CatalogService(path) : null;
    }

    private void ClearContentKind()
    {
        var path = CurrentPath;
        if (CurrentContentKind is not { } kind || path is null)
            return;

        if (_contentKindCatalog.Value?.ClearContentKind(path) != true)
        {
            Toast(Strings.MainToastSaveFailed);
            return;
        }

        _contentKindLookupPath = null;
        Toast(Strings.Format(nameof(Strings.MainToastContentKindClearedFormat), ContentKinds.Label(kind)));
    }
    public ICommand OpenDuplicateCleanupCommand { get; }
    public ICommand OpenFileHealthScanCommand { get; }
    public ICommand OpenRecoveryCenterCommand { get; }
    public ICommand OpenModelManagerCommand { get; }
    public ICommand OpenFaceReviewCommand { get; }
    public ICommand OpenSemanticSearchCommand { get; }
    public ICommand FindSimilarPhotosCommand { get; }
    public ICommand OpenSmartCollectionsCommand { get; }
    public ICommand OpenPhotoMapCommand { get; }
    public ICommand OpenRenamePatternCommand { get; }
    public ICommand OpenGpxMatchCommand { get; }
    public ICommand OpenShiftCaptureTimeCommand { get; }
    public ICommand OpenScanCommand { get; }

    /// <summary>The photos picked in the gallery, set by the window that owns the gallery.</summary>
    public Func<IReadOnlyList<string>>? SelectedGalleryPaths { get; set; }
    public ICommand OpenTagGraphCommand { get; }
    public ICommand OpenImportInboxCommand { get; }
    public ICommand OpenMacroActionsCommand { get; }
    public ICommand OpenBatchProcessorCommand { get; }
    public ICommand OpenContactSheetCommand { get; }
    public ICommand OpenPrintLayoutCommand { get; }
    public ICommand ExportSlideshowPlayerCommand { get; }

    public bool CanOpenContactSheet => HasImage && !IsPeekMode;
    public ICommand OpenEditStackCommand { get; }
    public ICommand OpenRecentFolderCommand { get; }
    public ICommand OpenRecentArchiveCommand { get; }
    public ICommand OpenPreviewItemCommand { get; }
    public ICommand RevealPreviewItemCommand { get; }
    public ICommand CopyPreviewPathCommand { get; }
    public ICommand EnsurePreviewThumbnailCommand { get; }
    public ICommand SetFolderSortCommand { get; }
    public ICommand ToggleGalleryCommand { get; }
    public ICommand CloseGalleryCommand { get; }
    public ICommand OpenSelectedGalleryItemCommand { get; }
    public ICommand ApplyGallerySmartFilterCommand { get; }
    public ICommand ClearGalleryFilterCommand { get; }
    public ICommand ToggleFilmstripCommand { get; }
    public ICommand ToggleMetadataHudCommand { get; }
    public ICommand ToggleZoomLockCommand { get; }
    public ICommand ToggleLoupeCommand { get; }
    public ICommand ToggleTransparencyGridCommand { get; }
    public ICommand ToggleInvertColorsCommand { get; }
    public ICommand ToggleSoftProofCommand { get; }
    public ICommand ToggleFocusPeakingCommand { get; }
    public ICommand ToggleExposureClippingCommand { get; }
    public ICommand PasteFromClipboardCommand { get; }
    public ICommand OpenInDefaultAppCommand { get; }

    /// <summary>Takes an <see cref="ExternalProgram"/>: opens the gallery selection, or the current photo, in it.</summary>
    public ICommand OpenWithProgramCommand { get; }
    public ICommand AddOpenWithProgramCommand { get; }
    public ICommand RemoveOpenWithProgramCommand { get; }

    /// <summary>The programs the Open with menu lists, newest first.</summary>
    public IReadOnlyList<ExternalProgram> OpenWithPrograms => ExternalProgramService.Load(_settings);

    internal Func<System.Diagnostics.ProcessStartInfo, bool> StartProgram { get; init; } = StartProgramDefault;

    /// <summary>V140-186: opens Windows' share sheet with the gallery's picked photos, or the photo on screen.</summary>
    public ICommand ShareCommand { get; }

    /// <summary>False where Windows has no share sheet; the Share entry is hidden then.</summary>
    public bool CanShare => ShareSheetService.IsAvailable;

    internal Func<IReadOnlyList<string>, Task<SharePreparation>>? ShowShareSheet { get; init; }
    internal Func<string?> PickProgram { get; init; } = PickProgramWithDialog;
    public ICommand StripLocationCommand { get; }
    public ICommand StripDeviceInfoCommand { get; }
    public ICommand StripTimestampsCommand { get; }
    public ICommand StripSoftwareCommand { get; }
    public ICommand StripAllMetadataCommand { get; }
    public ICommand ExtractMotionVideoCommand { get; }
    public ICommand PlayMotionVideoCommand { get; }
    public ICommand StopMotionVideoCommand { get; }
    public ICommand SettingsCommand { get; }
    public ICommand ExtractTextCommand { get; }

    // -------------------- OCR --------------------

    public bool IsOcrMode
    {
        get => _ocrWorkflow.IsOcrMode;
        set => _ocrWorkflow.IsOcrMode = value;
    }

    public bool IsOcrBusy => _ocrWorkflow.IsOcrBusy;

    public bool ShowOcrStatusPanel => _ocrWorkflow.ShowOcrStatusPanel;

    public string OcrModeTooltip => _ocrWorkflow.OcrModeTooltip;

    public string OcrStatusTitle => _ocrWorkflow.OcrStatusTitle;

    public string OcrStatusDetail => _ocrWorkflow.OcrStatusDetail;

    public string OcrRegionCountText => _ocrWorkflow.OcrRegionCountText;

    public ObservableCollection<OcrTextLine>? OcrOverlayLines
    {
        get => _ocrWorkflow.OcrOverlayLines;
        set => _ocrWorkflow.OcrOverlayLines = value;
    }

    // -------------------- Navigation --------------------

    /// <summary>Opens a file and decodes it before returning. The window's own opens use <see cref="BeginOpenFile"/>.</summary>
    public void OpenFile(string path)
    {
        if (!TryPrepareOpenFile(path, out var resumedArchivePage))
            return;

        var loaded = LoadCurrent();
        CompletePreparedOpenFile(path, resumedArchivePage, loaded);
    }

    /// <summary>
    /// Opens a file the way the arrow keys move: the decode runs in the background, so a filmstrip
    /// click, a drop, a paste or a hand-off from Explorer returns at once and the loading state
    /// shows. Async void on purpose: a failure reaches the dispatcher as the blocking open's did.
    /// </summary>
    public async void BeginOpenFile(string path) => await OpenFileAsync(path);

    public void OpenFileList(IReadOnlyList<string> paths)
        => _ = OpenFileListAsync(paths);

    public Task OpenFileListAsync(IReadOnlyList<string> paths)
        => OpenFileListAsync(paths, showOperationStatus: true);

    private async Task OpenFileListAsync(IReadOnlyList<string> paths, bool showOperationStatus, bool alreadyChecked = false)
    {
        if (paths is null || paths.Count == 0) return;

        FlushPendingRename();
        // One check per file, which on a share is a round trip each, so not on the UI thread. A
        // list a background walk just found skips it.
        var resolved = alreadyChecked
            ? paths
            : await Task.Run(() => DirectoryNavigator.ResolveExplicitList(paths));
        if (!_nav.OpenCheckedList(resolved))
        {
            ShowToast(Strings.MainToastCouldNotOpenProvidedFiles);
            return;
        }

        _preload.Reset();
        ResetPageState();
        var path = _nav.CurrentPath ?? paths[0];
        bool loaded;
        if (showOperationStatus && !IsOperationBusy)
        {
            BeginOperationStatus(Strings.MainOpOpeningFile, BuildDecodeOperationDetail(path));
            try
            {
                await YieldForOperationStatusAsync();
                loaded = await LoadCurrentAsync();
            }
            finally
            {
                EndOperationStatus();
            }
        }
        else
        {
            loaded = await LoadCurrentAsync();
        }

        CompletePreparedOpenFile(path, 0, loaded);
    }

    private async Task OpenFileAsync(string path)
    {
        if (!TryPrepareOpenFile(path, out var resumedArchivePage))
            return;

        var loaded = await LoadCurrentAsync();
        CompletePreparedOpenFile(path, resumedArchivePage, loaded);
    }

    private bool TryPrepareOpenFile(string path, out int resumedArchivePage)
    {
        resumedArchivePage = 0;
        FlushPendingRename();
        if (!SupportedImageFormats.IsArchive(path))
            _currentArchivePassword = null;

        if (!SupportedImageFormats.IsSupported(path))
        {
            // V20-37 / item 86: human-readable suggestion when a recognized non-image type is
            // dropped (video, document, etc.) so the user understands why nothing happened.
            var ext = Path.GetExtension(path);
            var suggestion = SupportedImageFormats.SuggestionForUnsupported(ext);
            ShowSecondaryStatus(
                Strings.MainSecondaryFileTypeNotSupported,
                suggestion is null
                    ? Strings.Format(nameof(Strings.MainSecondaryUnsupportedDetailFormat), FormatExtensionForMessage(ext))
                    : suggestion,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            Toast(suggestion is null
                ? Strings.Format(nameof(Strings.MainToastUnsupportedFileTypeFormat), ext)
                : Strings.Format(nameof(Strings.MainToastUnsupportedWithSuggestionFormat), ext, suggestion));
            return false;
        }

        var previousFolder = _nav.Folder;
        if (!_nav.Open(path))
        {
            ShowSecondaryStatus(
                File.Exists(path) ? Strings.MainSecondaryCouldNotOpen : Strings.MainSecondaryFileGone,
                File.Exists(path)
                    ? Strings.Format(nameof(Strings.MainSecondaryCouldNotOpenDetailFormat), Path.GetFileName(path))
                    : Strings.MainSecondaryFileGoneDetail,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            Toast(File.Exists(path)
                ? Strings.Format(nameof(Strings.MainToastCouldNotOpenFormat), Path.GetFileName(path))
                : Strings.MainSecondaryFileGone);
            return false;
        }

        if (!string.Equals(previousFolder, _nav.Folder, StringComparison.OrdinalIgnoreCase))
            _preload.Reset();

        ResetPageState();
        resumedArchivePage = ArchiveReadPositionService.GetLastPageIndex(_settings, path);
        if (resumedArchivePage > 0)
            PageIndex = resumedArchivePage;
        ClearSecondaryStatus();
        return true;
    }

    private void CompletePreparedOpenFile(string path, int resumedArchivePage, bool loaded)
    {
        if (loaded && resumedArchivePage > 0 && PageIndex > 0 && HasMultiplePages)
            Toast(Strings.Format(nameof(Strings.MainToastContinuedAtFormat), PageLabel.ToLowerInvariant(), PageIndex + 1));
        _externalEditReload.Arm(path);

        // V20-02: persist containing folder to recent-folders MRU. Silent on any failure —
        // recent-folders is a convenience, not critical.
        var folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder))
        {
            _settings.TouchRecentFolder(folder);
            // V20-02 UI consumer: keep the side-panel "Recent folders" list current within the
            // session — TouchRecentFolder reorders the underlying table, this re-pulls the
            // top-N for the UI binding.
            RefreshRecentFolders();
        }
    }

    private async Task OpenFileWithOperationStatusAsync(string path, string title)
    {
        if (IsOperationBusy) return;

        BeginOperationStatus(title, BuildDecodeOperationDetail(path));
        try
        {
            await YieldForOperationStatusAsync();
            await OpenFileAsync(path);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    private async Task LoadCurrentWithOperationStatusAsync(string title, string detail)
    {
        if (IsOperationBusy) return;

        var load = new CancellationTokenSource();
        _replaceableLoad = load;
        BeginOperationStatus(title, detail);
        try
        {
            await YieldForOperationStatusAsync();
            // V140-263: next or previous pressed during the decode moves on and cancels this
            // load, which then starts again for the picture the press landed on.
            while (true)
            {
                await LoadCurrentAsync(superseded: load.Token);
                if (!load.IsCancellationRequested)
                    break;
                load = new CancellationTokenSource();
                _replaceableLoad = load;
            }
        }
        finally
        {
            _replaceableLoad = null;
            EndOperationStatus();
        }
    }

    private static string BuildDecodeOperationDetail(string path)
    {
        var fileName = Path.GetFileName(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pdf" or ".ps" or ".eps" or ".ai" => Strings.Format(nameof(Strings.MainOpDetailRenderingDocumentFormat), fileName),
            ".tif" or ".tiff" => Strings.Format(nameof(Strings.MainOpDetailLoadingPagesFormat), fileName),
            ".zip" or ".cbz" => Strings.Format(nameof(Strings.MainOpDetailOpeningArchiveFormat), fileName),
            _ => Strings.Format(nameof(Strings.MainOpDetailDecodingFormat), fileName)
        };
    }

    // V20-02 UI consumer: open the first supported image in <folder>. Click handler for the
    // "Recent folders" list. The folder is asked for on a worker thread, because a share that is
    // asleep can take seconds to say whether it's there.
    private async Task OpenRecentFolderAsync(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;

        var (state, first) = await Task.Run(() => ProbeRecentFolder(folder));
        switch (state)
        {
            case RecentFolderState.Gone:
                ShowSecondaryStatus(
                    Strings.MainSecondaryRecentFolderRemoved,
                    Strings.MainSecondaryRecentFolderRemovedDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE8B7");
                Toast(Strings.MainToastFolderNoLongerExists);
                _settings.RemoveRecentFolder(folder);
                _recentFolderAnswers.Remove(folder);
                RefreshRecentFolders();
                return;
            case RecentFolderState.Unreachable:
                MarkRecentFolder(folder, available: false);
                ShowFolderUnreachable();
                return;
            case RecentFolderState.Empty:
                ShowSecondaryStatus(
                    Strings.MainSecondaryNoSupportedImages,
                    Strings.Format(nameof(Strings.MainSecondaryNoImagesInFolderFormat), DisplayFolderName(folder)),
                    SecondaryStatusToneKind.Info,
                    "\uE8B7");
                Toast(Strings.Format(nameof(Strings.MainToastNoImagesInFormat), Path.GetFileName(folder)));
                return;
        }

        try
        {
            await OpenFileAsync(first!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            ShowFolderUnreachable();
        }
    }

    private void ShowFolderUnreachable()
    {
        ShowSecondaryStatus(
            Strings.MainSecondaryFolderUnreachable,
            Strings.MainSecondaryFolderUnreachableDetail,
            SecondaryStatusToneKind.Warning,
            "\uE783");
        Toast(Strings.MainToastFolderUnreachable);
    }

    private enum RecentFolderState { Ready, Empty, Gone, Unreachable }

    private (RecentFolderState State, string? First) ProbeRecentFolder(string folder)
    {
        try
        {
            if (!_folderExists(folder))
            {
                // Gone only when the drive or share it was on still answers. A share that is
                // switched off, or a drive that isn't plugged in, keeps its place in the list.
                var root = Path.GetPathRoot(folder);
                return !string.IsNullOrEmpty(root) && _folderExists(root)
                    ? (RecentFolderState.Gone, null)
                    : (RecentFolderState.Unreachable, null);
            }

            var first = DirectoryNavigator.FirstSupportedImageInFolder(folder);
            return first is null ? (RecentFolderState.Empty, null) : (RecentFolderState.Ready, first);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return (RecentFolderState.Unreachable, null);
        }
    }

    private async Task OpenRecentArchiveAsync(ArchiveReadPositionService.ArchiveReadHistoryItem? archive)
    {
        if (archive is null) return;

        if (!File.Exists(archive.Path))
        {
            ShowSecondaryStatus(
                Strings.MainSecondaryArchiveGone,
                Strings.MainSecondaryArchiveGoneDetail,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            Toast(Strings.MainToastArchiveNoLongerExists);
            RefreshArchiveReadHistory();
            return;
        }

        await OpenFileWithOperationStatusAsync(archive.Path, Strings.MainOpOpeningArchive);
    }

    private void PasteFromClipboard()
    {
        var result = _clipboardImport.Import();
        if (result.Path is not null)
            BeginOpenFile(result.Path);
        else
            ShowClipboardImportStatus(result);

        if (result.Exception is { } exception)
        {
            _log.LogWarning(exception, "Clipboard import failed");
            Toast(Strings.MainSecondaryClipboardSaveFailed);
        }
        else if (!string.IsNullOrWhiteSpace(result.Message))
        {
            Toast(result.Message);
        }
    }

    private void ShowClipboardImportStatus(ClipboardImportResult result)
    {
        switch (result.Status)
        {
            case ClipboardImportStatus.NoSupportedFile:
                ShowSecondaryStatus(
                    Strings.MainSecondaryClipboardNotSupported,
                    Strings.MainSecondaryClipboardNotSupportedDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE783");
                break;
            case ClipboardImportStatus.NothingImageLike:
                ShowSecondaryStatus(
                    Strings.MainSecondaryClipboardNoImage,
                    Strings.MainSecondaryClipboardNoImageDetail,
                    SecondaryStatusToneKind.Info,
                    "\uE946");
                break;
            case ClipboardImportStatus.ImageUnavailable:
                ShowSecondaryStatus(
                    Strings.MainSecondaryClipboardUnreadable,
                    Strings.MainSecondaryClipboardUnreadableDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE783");
                break;
            case ClipboardImportStatus.StorageUnavailable:
            case ClipboardImportStatus.SaveFailed:
                ShowSecondaryStatus(
                    Strings.MainSecondaryClipboardSaveFailed,
                    Strings.MainSecondaryClipboardSaveFailedDetail,
                    SecondaryStatusToneKind.Error,
                    "\uE783");
                break;
            default:
                ClearSecondaryStatus();
                break;
        }
    }

    private void OpenInDefaultApp()
    {
        if (CurrentPath is null) return;
        try
        {
            ShellIntegration.OpenShellTarget(CurrentPath);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Open in default app", Strings.MainToastOpenDefaultFailed);
        }
    }

    // The gallery's picked photos when it's open with some picked, else the photo on screen.
    private IReadOnlyList<string> PickedOrCurrentPhotos()
    {
        var picked = IsGalleryOpen ? SelectedGalleryPaths?.Invoke() ?? [] : [];
        if (picked.Count > 0)
            return picked;
        return CurrentPath is null ? [] : [CurrentPath];
    }

    private void OpenWithProgram(ExternalProgram? program)
    {
        var photos = PickedOrCurrentPhotos();
        if (program is null || photos.Count == 0)
            return;

        if (!File.Exists(program.Path))
        {
            Toast(Strings.Format(nameof(Strings.MainToastOpenWithMissingFormat), program.Name));
            return;
        }

        try
        {
            if (!StartProgram(ExternalProgramService.BuildStartInfo(program, photos)))
            {
                Toast(Strings.Format(nameof(Strings.MainToastOpenWithFailedFormat), program.Name));
                return;
            }

            if (photos.Count > ExternalProgramService.MaxPhotos)
                Toast(Strings.Format(nameof(Strings.MainToastOpenWithTrimmedFormat), ExternalProgramService.MaxPhotos, program.Name));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ReportOperationFailure(ex, "Open with", Strings.Format(nameof(Strings.MainToastOpenWithFailedFormat), program.Name));
        }
    }

    private async Task ShareAsync()
    {
        var photos = PickedOrCurrentPhotos();
        if (photos.Count == 0)
            return;

        try
        {
            var prepared = ShowShareSheet is not null
                ? await ShowShareSheet(photos)
                : await ShareSheetService.ShowAsync(
                    TryGetApplicationMainWindow() ?? throw new InvalidOperationException(Strings.ShareWindowNotReady),
                    photos);
            if (prepared.LocationLeftOut)
                Toast(Strings.MainToastShareWithoutLocation);
        }
        catch (EmailLocationNotRemovedException ex)
        {
            Toast(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            ReportOperationFailure(ex, "Share", Strings.MainToastShareFailed);
        }
    }

    private void AddOpenWithProgram()
    {
        var path = PickProgram();
        if (string.IsNullOrWhiteSpace(path))
            return;

        var program = ExternalProgramService.Add(_settings, path);
        Raise(nameof(OpenWithPrograms));
        Toast(Strings.Format(nameof(Strings.MainToastOpenWithAddedFormat), program.Name));
        OpenWithProgram(program);
    }

    private void RemoveOpenWithProgram(ExternalProgram? program)
    {
        if (program is null)
            return;

        var index = ExternalProgramService.Load(_settings).ToList()
            .FindIndex(existing => existing.Path.Equals(program.Path, StringComparison.OrdinalIgnoreCase));
        ExternalProgramService.Remove(_settings, program.Path);
        Raise(nameof(OpenWithPrograms));
        // V140-285: Undo puts the program back in its place for as long as the toast shows.
        ToastWithUndo(Strings.Format(nameof(Strings.MainToastOpenWithRemovedFormat), program.Name), () =>
        {
            ExternalProgramService.Restore(_settings, program, index);
            Raise(nameof(OpenWithPrograms));
            Toast(Strings.Format(nameof(Strings.MainToastOpenWithRestoredFormat), program.Name));
        });
    }

    private static bool StartProgramDefault(System.Diagnostics.ProcessStartInfo start)
    {
        using var process = System.Diagnostics.Process.Start(start);
        return process is not null;
    }

    private static string? PickProgramWithDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.OpenWithPickProgramTitle,
            Filter = Strings.OpenWithProgramFilter,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            CheckFileExists = true,
        };
        var owner = TryGetApplicationMainWindow();
        var picked = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return picked == true ? dialog.FileName : null;
    }

    private void SendCurrentToEmail()
    {
        if (CurrentPath is null) return;
        SendToEmail(CurrentPath, keepLocation: false);
    }

    private void SendToEmail(string path, bool keepLocation)
    {
        try
        {
            var draft = _createEmailDraft(path, keepLocation);
            _openShellTarget(draft.DraftPath);
            if (draft.LocationLeftOut)
            {
                ShowSecondaryStatus(
                    Strings.MainToastEmailOpenedWithoutLocation,
                    Strings.MainSecondaryEmailWithoutLocationDetail,
                    SecondaryStatusToneKind.Info,
                    "\uE715");
                ToastWithUndo(Strings.MainToastEmailOpenedWithoutLocation, null,
                    Strings.MainToastEmailWithLocationAction, () => SendToEmail(path, keepLocation: true));
                return;
            }

            ShowSecondaryStatus(
                Strings.MainToastEmailOpened,
                Strings.MainSecondaryEmailRetentionDetail,
                SecondaryStatusToneKind.Info,
                "\uE715");
            Toast(Strings.MainToastEmailOpened);
        }
        catch (EmailLocationNotRemovedException ex)
        {
            _log.LogInformation(ex, "Email draft held back: the location can't be taken out of this file");
            ShowSecondaryStatus(
                Strings.MainSecondaryEmailLocationKept,
                Strings.MainSecondaryEmailLocationKeptDetail,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            ToastWithUndo(Strings.MainSecondaryEmailLocationKept, null,
                Strings.MainToastEmailWithLocationAction, () => SendToEmail(path, keepLocation: true));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Email draft creation failed");
            ShowSecondaryStatus(
                Strings.MainSecondaryEmailFailed,
                Strings.MainFailureSeeDiagnostics,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            Toast(Strings.MainSecondaryEmailFailed);
        }
    }

    // X-01: an export action the user turned on gets a copy of the picture and runs in its own
    // process with a time limit, so a slow or stuck one never holds the viewer.
    private async Task RunExportActionAsync(PluginMenuItem? action)
    {
        if (action is null || CurrentPath is null) return;
        var sourcePath = CurrentPath;
        Toast(Strings.Format(nameof(Strings.MainToastExportActionRunningFormat), action.Name));
        try
        {
            var result = await _plugins.RunExportActionAsync(action.Id, sourcePath);
            Toast(PluginService.Describe(action.Name, result));
            if (result.Outcome is PluginRunOutcome.TurnedOffBecauseChanged or PluginRunOutcome.NotEnabled)
                RefreshExportActions();
        }
        catch (Exception ex)
        {
            ReportOperationFailure(
                ex,
                "Run export action",
                PluginService.Describe(action.Name, new PluginRunResult(PluginRunOutcome.CouldNotStart, [], ex.Message)));
        }
    }

    private void RefreshExportActions()
    {
        ExportActions.Clear();
        foreach (var action in _plugins.EnabledExportActions())
            ExportActions.Add(action);
    }

    private async Task OpenFileDialogAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.MainDialogOpenImage,
            Filter = SupportedImageFormats.OpenDialogFilter,
            FilterIndex = 1
        };
        if (dlg.ShowDialog() == true)
            await OpenFileWithOperationStatusAsync(dlg.FileName, Strings.MainOpOpeningFile);
    }

    private async Task BrowseFolderAsync(string? droppedFolder = null)
    {
        var folder = droppedFolder ?? _pickFolder(Strings.MainDialogBrowseFolder);
        if (string.IsNullOrEmpty(folder)) return;

        BeginOperationStatus(Strings.MainOpScanningFolder, DisplayFolderName(folder));
        try
        {
            await YieldForOperationStatusAsync();

            var sortMode = _nav.SortMode;
            var files = await Task.Run(() =>
            {
                var found = new List<string>();
                foreach (var f in FolderWalker.EnumerateFiles(folder))
                {
                    if (DirectoryNavigator.SupportedExtensions.Contains(Path.GetExtension(f)))
                        found.Add(f);
                }
                // The sorter the Sort menu uses, so the tree opens in the order the menu shows.
                DirectoryNavigator.Sort(found, sortMode);
                return found;
            });

            if (files.Count == 0)
            {
                ShowSecondaryStatus(
                    Strings.MainSecondaryNoSupportedImages,
                    Strings.Format(nameof(Strings.MainSecondaryNoImagesInFolderTreeFormat), DisplayFolderName(folder)),
                    SecondaryStatusToneKind.Info,
                    "");
                Toast(Strings.Format(nameof(Strings.MainToastNoImagesInFormat), Path.GetFileName(folder)));
                return;
            }

            await OpenFileListAsync(files, showOperationStatus: false, alreadyChecked: true);
            IsGalleryOpen = true;
            Toast(Strings.FormatPlural("MainToastLoadedImagesFormat", files.Count, files.Count, Path.GetFileName(folder)));
        }
        finally
        {
            EndOperationStatus();
        }
    }

    private string? PickCompareFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.MainDialogCompareWith,
            Filter = SupportedImageFormats.OpenDialogFilter,
            CheckFileExists = true,
            Multiselect = false
        };
        if (Directory.Exists(CurrentFolder))
            dlg.InitialDirectory = CurrentFolder;

        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    private async Task NextAsync()
    {
        await NavigateImageAsync(_nav.MoveNext, Strings.MainOpLoadingNext);
    }

    private async Task PrevAsync()
    {
        await NavigateImageAsync(_nav.MovePrevious, Strings.MainOpLoadingPrev);
    }

    private async Task FirstAsync()
    {
        await NavigateImageAsync(_nav.MoveFirst, Strings.MainOpLoadingFirst);
    }

    private async Task LastAsync()
    {
        await NavigateImageAsync(_nav.MoveLast, Strings.MainOpLoadingLast);
    }

    // V110-13: holding Next or Previous scrubs. Past 400 ms each key repeat moves the
    // position without a decode and shows the folder thumbnail when it's ready; the step
    // grows the longer the key stays down. Key up decodes the picture it stopped on.
    internal const string ScrubFrameDecoder = "Folder thumbnail while scrubbing";
    private bool _isScrubbing;

    internal static int ScrubStepsFor(long heldMilliseconds)
        => heldMilliseconds switch
        {
            < 400 => 0,
            < 1500 => 1,
            < 3000 => 2,
            _ => 4,
        };

    public void ScrubBy(int steps)
    {
        // An image load in flight drops itself once it sees the position move.
        if (steps == 0 || CurrentPath is null || IsArchiveBook || IsCompareMode || _nav.Count < 2 ||
            (IsOperationBusy && !IsImageLoading))
        {
            return;
        }

        var target = Math.Clamp(_nav.CurrentIndex + steps, 0, _nav.Count - 1);
        if (target == _nav.CurrentIndex)
            return;

        if (!_isScrubbing)
        {
            FlushPendingRename();
            _isScrubbing = true;
        }

        if (!_nav.MoveToIndex(target) || _nav.CurrentPath is not { } path)
            return;

        Raise(nameof(PositionText));
        RefreshFolderPreview();
        // Without a thumbnail the picture and title stay on the last frame shown.
        if (_folderPreview.ThumbnailFor(path) is BitmapSource frame)
        {
            ResetPageState();
            CompleteCurrentLoad(
                path,
                new ImageLoader.LoadResult(frame, frame.PixelWidth, frame.PixelHeight, ScrubFrameDecoder, IsPreview: true),
                startCropMode: false,
                diskState: CurrentLoadDiskState.Empty,
                isIntermediatePreview: true);
        }
    }

    public async Task EndScrubAsync()
    {
        if (!_isScrubbing)
            return;

        _isScrubbing = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (IsOperationBusy && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        ResetPageState();
        await LoadCurrentWithOperationStatusAsync(Strings.MainOpLoadingNext, BuildDecodeOperationDetail(_nav.CurrentPath ?? ""));
    }

    private Task NavigateImageAsync(Func<bool> move, string title)
    {
        // V140-263: a press while a picture decodes replaces that load; anything else holding
        // the busy state, such as a write, still blocks navigation.
        var replacing = _replaceableLoad;
        if (IsOperationBusy && replacing is null)
            return Task.CompletedTask;

        FlushPendingRename();
        if (!move())
        {
            if (_nav.LastMoveStoppedAtEnd)
                Toast(Strings.MainToastEndOfList);
            return Task.CompletedTask;
        }

        // V30-33: manual navigation during slideshow resets the timer countdown rather
        // than stopping playback, so the user can nudge forward and the show continues.
        if (IsSlideshowActive && !IsSlideshowPaused)
            _slideshow.RestartCountdown();

        ResetPageState();
        if (replacing is not null)
        {
            ReplaceRunningLoad(replacing, title, BuildDecodeOperationDetail(_nav.CurrentPath ?? ""));
            return Task.CompletedTask;
        }

        // Not awaited: the command has to be free for the next press while this picture decodes.
        _ = LoadCurrentWithOperationStatusAsync(title, BuildDecodeOperationDetail(_nav.CurrentPath ?? ""));
        return Task.CompletedTask;
    }

    /// <summary>
    /// V140-263: a press during a decode takes over its load. The status names where the press
    /// landed, and the load starts again there.
    /// </summary>
    private void ReplaceRunningLoad(CancellationTokenSource replacing, string title, string detail)
    {
        OperationStatusTitle = title;
        OperationStatusDetail = detail;
        Raise(nameof(PositionText));
        replacing.Cancel();
    }

    private int PageStep => ArchiveSpreadModeEnabled && IsArchiveBook ? Math.Max(1, PageSpan) : 1;

    private async Task NextPageAsync()
    {
        if (CanRollToNextArchive)
            await RollToAdjacentArchiveAsync(1);
        else
            await GoToPageAsync(PageIndex + PageStep, Strings.MainOpLoadingNextPage);
    }

    private async Task PrevPageAsync()
    {
        if (CanRollToPreviousArchive)
            await RollToAdjacentArchiveAsync(-1);
        else
            await GoToPageAsync(PageIndex - PageStep, Strings.MainOpLoadingPrevPage);
    }

    private Task RollToAdjacentArchiveAsync(int direction)
    {
        // V140-305: a page turn while a page decodes replaces that load, as next and previous do.
        var replacing = _replaceableLoad;
        if (IsOperationBusy && replacing is null)
            return Task.CompletedTask;

        var index = FindAdjacentArchiveIndex(direction);
        if (index < 0)
            return Task.CompletedTask;

        FlushPendingRename();
        if (!_nav.MoveToIndex(index))
            return Task.CompletedTask;

        ResetPageState();
        // The loader clamps the page to the book, so going back lands on its last page
        // without a second decode. Half of int.MaxValue keeps PageIndex + PageSpan from overflowing.
        if (direction < 0)
            PageIndex = int.MaxValue / 2;
        var detail = BuildDecodeOperationDetail(_nav.CurrentPath ?? "");
        if (replacing is not null)
            ReplaceRunningLoad(replacing, Strings.MainOpOpeningArchive, detail);
        else
            // Not awaited, so the command is free for the next press while the book opens.
            _ = LoadCurrentWithOperationStatusAsync(Strings.MainOpOpeningArchive, detail);
        return Task.CompletedTask;
    }

    private async Task FirstPageAsync()
    {
        await GoToPageAsync(0, Strings.MainOpLoadingFirstPage);
    }

    private async Task LastPageAsync()
    {
        await GoToPageAsync(PageCount - 1, Strings.MainOpLoadingLastPage);
    }

    private async Task TurnLeftBookPageAsync()
    {
        if (ArchiveRightToLeft)
            await NextPageAsync();
        else
            await PrevPageAsync();
    }

    private async Task TurnRightBookPageAsync()
    {
        if (ArchiveRightToLeft)
            await PrevPageAsync();
        else
            await NextPageAsync();
    }

    private Task GoToPageAsync(int targetPageIndex, string title)
    {
        // V140-305: a page turn while a page decodes replaces that load, as next and previous do;
        // anything else holding the busy state, such as a write, still blocks it.
        var replacing = _replaceableLoad;
        if ((IsOperationBusy && replacing is null) || !HasMultiplePages)
            return Task.CompletedTask;

        targetPageIndex = Math.Clamp(targetPageIndex, 0, PageCount - 1);
        if (targetPageIndex == PageIndex)
            return Task.CompletedTask;

        if (ArchiveContinuousModeEnabled && IsArchiveBook)
        {
            // Continuous reading moves without a decode of its own, so it waits for the running one.
            if (!IsOperationBusy)
                UpdateContinuousArchivePosition(targetPageIndex);
            return Task.CompletedTask;
        }

        FlushPendingRename();
        PageIndex = targetPageIndex;
        var detail = Strings.Format(nameof(Strings.MainOpDetailPageFormat), PageLabel, PageIndex + 1, PageCount);
        if (replacing is not null)
            ReplaceRunningLoad(replacing, title, detail);
        else
            // Not awaited, so the command is free for the next press while this page decodes.
            _ = LoadCurrentWithOperationStatusAsync(title, detail);
        return Task.CompletedTask;
    }

    private bool LoadCurrent(bool startCropMode = true)
    {
        var path = _nav.CurrentPath;
        if (!PrepareCurrentLoad(path))
            return false;

        CurrentLoadDiskState? diskState = null;
        try
        {
            diskState = ReadCurrentLoadDiskState(path!, SupportedImageFormats.IsArchive(path!));
            return CompleteCurrentLoad(
                path!,
                RawDevelopService.TryLoad(path!, diskState.EditOperations) ?? DecodeCurrentPath(path!),
                startCropMode: startCropMode,
                diskState: diskState);
        }
        catch (Exception ex)
        {
            if (diskState is not null && ImageLoader.IsRawExtension(path!) &&
                ImageLoader.TryLoadRawPreview(path!) is { } preview)
                return CompleteWithCameraPreview(path!, preview, ex, diskState);
            return CompleteCurrentLoad(path!, error: ex, startCropMode: startCropMode);
        }
    }

    /// <summary>
    /// A RAW whose sensor data can't be decoded (Nikon HE files, a file cut off partway) still
    /// carries the camera's own JPEG preview, which is shown, labeled, instead of an error card.
    /// </summary>
    private bool CompleteWithCameraPreview(string path, ImageLoader.LoadResult preview, Exception error, CurrentLoadDiskState diskState)
    {
        _log.LogWarning(error, "RAW decode failed for {Path}; showing the camera preview", path);
        return CompleteCurrentLoad(
            path,
            preview with { DecoderUsed = Strings.MainDecoderCameraPreview },
            startCropMode: false,
            diskState: diskState);
    }

    private async Task<bool> LoadCurrentAsync(bool startCropMode = true, CancellationToken superseded = default)
    {
        var path = _nav.CurrentPath;
        if (!PrepareCurrentLoad(path))
            return false;

        var diskStateTask = ReadCurrentLoadDiskStateAsync(path!);
        ImageLoader.LoadResult? preview = null;

        try
        {
            if (ImageLoader.IsRawExtension(path!))
            {
                preview = await UntilSuperseded(Task.Run(() => ImageLoader.TryLoadRawPreview(path!)), superseded);
                if (preview is not null &&
                    !superseded.IsCancellationRequested &&
                    string.Equals(_nav.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    CompleteCurrentLoad(
                        path!,
                        preview,
                        startCropMode: false,
                        diskState: CurrentLoadDiskState.Empty,
                        isIntermediatePreview: true);
                }
            }

            var diskState = await UntilSuperseded(diskStateTask, superseded);
            if (DecodeStartingForTests is { } decodeStarting)
                await decodeStarting(path!, superseded).WaitAsync(superseded);
            var result = await UntilSuperseded(DecodeDevelopedRawAsync(path!, diskState.EditOperations), superseded)
                ?? await UntilSuperseded(DecodeCurrentPathAsync(path!, superseded), superseded);
            // A page turn keeps the path, so a page that finished just as the turn came is dropped here.
            superseded.ThrowIfCancellationRequested();
            if (!string.Equals(_nav.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                IsImageLoading = false;
                return false;
            }

            return CompleteCurrentLoad(path!, result, startCropMode: startCropMode, diskState: diskState);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested)
        {
            // Next or previous moved on; the caller loads where it landed.
            return false;
        }
        catch (Exception ex)
        {
            var diskState = await diskStateTask;
            if (superseded.IsCancellationRequested ||
                !string.Equals(_nav.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                IsImageLoading = false;
                return false;
            }

            if (preview is not null)
                return CompleteWithCameraPreview(path!, preview, ex, diskState);
            return CompleteCurrentLoad(path!, error: ex, startCropMode: startCropMode, diskState: diskState);
        }
    }

    // V140-263: the load next and previous may replace, set while one runs. A press during it
    // cancels this, and the load starts again where the press landed.
    private CancellationTokenSource? _replaceableLoad;

    /// <summary>Runs as each decode starts, with the token a later press cancels. Tests only.</summary>
    internal Func<string, CancellationToken, Task>? DecodeStartingForTests { get; set; }

    /// <summary>
    /// Waits for a decode until a later press replaces it. The decode can't be stopped part-way,
    /// so it finishes on its worker and its result, or its failure, is dropped.
    /// </summary>
    private static async Task<T> UntilSuperseded<T>(Task<T> work, CancellationToken superseded)
    {
        try
        {
            return await work.WaitAsync(superseded);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested)
        {
            _ = work.ContinueWith(
                static dropped => _ = dropped.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private bool _isImageLoading;
    private bool _pendingAutoStartCropMode;
    public bool IsImageLoading
    {
        get => _isImageLoading;
        private set => Set(ref _isImageLoading, value);
    }

    private bool PrepareCurrentLoad(string? path)
    {
        if (path is null)
        {
            ClearCurrentState();
            return false;
        }

        IsImageLoading = true;
        SetCurrentImageWithChannel(null);
        _ocrWorkflow.Clear(cancelExtraction: true);
        return true;
    }

    private string? _currentArchivePassword;

    private ImageLoader.LoadResult DecodeCurrentPath(string path)
    {
        var isArchiveBookPage = SupportedImageFormats.IsArchive(path);
        var usePreload = ShouldUsePreloadForCurrentPage(isArchiveBookPage);
        try
        {
            return usePreload
                ? _preload.TryGet(path) ?? ImageLoader.Load(path, PageIndex, ArchiveSpreadModeEnabled, ArchiveRightToLeft, _currentArchivePassword)
                : ImageLoader.Load(path, PageIndex, ArchiveSpreadModeEnabled, ArchiveRightToLeft, _currentArchivePassword);
        }
        catch (ArchiveBookService.ArchivePasswordRequiredException)
        {
            var password = RequestArchivePassword?.Invoke(Path.GetFileName(path));
            if (string.IsNullOrEmpty(password))
                throw;
            _currentArchivePassword = password;
            return ImageLoader.Load(path, PageIndex, ArchiveSpreadModeEnabled, ArchiveRightToLeft, password);
        }
    }

    // A RAW with a develop step opens developed from its sensor data, the same way export reads it.
    private static Task<ImageLoader.LoadResult?> DecodeDevelopedRawAsync(string path, IReadOnlyList<EditOperation> operations)
        => RawDevelopService.CanDevelop(path) && RawDevelopService.FindPlan(operations) is not null
            ? BackgroundTaskTracker.Run($"raw-develop:{Path.GetFileName(path)}", () => RawDevelopService.TryLoad(path, operations))
            : Task.FromResult<ImageLoader.LoadResult?>(null);

    private async Task<ImageLoader.LoadResult> DecodeCurrentPathAsync(string path, CancellationToken superseded = default)
    {
        var pageIndex = PageIndex;
        var archiveSpreadMode = ArchiveSpreadModeEnabled;
        var archiveRightToLeft = ArchiveRightToLeft;
        var isArchiveBookPage = SupportedImageFormats.IsArchive(path);
        var usePreload = pageIndex == 0 && !(isArchiveBookPage && archiveSpreadMode);
        if (usePreload)
        {
            if (_preload.TryGetInFlight(path) is { } inFlight)
            {
                var preloaded = await inFlight;
                if (preloaded is not null)
                    return preloaded;
            }
        }

        var taskName = $"foreground-decode:{Path.GetFileName(path)}";
        try
        {
            return await BackgroundTaskTracker.Run(
                taskName,
                () => ImageLoader.Load(path, pageIndex, archiveSpreadMode, archiveRightToLeft, _currentArchivePassword));
        }
        catch (ArchiveBookService.ArchivePasswordRequiredException)
        {
            // The user has moved past this archive, so its prompt would land on the next picture
            // and the password typed there would be tried on every later archive.
            if (superseded.IsCancellationRequested ||
                !string.Equals(_nav.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
                throw;
            var password = RequestArchivePassword?.Invoke(Path.GetFileName(path));
            if (string.IsNullOrEmpty(password))
                throw;
            _currentArchivePassword = password;
            return await BackgroundTaskTracker.Run(
                $"{taskName}-retry",
                () => ImageLoader.Load(path, pageIndex, archiveSpreadMode, archiveRightToLeft, password));
        }
    }

    private bool ShouldUsePreloadForCurrentPage(bool isArchiveBookPage)
        => PageIndex == 0 && !(isArchiveBookPage && ArchiveSpreadModeEnabled);

    private bool CompleteCurrentLoad(
        string path,
        ImageLoader.LoadResult? result = null,
        Exception? error = null,
        bool startCropMode = true,
        CurrentLoadDiskState? diskState = null,
        bool isIntermediatePreview = false)
    {
        _pendingAutoStartCropMode = false;
        IsColorInverted = false;
        var loaded = false;
        var isArchiveBookPage = SupportedImageFormats.IsArchive(path);
        diskState ??= ReadCurrentLoadDiskState(path, isArchiveBookPage);

        if (error is null && result is not null)
        {
            try
            {
                var tilePyramid = result.TilePyramid;
                ImageSource? image = tilePyramid is null
                    ? ApplyArchiveDisplayFilters(result.Image, isArchiveBookPage, ArchiveOldScanFilterEnabled)
                    : null;
                var animation = tilePyramid is null && !(isArchiveBookPage && ArchiveOldScanFilterEnabled) ? result.Animation : null;
                var decoderUsed = isArchiveBookPage && ArchiveOldScanFilterEnabled
                    ? $"{result.DecoderUsed} + clean scan filter"
                    : result.DecoderUsed;
                var editOperations = diskState.EditOperations;
                if (tilePyramid is null && editOperations.Count > 0 && image is BitmapSource bitmap)
                {
                    try
                    {
                        image = ImageExportService.RenderPreview(bitmap, editOperations, path);
                        animation = null;
                        decoderUsed = $"{decoderUsed} + {editOperations.Count} edit preview";
                    }
                    catch (EditStackLimitException refused)
                    {
                        // The saved edits ask for more than any real edit does: show the picture as it is.
                        _log.LogWarning("Edits for {Path} were not applied: {Reason}", path, refused.Message);
                        Toast(refused.Message);
                    }
                }

                // Order matters: CurrentImage first so ZoomPanImage.OnSourceChanged runs and clears
                // any animation from the previous file; then CurrentAnimation, which either applies
                // new keyframes or stays null for a static image.
                CurrentTilePyramid = tilePyramid;
                _loadedDrawing = (result.Image, result.Drawing);
                SetCurrentImageWithChannel(image);
                CurrentAnimation = animation;
                PixelWidth = tilePyramid?.SourceWidth ?? (image is BitmapSource displayedBitmap ? displayedBitmap.PixelWidth : result.PixelWidth);
                PixelHeight = tilePyramid?.SourceHeight ?? (image is BitmapSource displayedBitmapHeight ? displayedBitmapHeight.PixelHeight : result.PixelHeight);
                DecoderUsed = decoderUsed;
                CurrentToneMapping = result.ToneMapping;
                ClearInspectorState();
                IsSelectionMode = false;
                ClearCanvasSelection();
                IsCropMode = false;
                ClearCropSelection();
                IsExposureBrushMode = false;
                ClearExposureBrushStrokes(showToast: false);
                IsRedEyeCorrectionMode = false;
                ClearRedEyeCorrectionMarks(showToast: false);
                IsRetouchMode = false;
                ClearRetouchState(showToast: false);
                Rotation = 0;
                StraightenDegrees = 0;
                FlipHorizontal = false;
                FlipVertical = false;
                ClearLoadError();

                if (!isIntermediatePreview)
                {
                    SetFrameLayout(result.FrameLayout);
                    ApplyPageSequence(result.Pages);
                    ArchiveReadPositionService.SaveLastPageIndex(_settings, path, PageIndex, PageCount);
                    if (isArchiveBookPage)
                        RefreshArchiveReadHistory();
                    _motionPhoto = result.MotionPhoto;
                    CompanionVideoPath = MotionPhotoService.FindCompanionVideo(path);
                    Raise(nameof(IsMotionPhoto));
                    Raise(nameof(CompanionVideoPath));
                }

                loaded = true;

                if (!isIntermediatePreview && result.FormatMismatch is { } fm)
                    Toast(string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        Strings.MainFormatMismatch,
                        fm.DetectedFormat,
                        fm.FileExtension,
                        fm.SuggestedExtension));

                if (!isIntermediatePreview && result.UnplayedFrameCount > 0)
                    Toast(Strings.Format(nameof(Strings.MainAnimationTooLong), result.UnplayedFrameCount));

                if (!isIntermediatePreview && result.FallbackNote is { } fallbackNote)
                    Toast(fallbackNote);

                if (!isIntermediatePreview &&
                    result.WicJpegSecurityFallback &&
                    !_hasShownWicJpegUpdateWarning)
                {
                    _hasShownWicJpegUpdateWarning = true;
                    Toast(Strings.MainToastWicJpegUpdateRecommended);
                }

                // First-run only — surface the gesture hint the first time an image lands.
                if (!_hasShownGestureHint)
                {
                    _hasShownGestureHint = true;
                    ShowGestureHint = true;
                    _hintTimer.Stop();
                    _hintTimer.Start();
                }

                LaunchTiming.LogFirstImage(_log, path, IsPeekMode);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }

        if (error is not null)
            ApplyLoadFailure(error);

        ClearPhotoMetadataOfOtherFile(path);
        var pathChanged = !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
        CurrentPath = path;
        if (isIntermediatePreview)
        {
            // A name typed over a RAW's embedded preview renames this file, not the one before it.
            if (pathChanged)
                SyncRenameEditorFromDisk();
            return loaded;
        }

        if (loaded)
            RebuildContinuousArchivePages();
        else
            ClearContinuousArchivePages();

        _externalEditReload.Arm(path);
        _fileSize = diskState.FileSize;
        Raise(nameof(FileSizeText));
        RefreshFolderPreview();
        if (loaded && PageIndex == 0 && result is { TilePyramid: null, Image: BitmapSource openedPage })
            _folderPreview.UseOpenedPage(path, openedPage);
        if (loaded)
            ShowEditsOnTile(path, diskState.EditOperations.Count > 0);
        if (!HasDisplayImage)
        {
            ClearPhotoMetadata();
            ClearColorAnalysis();
            ClearC2paInspection();
            _stack.Clear();
            RefreshOiioInfo(null);
        }
        else
        {
            RefreshPhotoMetadata(path);
            if (IsTilePyramidActive)
                ClearColorAnalysis();
            else
                RefreshColorAnalysis(path);
            RefreshC2paInspection(path);
            RefreshStack(path);
            RefreshOiioInfo(path);
        }

        if (loaded && (IsTilePyramidActive || !CurrentFormatSupportsCrop))
            CropStatusText = CropBlockedText ?? CropUnavailableStatusText;

        if (loaded && startCropMode && !IsTilePyramidActive)
        {
            if (IsOperationBusy)
                _pendingAutoStartCropMode = CurrentFormatSupportsCrop;
            else
                StartFreehandCropModeForCurrentImage();
        }

        // A name being typed over the embedded preview survives the full decode of the same file.
        if (pathChanged || string.Equals(EditableStem, _renameEditor.CommittedStem, StringComparison.Ordinal))
            SyncRenameEditorFromDisk();

        // V20-03: after loading, enqueue neighbours so the next arrow-press is instant.
        // The preload itself runs off the UI thread.
        IsImageLoading = false;
        EnqueueNeighbours();
        return loaded;
    }

    private Task<CurrentLoadDiskState> ReadCurrentLoadDiskStateAsync(string path)
    {
        var isArchiveBookPage = SupportedImageFormats.IsArchive(path);
        return BackgroundTaskTracker.Run(
            $"navigation-file-probe:{Path.GetFileName(path)}",
            () => ReadCurrentLoadDiskState(path, isArchiveBookPage));
    }

    private CurrentLoadDiskState ReadCurrentLoadDiskState(string path, bool isArchiveBookPage)
    {
        var editOperations = GetEnabledDisplayEditOperations(path, isArchiveBookPage);
        long fileSize;
        try { fileSize = new FileInfo(path).Length; }
        catch { fileSize = 0; }
        return new CurrentLoadDiskState(editOperations, fileSize);
    }

    private sealed record CurrentLoadDiskState(IReadOnlyList<EditOperation> EditOperations, long FileSize)
    {
        public static CurrentLoadDiskState Empty { get; } = new([], 0);
    }

    private IReadOnlyList<EditOperation> GetEnabledDisplayEditOperations(string path, bool isArchiveBookPage)
    {
        if (isArchiveBookPage)
            return [];

        try
        {
            return NonDestructiveEditService
                .GetOperations(_editStack.LoadSnapshot(path))
                .Where(operation => operation.Enabled)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _log.LogWarning(ex, "Could not load edit preview operations for {Path}", path);
            return [];
        }
    }

    private void ApplyLoadFailure(Exception ex)
    {
        SetFrameLayout(FrameLayout.Single);
        IsPinnedOverlayMode = false;
        ClearCompareMode(showToast: false);
        CurrentTilePyramid = null;
        SetCurrentImageWithChannel(null);
        CurrentAnimation = null;
        PixelWidth = PixelHeight = 0;
        DecoderUsed = Strings.MainDecoderUnavailable;
        CurrentToneMapping = ToneMapping.None;
        ClearInspectorState();
        IsSelectionMode = false;
        ClearCanvasSelection();
        IsCropMode = false;
        ClearCropSelection();
        IsExposureBrushMode = false;
        ClearExposureBrushStrokes(showToast: false);
        IsRedEyeCorrectionMode = false;
        ClearRedEyeCorrectionMarks(showToast: false);
        IsRetouchMode = false;
        ClearRetouchState(showToast: false);
        ResetPageState();
        StopMotionVideo();
        _motionPhoto = null;
        CompanionVideoPath = null;
        Raise(nameof(IsMotionPhoto));
        Raise(nameof(CompanionVideoPath));
        SetLoadError(ex);
    }

    private void StartFreehandCropModeForCurrentImage()
    {
        if (!CanAutoStartCropMode)
            return;

        SelectedCropAspectPreset = CropSelectionService.FreeAspectPreset;
        ClearCropSelection();
        IsCropMode = true;
    }

    private bool CanAutoStartCropMode =>
        CanUseCrop;

    private void SetLoadError(Exception ex)
    {
        var path = _nav.CurrentPath;
        var ext = path is null ? "" : Path.GetExtension(path);

        // Ghostscript dependency — special case with codec-details link.
        if (ex.Message.Contains("requires Ghostscript", StringComparison.OrdinalIgnoreCase))
        {
            LoadErrorTitle = Strings.MainLoadErrorGhostscriptTitle;
            LoadErrorMessage = Strings.MainLoadErrorGhostscriptMessage;
            LoadErrorHelpText = Strings.MainLoadErrorGhostscriptHelp;
            LoadErrorShowsCodecDetails = true;
            Toast(Strings.MainToastGhostscriptNeeded);
            return;
        }

        // Specific exception types carry their own actionable message.
        if (ex is FileNotFoundException)
        {
            LoadErrorTitle = Strings.MainLoadErrorNotFoundTitle;
            LoadErrorMessage = Strings.MainLoadErrorNotFoundMessage;
            LoadErrorHelpText = Strings.MainLoadErrorNotFoundHelp;
            LoadErrorShowsCodecDetails = false;
            Toast(Strings.MainToastFileNotFound);
            return;
        }

        if (ex is UnauthorizedAccessException)
        {
            LoadErrorTitle = Strings.MainLoadErrorAccessTitle;
            LoadErrorMessage = Strings.MainLoadErrorAccessMessage;
            LoadErrorHelpText = Strings.MainLoadErrorAccessHelp;
            LoadErrorShowsCodecDetails = false;
            Toast(Strings.MainToastAccessDenied);
            return;
        }

        if (ex is OutOfMemoryException)
        {
            LoadErrorTitle = Strings.MainLoadErrorOomTitle;
            LoadErrorMessage = Strings.MainLoadErrorOomMessage;
            LoadErrorHelpText = Strings.MainLoadErrorOomHelp;
            LoadErrorShowsCodecDetails = false;
            Toast(Strings.MainToastImageTooLarge);
            return;
        }

        if (DecodeHostRefusedException.FindIn(ex) is { } refusal)
        {
            LoadErrorTitle = Strings.MainLoadErrorDecoderRefusedTitle;
            if (refusal is DecodeHostUnavailableException { MissingFile: { } file })
            {
                LoadErrorMessage = Strings.Format(nameof(Strings.MainLoadErrorDecoderMissingFormat), file);
                LoadErrorHelpText = Strings.MainLoadErrorDecoderMissingHelp;
            }
            else if (refusal is DecodeHostUnavailableException unavailable)
            {
                LoadErrorMessage = Strings.Format(nameof(Strings.MainLoadErrorDecoderSandboxFormat), unavailable.Reason);
                LoadErrorHelpText = Strings.MainLoadErrorDecoderSandboxHelp;
            }
            else
            {
                LoadErrorMessage = Strings.MainLoadErrorDecoderRefusedMessage;
                LoadErrorHelpText = Strings.MainLoadErrorDecoderRefusedHelp;
            }
            LoadErrorShowsCodecDetails = false;
            _log.LogWarning(ex, "The decoder refused to open {Path}", path);
            Toast(Strings.MainToastDecoderRefused);
            return;
        }

        // V20-18: Store extension detection for HEIC/AVIF/JXL.
        if (!string.IsNullOrEmpty(ext))
        {
            var storeExt = StoreExtensionService.GetMissingExtension(ext);
            if (storeExt is not null)
            {
                _loadErrorStoreExtension = storeExt;
                LoadErrorStoreActionLabel = string.Format(
                    Strings.MainLoadErrorStoreActionLabel, storeExt.DisplayName);
                LoadErrorTitle = Strings.MainLoadErrorStoreExtensionTitle;
                LoadErrorMessage = string.Format(
                    Strings.MainLoadErrorStoreExtensionMessage,
                    ext.TrimStart('.').ToUpperInvariant(),
                    storeExt.DisplayName);
                LoadErrorHelpText = Strings.MainLoadErrorStoreExtensionHelp;
                LoadErrorShowsCodecDetails = false;
                Toast(string.Format(Strings.MainToastStoreExtensionNeeded,
                    ext.TrimStart('.').ToUpperInvariant()));
                return;
            }

            if (StoreExtensionService.IsJxlFormat(ext))
            {
                _loadErrorStoreExtension = null;
                LoadErrorStoreActionLabel = null;
                LoadErrorTitle = Strings.MainLoadErrorStoreExtensionTitle;
                LoadErrorMessage = Strings.MainLoadErrorJxlMessage;
                LoadErrorHelpText = Strings.MainLoadErrorJxlHelp;
                LoadErrorShowsCodecDetails = false;
                Toast(Strings.MainToastJxlNeedsUpdate);
                return;
            }
        }

        // Item 86 enhancement: format-specific decode hints for supported-but-failing types.
        var decodeHint = string.IsNullOrEmpty(ext)
            ? null
            : SupportedImageFormats.SuggestionForDecodeFailure(ext);

        LoadErrorTitle = Strings.MainLoadErrorDefault;
        // Keep the card calm and localized; the raw decoder exception is developer jargon, so log it
        // for diagnostics instead of showing it.
        LoadErrorMessage = Strings.MainLoadErrorDecodeMessage;
        LoadErrorHelpText = decodeHint
            ?? Strings.MainLoadErrorDecodeHelp;
        LoadErrorShowsCodecDetails = false;
        _log.LogWarning(ex, "Could not decode {Path}", path);
        Toast(Strings.MainToastCouldNotDecode);
    }

    private void OpenStoreExtensionPage()
    {
        if (_loadErrorStoreExtension is null) return;
        var opened = _loadErrorStoreExtension.OpenStorePage();
        Toast(string.Format(
            opened ? Strings.MainToastStoreExtensionOpened : Strings.MainToastStoreExtensionOpenFailed,
            _loadErrorStoreExtension.DisplayName));
    }

    private void ClearLoadError()
    {
        LoadErrorTitle = Strings.MainLoadErrorDefault;
        LoadErrorHelpText = "";
        LoadErrorShowsCodecDetails = false;
        _loadErrorStoreExtension = null;
        LoadErrorStoreActionLabel = null;
        LoadErrorMessage = null;
    }

    private void ApplyPageSequence(PageSequence? pages)
    {
        if (pages is null)
        {
            ResetPageState();
            return;
        }

        PageLabel = pages.Label;
        PageCount = pages.PageCount;
        PageSpan = pages.PageSpan;
        PageIndex = pages.PageIndex;
    }

    private void ResetPageState()
    {
        ClearContinuousArchivePages();
        PageLabel = Strings.MainPageLabel;
        PageCount = 1;
        PageSpan = 1;
        PageIndex = 0;
    }

    private void EnqueueNeighbours()
    {
        if (_nav.Count < 2) return;
        var idx = _nav.CurrentIndex;
        var n = _nav.Count;
        // Wrap-aware: folder nav wraps at ends, so we want N+1 and N-1 to wrap too.
        var next = _nav.Files[(idx + 1) % n];
        var prev = _nav.Files[(idx - 1 + n) % n];
        _preload.Enqueue(next);
        if (prev != next) _preload.Enqueue(prev);
    }

    private void SyncRenameEditorFromDisk()
    {
        if (CurrentPath is null)
        {
            Extension = "";
            _renameEditor.CommittedStem = "";
            _renameEditor.SetStemQuietly("");
            IsExtensionUnlocked = false;
            Raise(nameof(RenamePreview));
            return;
        }
        var stem = Path.GetFileNameWithoutExtension(CurrentPath);
        var ext = Path.GetExtension(CurrentPath);
        _renameEditor.CommittedStem = stem;
        Extension = ext;
        IsExtensionUnlocked = false;

        _renameEditor.SetStemQuietly(stem);
        RenameStatus = RenameStatusKind.Idle;
        Raise(nameof(RenamePreview));
    }

    // -------------------- Rename --------------------

    public void FlushPendingRename()
    {
        _renameEditor.StopTimer();
        if (CurrentPath is null) return;
        if (IsOperationBusy)
        {
            _renameEditor.StartTimer();
            return;
        }

        var originalPath = CurrentPath;
        if (string.Equals(EditableStem, _renameEditor.CommittedStem, StringComparison.Ordinal) && !IsExtensionUnlocked)
        {
            RenameStatus = RenameStatusKind.Idle;
            return;
        }

        try
        {
            if (string.IsNullOrEmpty(RenameService.Sanitize(EditableStem)))
            {
                RenameStatus = RenameStatusKind.Error;
                Toast(Strings.MainToastFilenameInvalid);
                return;
            }

            // A locked extension is always the file's own, whatever the box last held.
            var extension = IsExtensionUnlocked ? Extension : Path.GetExtension(CurrentPath);
            // A RAW+JPEG pair keeps one stem, so both files are renamed when only the name changes.
            var pairedPath = _nav.GetPairCompanion(CurrentPath);
            var commit = pairedPath is not null &&
                string.Equals(extension, Path.GetExtension(CurrentPath), StringComparison.OrdinalIgnoreCase)
                    ? _rename.CommitPair(CurrentPath, pairedPath, EditableStem)
                    : _rename.Commit(CurrentPath, EditableStem, extension);
            var newPath = commit.FinalPath;
            if (string.Equals(newPath, CurrentPath, StringComparison.Ordinal))
            {
                RenameStatus = RenameStatusKind.Idle;
                return;
            }

            _nav.UpdateCurrentPath(originalPath, newPath, commit.Paired?.FinalPath);
            CurrentPath = newPath;
            _externalEditReload.Arm(newPath);
            _renameEditor.CommittedStem = Path.GetFileNameWithoutExtension(newPath);
            Extension = Path.GetExtension(newPath);

            var conflicted = !string.Equals(
                _renameEditor.CommittedStem,
                RenameService.Sanitize(EditableStem),
                StringComparison.Ordinal);

            RenameStatus = conflicted ? RenameStatusKind.Conflict : RenameStatusKind.Saved;
            var renamedNames = commit.Paired is null
                ? Path.GetFileName(newPath)
                : Strings.Format(nameof(Strings.MainRawJpegPairNamesFormat), Path.GetFileName(newPath), Path.GetFileName(commit.Paired.FinalPath));
            // The Recent renames list is hidden, so the toast is where a rename gets undone.
            // A pair's entry carries the other file, so one undo puts both back.
            var undo = RecentRenames.FirstOrDefault(entry =>
                string.Equals(entry.ToPath, newPath, StringComparison.OrdinalIgnoreCase));
            ToastWithUndo(
                conflicted
                    ? Strings.Format(nameof(Strings.MainToastSavedAsNameTakenFormat), renamedNames)
                    : Strings.Format(nameof(Strings.MainToastRenamedToFormat), renamedNames),
                undo is null ? null : () => UndoOne(undo));

            if (conflicted)
            {
                _renameEditor.SetStemQuietly(_renameEditor.CommittedStem);
            }
            Raise(nameof(RenamePreview));
        }
        catch (Exception ex)
        {
            RenameStatus = RenameStatusKind.Error;
            ReportOperationFailure(ex, "Rename image", Strings.MainToastRenameFailed);
        }
    }

    private static ImageSource ApplyArchiveDisplayFilters(ImageSource image, bool isArchiveBookPage, bool oldScanFilterEnabled)
    {
        if (!isArchiveBookPage || !oldScanFilterEnabled)
            return image;

        return image is BitmapSource bitmap
            ? ScanFilterService.ApplyOldScanFilter(bitmap)
            : image;
    }

    private void CancelRenameEdit()
    {
        _renameEditor.StopTimer();
        _renameEditor.SetStemQuietly(_renameEditor.CommittedStem);
        // Relock and restore the extension too, or FlushPendingRename treats
        // the canceled edit as pending work and commits it on navigation.
        IsExtensionUnlocked = false;
        if (CurrentPath is not null)
            Extension = Path.GetExtension(CurrentPath);
        RenameStatus = RenameStatusKind.Idle;
        Raise(nameof(RenamePreview));
    }

    // -------------------- Other actions --------------------

    private void DeleteCurrent()
    {
        if (CurrentPath is null || IsOperationBusy) return;
        _renameEditor.StopTimer();

        var toDelete = CurrentPath;
        var pairedPath = _nav.GetPairCompanion(toDelete) is { } companion && File.Exists(companion) ? companion : null;
        var result = RunWithOperationBusyGuard(() => _recycleBinDelete.Delete(toDelete, pairedPath: pairedPath));
        switch (result.Status)
        {
            case RecycleBinDeleteStatus.Canceled:
                Toast(Strings.MainToastDeleteCanceled);
                return;
            case RecycleBinDeleteStatus.Missing:
                _nav.RemovePath(toDelete);
                Toast(Strings.Format(nameof(Strings.MainToastFileNoLongerExistsFormat), Path.GetFileName(toDelete)));
                AdvanceAfterRemovedCurrent();
                return;
            case RecycleBinDeleteStatus.Failed:
                _log.LogWarning("Recycle Bin delete failed for {Path}: {Error}", toDelete, result.ErrorMessage);
                Toast(Strings.MainToastDeleteFailed);
                return;
            case RecycleBinDeleteStatus.QuarantineFailed:
                _log.LogWarning("Quarantine failed for {Path}: {Error}", toDelete, result.ErrorMessage);
                Toast(Strings.Format(nameof(Strings.MainToastDeleteQuarantineFailedFormat), result.FileName));
                return;
            case RecycleBinDeleteStatus.Quarantined:
                _nav.RemovePath(toDelete);
                ToastWithUndo(
                    Strings.Format(nameof(Strings.MainToastDeletedToQuarantineFormat), result.FileName),
                    () => RestoreDeleted(result.RecoveryRecordId, result.BatchId, result.FileName, toDelete, fromRecycleBin: false));
                AdvanceAfterRemovedCurrent();
                return;
        }

        _nav.RemovePath(toDelete);
        if (result.WasOnlineOnly)
        {
            Toast(Strings.MainToastDeletedCloudFile);
            AdvanceAfterRemovedCurrent();
            return;
        }

        var undo = RecordRecycleBinDelete(result, pairedPath is null ? 1 : 2);
        ToastWithUndo(
            Strings.Format(nameof(Strings.MainToastSentToRecycleBinFormat), result.FileName),
            undo is { } restore ? () => RestoreDeleted(restore.RecordId, restore.BatchId, result.FileName, toDelete, fromRecycleBin: true) : null);
        AdvanceAfterRemovedCurrent();
    }

    /// <summary>
    /// Records each picture sent to the Recycle Bin. A RAW+JPEG pair shares one batch, with the pair's
    /// sidecars on the first record, so one Undo brings back both files and their sidecars.
    /// </summary>
    /// <returns>What Undo restores, or null when the shell didn't say where every file went.</returns>
    private (string RecordId, string? BatchId)? RecordRecycleBinDelete(RecycleBinDeleteResult result, int imageCount)
    {
        var recycled = result.Recycled ?? [];
        var known = recycled.Count >= imageCount && recycled.All(file => file.RecycledPath is not null);
        var batchId = imageCount > 1 ? Guid.NewGuid().ToString("N") : null;
        var sidecars = known
            ? recycled.Skip(imageCount).Select(file => new RecoverySidecarMove(file.OriginalPath, file.RecycledPath!)).ToList()
            : null;
        RecoveryActionRecord? first = null;
        foreach (var file in recycled.Take(imageCount))
        {
            var record = _recoveryCenter.RecordRecycleBin(
                file.OriginalPath,
                Strings.MainSentToRecycleBin,
                Strings.Format(nameof(Strings.MainRecycleBinDetailFormat), Path.GetFileName(file.OriginalPath)),
                known ? file.RecycledPath : null,
                batchId,
                first is null ? sidecars : null);
            first ??= record;
        }

        return known && first is { IsRestorable: true } ? (first.Id, batchId) : null;
    }

    /// <summary>Puts a deleted file, or a whole RAW+JPEG pair, back from the Recycle Bin or quarantine and opens it.</summary>
    private async void RestoreDeleted(string? recoveryRecordId, string? batchId, string? fileName, string deletedPath, bool fromRecycleBin)
    {
        if (batchId is not null)
        {
            // A RAW+JPEG pair went together, so it comes back together.
            var batch = _recoveryCenter.RestoreBatch(batchId);
            if (batch.FailedCount > 0 || batch.RestoredCount == 0 || !File.Exists(deletedPath))
            {
                _log.LogWarning("Could not restore {File} after a delete: {Message}", fileName, batch.Message);
                Toast(Strings.Format(
                    fromRecycleBin ? nameof(Strings.MainToastRecycleUndoFailedFormat) : nameof(Strings.MainToastDeleteUndoFailedFormat),
                    fileName));
                return;
            }

            await OpenFileAsync(deletedPath);
            Toast(Strings.Format(nameof(Strings.MainToastDeleteUndoneFormat), fileName));
            return;
        }

        var restored = _recoveryCenter.Restore(recoveryRecordId ?? "");
        if (restored.Status != RecoveryRestoreStatus.Restored || restored.RestoredPath is null)
        {
            _log.LogWarning("Could not restore {File} after a delete: {Message}", fileName, restored.Message);
            Toast(restored.Status == RecoveryRestoreStatus.FileChanged
                ? restored.Message
                : Strings.Format(
                    fromRecycleBin ? nameof(Strings.MainToastRecycleUndoFailedFormat) : nameof(Strings.MainToastDeleteUndoFailedFormat),
                    fileName));
            return;
        }

        await OpenFileAsync(restored.RestoredPath);
        Toast(Strings.Format(nameof(Strings.MainToastDeleteUndoneFormat), Path.GetFileName(restored.RestoredPath)));
    }

    private static Window? TryGetApplicationMainWindow()
    {
        var application = Application.Current;
        if (application is null)
            return null;

        var dispatcher = application.Dispatcher;
        if (dispatcher is null ||
            dispatcher.HasShutdownStarted ||
            dispatcher.HasShutdownFinished ||
            !dispatcher.CheckAccess())
        {
            return null;
        }

        return application.MainWindow;
    }

    private void AdvanceAfterRemovedCurrent()
    {
        LoadNavigatorCurrentAfterRemoval();
    }

    private void LoadNavigatorCurrentAfterRemoval()
    {
        // The next picture can't be loaded while an export, batch or save is running. Moving the
        // path now would leave the old picture on screen under the next file's name, with Delete,
        // Rename and Rotate acting on a file nobody is looking at. So the whole step waits for
        // the operation to end.
        if (IsOperationBusy)
        {
            _removalLoadPending = true;
            RaiseCurrentPathState();
            return;
        }

        var nextPath = _nav.CurrentPath;
        if (nextPath is null) { ClearCurrentState(); return; }

        ClearPhotoMetadataOfOtherFile(nextPath);
        CurrentPath = nextPath;
        ResetPageState();
        _ = LoadCurrentWithOperationStatusAsync(
            Strings.MainOpLoadingNext,
            BuildDecodeOperationDetail(nextPath));
    }

    private void ApplyPendingRemovalLoad()
    {
        if (!_removalLoadPending)
            return;

        _removalLoadPending = false;
        if (_isDisposed)
            return;

        // The operation that just ended may have moved to another picture by itself.
        RefreshCurrentPathExists();
        if (CurrentPath is not null && !HasImage)
            LoadNavigatorCurrentAfterRemoval();
    }

    private void Rotate(double delta)
    {
        Rotation = (Rotation + delta) % 360;
    }

    private async Task ApplyRotationToFileAsync()
    {
        if (!CanApplyRotationToFile || CurrentPath is null)
            return;

        var degrees = NormalizeRotationForWriteback(Rotation);
        if (degrees == 0)
            return;

        var path = CurrentPath;
        var existingOperations = GetEnabledDisplayEditOperations(path, isArchiveBookPage: false);
        // A JPEG whose edges don't fill whole blocks turns losslessly only by losing a few edge
        // pixels. Go the remembered way at once and offer the other way in the toast.
        var canTrim = TryReadLosslessJpegRotation(degrees, out var losslessRotation) &&
            ImageExportService.TryPlanLosslessJpegRotationTrimConfirmation(
                path,
                losslessRotation,
                existingOperations,
                _jpegTranRuntime) is not null;
        var allowLosslessJpegTrim = canTrim && PrefersLosslessJpegTrim;

        var operations = existingOperations
            .Append(new EditOperation(
                Guid.NewGuid().ToString("N"),
                "rotate",
                DateTimeOffset.UtcNow,
                Enabled: true,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["degrees"] = degrees.ToString(CultureInfo.InvariantCulture)
                },
                $"Rotate {degrees} degrees"))
            .ToList();

        BeginOperationStatus(Strings.MainOpApplyingRotation, Strings.Format(nameof(Strings.MainOpDetailOverwritingFormat), Path.GetFileName(path)));
        var cancel = BeginWriteback();
        try
        {
            await YieldForOperationStatusAsync();
            var backupPath = await Task.Run(() => WritebackGuardService.EnsureBackup(path, _settings));
            var (_, droppedParts) = await Task.Run(() => ImageExportService.OverwriteWithResult(path, operations, _jpegTranRuntime, _jpegTranProcessRunner, allowLosslessJpegTrim, cancel));
            EndWriteback();
            var record = _recoveryCenter.RecordWriteback(
                path,
                Strings.MainRotationWriteback,
                Strings.Format(nameof(Strings.MainRotationWritebackDetailFormat), Path.GetFileName(path), degrees),
                backupPath);
            if (existingOperations.Count > 0)
            {
                var clearResult = _editStack.ClearMasterOperations(path);
                if (!clearResult.Success)
                    throw new IOException(clearResult.Message);
            }

            _preload.Reset();
            ShellChangeNotificationService.NotifyFileUpdated(path);
            Rotation = 0;
            var fileUpdated = LoadCurrent(startCropMode: false);
            if (canTrim)
                ToastLosslessJpegRoute(new LosslessJpegRouteEdit(path, operations, record, allowLosslessJpegTrim, IsCrop: false), droppedParts);
            else
                Toast(WithDroppedParts(fileUpdated ? Strings.MainToastRotationAppliedToFile : Strings.MainToastRotationSavedToFile, droppedParts));
        }
        catch (InPlaceEditRefusedException ex)
        {
            Toast(ex.Message);
        }
        catch (OperationCanceledException)
        {
            Toast(Strings.MainToastRotationCanceled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            ReportOperationFailure(ex, "Apply rotation to file", Strings.MainToastRotationFailed);
        }
        finally
        {
            EndWriteback();
            EndOperationStatus();
        }
    }

    private static int NormalizeRotationForWriteback(double rotation)
    {
        var degrees = ((int)Math.Round(rotation) % 360 + 360) % 360;
        return degrees is 90 or 180 or 270 ? degrees : 0;
    }

    private static bool TryReadLosslessJpegRotation(int degrees, out LosslessJpegRotation rotation)
    {
        rotation = degrees switch
        {
            90 => LosslessJpegRotation.Rotate90,
            180 => LosslessJpegRotation.Rotate180,
            270 => LosslessJpegRotation.Rotate270,
            _ => default
        };
        return degrees is 90 or 180 or 270;
    }

    private bool PrefersLosslessJpegTrim => _settings.GetBool(Keys.LosslessJpegTrimPreferred, false);

    /// <summary>
    /// A rotation or crop written to a JPEG that can go two ways: re-encoded with every pixel kept,
    /// or written losslessly after trimming the edge pixels that don't fill a whole block.
    /// </summary>
    private sealed record LosslessJpegRouteEdit(
        string Path,
        IReadOnlyList<EditOperation> Operations,
        RecoveryActionRecord Record,
        bool Trimmed,
        bool IsCrop);

    private static string WithDroppedParts(string message, string? droppedParts)
        => droppedParts is null ? message : message + Environment.NewLine + droppedParts;

    /// <summary>Says which way the edit went, with Undo and a button to do it the other way.</summary>
    private void ToastLosslessJpegRoute(LosslessJpegRouteEdit edit, string? droppedParts)
    {
        var message = (edit.IsCrop, edit.Trimmed) switch
        {
            (true, true) => Strings.MainToastCropTrimmed,
            (true, false) => Strings.MainToastCropReencoded,
            (false, true) => Strings.MainToastRotationTrimmed,
            _ => Strings.MainToastRotationReencoded
        };
        message = WithDroppedParts(message, droppedParts);

        // Without a kept copy of the original, neither Undo nor the other way is possible.
        if (!edit.Record.IsRestorable)
        {
            Toast(message);
            return;
        }

        ToastWithUndo(
            message,
            () =>
            {
                if (PutOriginalBack(edit) is { } failure)
                    Toast(failure);
                else
                    Toast(Strings.MainToastOriginalPutBack);
            },
            edit.Trimmed ? Strings.MainToastReencodeInstead : Strings.MainToastTrimInstead,
            () => _ = SwitchLosslessJpegRouteAsync(edit));
    }

    /// <summary>Puts back the copy kept before the edit. Returns why it could not, or null.</summary>
    private string? PutOriginalBack(LosslessJpegRouteEdit edit)
    {
        var restored = _recoveryCenter.Restore(edit.Record.Id);
        if (restored.Status != RecoveryRestoreStatus.Restored)
        {
            _log.LogWarning("Could not put back the original of {File}: {Message}", edit.Path, restored.Message);
            return Strings.Format(nameof(Strings.MainToastOriginalPutBackFailedFormat), restored.Message);
        }

        _preload.Reset();
        ShellChangeNotificationService.NotifyFileUpdated(edit.Path);
        if (string.Equals(CurrentPath, edit.Path, StringComparison.OrdinalIgnoreCase))
            LoadCurrent(startCropMode: false);
        return null;
    }

    /// <summary>Puts the original back and writes the same edit the other way, and remembers that way.</summary>
    private async Task SwitchLosslessJpegRouteAsync(LosslessJpegRouteEdit edit)
    {
        if (PutOriginalBack(edit) is { } failure)
        {
            Toast(failure);
            return;
        }

        var trim = !edit.Trimmed;
        BeginOperationStatus(
            edit.IsCrop ? Strings.MainOpApplyingCrop : Strings.MainOpApplyingRotation,
            Strings.Format(nameof(Strings.MainOpDetailOverwritingFormat), Path.GetFileName(edit.Path)));
        try
        {
            await YieldForOperationStatusAsync();
            var backupPath = await Task.Run(() => WritebackGuardService.EnsureBackup(edit.Path, _settings));
            var (_, droppedParts) = ImageExportService.OverwriteWithResult(edit.Path, edit.Operations, _jpegTranRuntime, _jpegTranProcessRunner, trim);
            var record = _recoveryCenter.RecordWriteback(edit.Path, edit.Record.Title, edit.Record.Description, backupPath);
            _settings.SetBool(Keys.LosslessJpegTrimPreferred, trim);
            _preload.Reset();
            ShellChangeNotificationService.NotifyFileUpdated(edit.Path);
            if (string.Equals(CurrentPath, edit.Path, StringComparison.OrdinalIgnoreCase))
                LoadCurrent(startCropMode: false);
            ToastLosslessJpegRoute(edit with { Record = record, Trimmed = trim }, droppedParts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            // The original is already back, so nothing is lost.
            ReportOperationFailure(ex, "Write the edit the other way", Strings.MainToastOtherWayFailed);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    public void StartCompareWithPath(string? secondaryPath)
    {
        if (!CanUseCompareMode || string.IsNullOrWhiteSpace(secondaryPath))
        {
            Toast(Strings.MainToastOpenBeforeCompare);
            return;
        }

        if (!TryLoadCompareImage(secondaryPath, out var image, out var normalizedPath, out var message))
        {
            ShowSecondaryStatus(
                Strings.MainSecondaryCompareUnavailable,
                message,
                SecondaryStatusToneKind.Warning,
                "\uE783");
            Toast(Strings.MainToastCompareUnavailable);
            return;
        }

        EnterCompareMode(image, normalizedPath);
    }

    public void StartCompareWithPair(string? primaryPath, string? secondaryPath)
    {
        if (string.IsNullOrWhiteSpace(primaryPath) || string.IsNullOrWhiteSpace(secondaryPath))
        {
            Toast(Strings.MainToastChooseTwoImages);
            return;
        }

        if (!string.Equals(CurrentPath, primaryPath, StringComparison.OrdinalIgnoreCase) || !HasDisplayImage)
        {
            if (!OpenPrimaryForCompare(primaryPath))
                return;
        }

        StartCompareWithPath(secondaryPath);
    }

    private void StartCompareWithNext()
    {
        var nextPath = TryGetNextComparePath();
        if (nextPath is null)
        {
            Toast(Strings.MainToastNoNextCompare);
            return;
        }

        StartCompareWithPath(nextPath);
    }

    private void StartCompareWithPickedFile()
    {
        var path = _pickCompareFile();
        if (!string.IsNullOrWhiteSpace(path))
            StartCompareWithPath(path);
    }

    private string? TryGetNextComparePath()
    {
        if (_nav.Count < 2 || _nav.CurrentIndex < 0)
            return null;

        var nextIndex = (_nav.CurrentIndex + 1) % _nav.Count;
        var nextPath = _nav.Files[nextIndex];
        return string.Equals(nextPath, CurrentPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : nextPath;
    }

    private bool OpenPrimaryForCompare(string primaryPath)
    {
        if (!TryPrepareOpenFile(primaryPath, out var resumedArchivePage))
            return false;

        var loaded = LoadCurrent(startCropMode: false);
        CompletePreparedOpenFile(_nav.CurrentPath ?? primaryPath, resumedArchivePage, loaded);
        if (!loaded || !HasDisplayImage)
        {
            Toast(Strings.MainToastCompareOpenFailed);
            return false;
        }

        return true;
    }

    private void EnterCompareMode(ImageSource image, string path)
    {
        IsPinnedOverlayMode = false;
        IsGalleryOpen = false;
        IsInspectorMode = false;
        IsSelectionMode = false;
        IsCropMode = false;
        _ocrWorkflow.Clear(cancelExtraction: true);
        IsExposureBrushMode = false;
        IsRedEyeCorrectionMode = false;
        IsRetouchMode = false;
        ClearInspectorState();
        ClearCanvasSelection();
        ClearCropSelection();
        ClearExposureBrushStrokes(showToast: false);
        ClearRedEyeCorrectionMarks(showToast: false);
        ClearRetouchState(showToast: false);

        CompareImage = image;
        ComparePath = path;
        IsCompareMode = true;
        ClearSecondaryStatus();
        Toast(Strings.MainToastCompareModeOn);
    }

    private bool TryLoadCompareImage(
        string path,
        out ImageSource image,
        out string normalizedPath,
        out string message)
    {
        image = null!;
        normalizedPath = string.Empty;
        message = string.Empty;

        try
        {
            normalizedPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            message = Strings.MainComparePathInvalid;
            return false;
        }

        if (!File.Exists(normalizedPath))
        {
            message = Strings.MainCompareFileGone;
            return false;
        }

        if (!SupportedImageFormats.IsSupported(normalizedPath))
        {
            message = Strings.Format(nameof(Strings.MainCompareUnsupportedFormat), FormatExtensionForMessage(Path.GetExtension(normalizedPath)));
            return false;
        }

        if (string.Equals(normalizedPath, CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            message = Strings.MainCompareSameFile;
            return false;
        }

        try
        {
            var isArchiveBookPage = SupportedImageFormats.IsArchive(normalizedPath);
            var editOperations = GetEnabledDisplayEditOperations(normalizedPath, isArchiveBookPage);
            // A RAW with a develop step is developed from its sensor data, as the main view does.
            var result = RawDevelopService.TryLoad(normalizedPath, editOperations) ?? ImageLoader.Load(normalizedPath);
            var display = ApplyArchiveDisplayFilters(result.Image, isArchiveBookPage, ArchiveOldScanFilterEnabled);
            if (editOperations.Count > 0 && display is BitmapSource bitmap)
                display = ImageExportService.RenderPreview(bitmap, editOperations, normalizedPath);

            image = display;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            _log.LogWarning(ex, "Could not decode compare image {Path}", normalizedPath);
            message = $"{Strings.MainToastCompareOpenFailed}. {Strings.MainFailureSeeDiagnostics}";
            return false;
        }
    }

    private void SwapComparePair()
    {
        if (!CanSwapComparePair || CurrentPath is null || ComparePath is null)
            return;

        var oldPrimary = CurrentPath;
        var oldSecondary = ComparePath;
        var keepOverlay = IsCompareOverlayMode;
        if (!OpenPrimaryForCompare(oldSecondary))
            return;

        if (!TryLoadCompareImage(oldPrimary, out var image, out var normalizedPath, out var message))
        {
            ShowSecondaryStatus(Strings.MainToastCompareSwapFailed, message, SecondaryStatusToneKind.Warning, "\uE783");
            ClearCompareMode(showToast: false);
            Toast(Strings.MainToastCompareSwapFailed);
            return;
        }

        CompareImage = image;
        ComparePath = normalizedPath;
        IsCompareMode = true;
        IsCompareOverlayMode = keepOverlay;
        Toast(Strings.MainToastCompareSwapped);
    }

    private void AdjustCompareOverlayOpacity(double delta)
    {
        CompareOverlayOpacity += delta;
        Toast(Strings.Format(nameof(Strings.MainToastCompareOpacityFormat), CompareOverlayOpacityText));
    }

    private void ClearCompareMode(bool showToast)
    {
        var wasActive = IsCompareMode || CompareImage is not null || ComparePath is not null;
        IsCompareMode = false;
        CompareImage = null;
        ComparePath = null;
        IsCompareOverlayMode = false;
        if (showToast && wasActive)
            Toast(Strings.MainToastCompareModeOff);
    }

    private void RaiseCompareState()
    {
        Raise(nameof(CanUseCompareMode));
        Raise(nameof(CanStartCompareWithNext));
        Raise(nameof(CanSwapComparePair));
        Raise(nameof(ShowCompareMode));
        Raise(nameof(ShowArchiveContinuousReader));
        Raise(nameof(ShowPrimaryImageCanvas));
        Raise(nameof(CompareModeText));
        Raise(nameof(CompareLayoutText));
        Raise(nameof(CompareLayoutToggleText));
        Raise(nameof(CompareOverlayOpacityText));
        Raise(nameof(ComparePrimaryFileName));
        Raise(nameof(CompareSecondaryFileName));
        Raise(nameof(CompareStatusText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseImageToolState()
    {
        Raise(nameof(CanUseInspector));
        Raise(nameof(CanUseSelection));
        Raise(nameof(CanUseCrop));
        Raise(nameof(CurrentFormatSupportsCrop));
        Raise(nameof(CanApplyRotationToFile));
        Raise(nameof(CanUseExposureBrush));
        Raise(nameof(CanUseRedEyeCorrection));
        Raise(nameof(CanUseRetouch));
        Raise(nameof(CanUseOverlayMode));
        CommandManager.InvalidateRequerySuggested();
    }

    public void SetOverlayExitHotKeyAvailable(bool available)
    {
        if (!Set(ref _overlayExitHotKeyAvailable, available))
            return;

        Raise(nameof(OverlayExitText));
        Raise(nameof(OverlayStatusText));
        if (!available && IsOverlayClickThrough)
        {
            _isOverlayClickThrough = false;
            Raise(nameof(IsOverlayClickThrough));
            Raise(nameof(OverlayClickThroughText));
            Toast(Strings.MainToastClickThroughDisabled);
        }
    }

    private void ExitOverlayMode()
    {
        IsPinnedOverlayMode = false;
    }

    private void RaiseOverlayState()
    {
        Raise(nameof(IsPinnedOverlayMode));
        Raise(nameof(CanUseOverlayMode));
        Raise(nameof(ShowOverlayBanner));
        Raise(nameof(OverlayModeText));
        Raise(nameof(OverlayToggleText));
        Raise(nameof(OverlayClickThroughText));
        Raise(nameof(OverlayOpacityText));
        Raise(nameof(OverlayExitText));
        Raise(nameof(OverlayStatusText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RefreshAnimationWorkbench(AnimationSequence? sequence)
    {
        _animationTimer.Stop();
        _animationCompletedLoops = 0;
        if (_isAnimationPlaying)
        {
            _isAnimationPlaying = false;
            Raise(nameof(IsAnimationPlaying));
            Raise(nameof(AnimationPlaybackText));
        }

        AnimationFrames.Clear();
        _currentAnimationFrameIndex = 0;

        if (sequence is { Frames.Count: >= 2 })
        {
            for (var i = 0; i < sequence.Frames.Count; i++)
            {
                AnimationFrames.Add(new AnimationFrameItem(
                    i,
                    sequence.Frames[i],
                    AnimationWorkbenchService.FormatDelay(sequence.Delays[i]),
                    AnimationWorkbenchService.FormatTimestamp(sequence.Delays, i)));
            }
        }

        UpdateAnimationTimelineSelection();
        RaiseAnimationFrameState();
        IsAnimationPlaying = sequence is { Frames.Count: >= 2 };
        CommandManager.InvalidateRequerySuggested();
    }

    private void SelectAnimationFrame(int index, bool pause)
    {
        if (!IsAnimated)
        {
            if (_currentAnimationFrameIndex != 0)
            {
                _currentAnimationFrameIndex = 0;
                RaiseAnimationFrameState();
            }
            return;
        }

        var clamped = AnimationWorkbenchService.ClampFrameIndex(CurrentAnimation, index);
        if (pause)
            IsAnimationPlaying = false;

        if (!Set(ref _currentAnimationFrameIndex, clamped))
        {
            UpdateAnimationTimelineSelection();
            return;
        }

        _animationCompletedLoops = 0;
        UpdateAnimationTimelineSelection();
        RaiseAnimationFrameState();
        if (IsAnimationPlaying)
            RestartAnimationTimer();
    }

    private void ToggleAnimationPlayback()
    {
        IsAnimationPlaying = !IsAnimationPlaying;
    }

    private void StepAnimationFrame(int delta)
    {
        if (!IsAnimated)
            return;

        IsAnimationPlaying = false;
        var count = CurrentAnimation!.Frames.Count;
        SelectAnimationFrame((CurrentAnimationFrameIndex + delta + count) % count, pause: false);
    }

    private void AdvanceAnimationFromTimer()
    {
        if (!IsAnimationPlaying || CurrentAnimation is not { Frames.Count: >= 2 } sequence)
        {
            IsAnimationPlaying = false;
            return;
        }

        // The clock says which frame is due now, so a slow draw or the timer's coarse ticks skip
        // a frame instead of stretching the whole animation.
        var step = _animationClock.Advance(
            CurrentAnimationFrameIndex,
            sequence.Frames.Count,
            index => AnimationDelay(sequence, index),
            sequence.LoopCount,
            _animationCompletedLoops);
        if (step.Ended)
        {
            SelectAnimationFrame(sequence.Frames.Count - 1, pause: false);
            IsAnimationPlaying = false;
            return;
        }

        _animationCompletedLoops = step.CompletedLoops;
        var clamped = AnimationWorkbenchService.ClampFrameIndex(sequence, step.Frame);
        if (Set(ref _currentAnimationFrameIndex, clamped))
        {
            UpdateAnimationTimelineSelection();
            RaiseAnimationFrameState();
        }
        _animationTimer.Interval = step.Wait;
    }

    private TimeSpan AnimationDelay(AnimationSequence sequence, int index)
        => AnimationWorkbenchService.DelayForSpeed(sequence.Delays[index], AnimationPlaybackSpeed);

    private void RestartAnimationTimer()
    {
        _animationTimer.Stop();
        if (!IsAnimationPlaying || CurrentAnimation is not { Frames.Count: >= 2 } sequence)
            return;

        var index = AnimationWorkbenchService.ClampFrameIndex(sequence, CurrentAnimationFrameIndex);
        _animationTimer.Interval = _animationClock.Start(AnimationDelay(sequence, index));
        _animationTimer.Start();
    }

    private void SetAnimationFrameFromParameter(object? parameter)
    {
        if (TryGetAnimationFrameIndex(parameter, out var index))
            SelectAnimationFrame(index, pause: true);
    }

    private bool CanSetAnimationFrameFromParameter(object? parameter)
        => IsAnimated && TryGetAnimationFrameIndex(parameter, out var index)
           && index >= 0
           && index < CurrentAnimation!.Frames.Count;

    private static bool TryGetAnimationFrameIndex(object? parameter, out int index)
    {
        switch (parameter)
        {
            case int i:
                index = i;
                return true;
            case double d:
                index = (int)Math.Round(d);
                return true;
            case AnimationFrameItem item:
                index = item.Index;
                return true;
            case string text when int.TryParse(text, out var parsed):
                index = parsed;
                return true;
            default:
                index = -1;
                return false;
        }
    }

    private void CopyAnimationFrame()
    {
        if (SelectedAnimationFrame is not { } frame)
            return;

        try
        {
            ClipboardService.SetImage(frame);
            Toast(Strings.Format(nameof(Strings.MainToastCopiedFormat), SelectedAnimationFrameText));
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Copy animation frame", Strings.MainSecondaryCopyFailed);
        }
    }

    private async Task ExportAnimationFrameAsync()
    {
        if (SelectedAnimationFrame is not { } frame || CurrentPath is null)
            return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.MainDialogExportFrame,
            FileName = AnimationWorkbenchService.CreateDefaultFrameExportFileName(CurrentPath, CurrentAnimationFrameIndex),
            Filter = "PNG image|*.png",
            DefaultExt = "png",
            AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(CurrentPath),
        };
        if (dialog.ShowDialog() != true)
            return;

        BeginOperationStatus(Strings.MainOpExportingFrame, Strings.Format(nameof(Strings.MainOpDetailExportFrameFormat), SelectedAnimationFrameText, Path.GetFileName(dialog.FileName)));
        try
        {
            await YieldForOperationStatusAsync();
            AnimationWorkbenchService.SaveFramePng(frame, dialog.FileName);
            Toast(Strings.Format(nameof(Strings.MainToastExportedFormat), SelectedAnimationFrameText));
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Export animation frame", Strings.MainToastExportFailed);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    public bool TryCreateAnimationFrameDragFile(out string path)
    {
        path = "";
        if (SelectedAnimationFrame is not { } frame)
            return false;

        try
        {
            path = AnimationWorkbenchService.SaveFrameToTemp(frame, CurrentPath, CurrentAnimationFrameIndex);
            return true;
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Prepare animation frame drag", Strings.MainToastFrameDragFailed);
            return false;
        }
    }

    private void UpdateAnimationTimelineSelection()
    {
        for (var i = 0; i < AnimationFrames.Count; i++)
            AnimationFrames[i].IsSelected = i == CurrentAnimationFrameIndex;
    }

    private void RaiseAnimationFrameState()
    {
        Raise(nameof(CurrentAnimationFrameIndex));
        Raise(nameof(AnimationScrubberValue));
        Raise(nameof(AnimationFrameSliderMaximum));
        Raise(nameof(CanStepAnimationFrame));
        Raise(nameof(SelectedAnimationFrame));
        Raise(nameof(SelectedAnimationFrameText));
        Raise(nameof(SelectedAnimationFrameDelayText));
        Raise(nameof(SelectedAnimationTimestampText));
        Raise(nameof(AnimationWorkbenchStatusText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseAnimationWorkbenchState()
    {
        Raise(nameof(AnimationFrameSliderMaximum));
        Raise(nameof(CanStepAnimationFrame));
        Raise(nameof(AnimationPlaybackText));
        Raise(nameof(AnimationPlaybackSpeedText));
        Raise(nameof(AnimationWorkbenchStatusText));
    }

    public void UpdateInspectorSample(PixelSample? sample)
    {
        _inspectorSample = sample;
        InspectorStatusText = sample is null
            ? Strings.MainInspectorOutside
            : sample.Summary;
        RaiseInspectorSampleState();
    }

    // RD-07: live pixel readout surfaced in the (opt-in) metadata HUD while hovering the image.
    private string? _hoverPixelText;
    public string? HoverPixelText
    {
        get => _hoverPixelText;
        private set => Set(ref _hoverPixelText, value);
    }

    public void UpdateHoverPixel(PixelSample? sample)
        => HoverPixelText = sample is null
            ? null
            : $"{sample.CoordinateText}  ·  {sample.Hex}  ·  {sample.Rgb}";

    public void UpdateInspectorSelection(PixelSelection? selection)
    {
        _inspectorSelection = selection;
        if (selection.HasValue)
            InspectorStatusText = Strings.Format(nameof(Strings.MainInspectorMeasuredFormat), selection.Value.DisplayText);
        RaiseInspectorSelectionState();
    }

    public void ClearInspectorSelection()
    {
        _inspectorSelection = null;
        InspectorStatusText = HasInspectorSample
            ? _inspectorSample!.Summary
            : Strings.MainInspectorMoveToSample;
        RaiseInspectorSelectionState();
    }

    private void ClearInspectorState()
    {
        _inspectorSample = null;
        _inspectorSelection = null;
        _measureFirstPoint = null;
        IsMeasuringByClicks = false;
        InspectorStatusText = IsInspectorMode
            ? Strings.MainInspectorReady
            : Strings.MainInspectorDefault;
        RaiseInspectorSampleState();
        RaiseInspectorSelectionState();
    }

    public void UpdateCanvasSelection(PixelSelection? selection)
    {
        CanvasSelection = ImageSelectionService.Normalize(selection, PixelWidth, PixelHeight);
        SelectionStatusText = CanvasSelection is { } value
            ? Strings.Format(nameof(Strings.MainSelectionReadyFormat), value.DisplayText)
            : Strings.MainInspectorOutside;
    }

    public void UpdateCanvasSelection(PixelCoordinate anchor, PixelCoordinate current)
    {
        CanvasSelection = ImageSelectionService.CreateSelection(anchor, current, PixelWidth, PixelHeight);
        SelectionStatusText = CanvasSelection is { } value
            ? Strings.Format(nameof(Strings.MainSelectionReadyFormat), value.DisplayText)
            : Strings.MainInspectorOutside;
    }

    public void ClearCanvasSelection()
    {
        CanvasSelection = null;
        SelectionStatusText = IsSelectionMode
            ? Strings.MainSelectionModeReady
            : Strings.MainSelectPaused;
    }

    public void UpdateCropSelection(PixelSelection? selection)
    {
        CropSelection = CropSelectionService.Normalize(selection, PixelWidth, PixelHeight);
        CropStatusText = CropSelection is { } crop
            ? Strings.Format(nameof(Strings.MainCropSelectedFormat), crop.DisplayText, CropAspectText)
            : Strings.MainInspectorOutside;
    }

    public void UpdateCropSelection(PixelCoordinate anchor, PixelCoordinate current)
    {
        if (EffectiveCropAspectPreset is not { } aspect)
        {
            CropSelection = null;
            CropStatusText = Strings.MainCropCustomAspectError;
            return;
        }

        CropSelection = CropSelectionService.CreateSelection(anchor, current, aspect, PixelWidth, PixelHeight);
        CropStatusText = CropSelection is { } crop
            ? Strings.Format(nameof(Strings.MainCropSelectedFormat), crop.DisplayText, CropAspectText)
            : Strings.MainInspectorOutside;
    }

    public void ClearCropSelection()
    {
        CropSelection = null;
        CropStatusText = IsCropMode
            ? Strings.MainCropFreehandReady
            : Strings.MainCropPaused;
    }

    public void AddExposureBrushStroke(PixelCoordinate coordinate)
    {
        if (!IsExposureBrushMode || !CanUseExposureBrush || PixelWidth <= 0 || PixelHeight <= 0)
            return;

        var stroke = LocalExposureBrushService.NormalizeStroke(
            coordinate,
            ExposureBrushRadius,
            ExposureBrushSignedStrength,
            PixelWidth,
            PixelHeight);

        if (ExposureBrushStrokes.Count > 0)
        {
            var previous = ExposureBrushStrokes[ExposureBrushStrokes.Count - 1];
            var dx = previous.X - stroke.X;
            var dy = previous.Y - stroke.Y;
            var minimumSpacing = Math.Max(2, stroke.Radius * 0.18);
            if ((dx * dx) + (dy * dy) < minimumSpacing * minimumSpacing)
                return;
        }

        ExposureBrushStrokes.Add(stroke);
        ExposureBrushStatusText = Strings.Format(nameof(Strings.MainExposureStrokeAtFormat), stroke.IsDodge ? Strings.MainExposureDodgeText : Strings.MainExposureBurnText, stroke.X, stroke.Y);
        RaiseExposureBrushStrokeState();
    }

    public void AddRedEyeCorrectionMark(PixelCoordinate coordinate)
    {
        if (!IsRedEyeCorrectionMode || !CanUseRedEyeCorrection || PixelWidth <= 0 || PixelHeight <= 0)
            return;

        var mark = RedEyeCorrectionService.NormalizeMark(
            coordinate,
            RedEyeCorrectionRadius,
            RedEyeCorrectionNormalizedStrength,
            RedEyeCorrectionNormalizedThreshold,
            PixelWidth,
            PixelHeight);

        if (RedEyeCorrectionMarks.Count > 0)
        {
            var previous = RedEyeCorrectionMarks[RedEyeCorrectionMarks.Count - 1];
            var dx = previous.X - mark.X;
            var dy = previous.Y - mark.Y;
            var minimumSpacing = Math.Max(2, mark.Radius * 0.3);
            if ((dx * dx) + (dy * dy) < minimumSpacing * minimumSpacing)
                return;
        }

        RedEyeCorrectionMarks.Add(mark);
        RedEyeCorrectionStatusText = RedEyeCorrectionMarks.Count == 1
            ? Strings.Format(nameof(Strings.MainRedEyeMarkOneFormat), mark.X, mark.Y)
            : Strings.Format(nameof(Strings.MainRedEyeMarkManyFormat), mark.X, mark.Y, RedEyeCorrectionMarks.Count);
        RaiseRedEyeCorrectionMarkState();
    }

    public void BeginRetouchStroke(PixelCoordinate coordinate, bool pickSource)
    {
        if (!IsRetouchMode || !CanUseRetouch || PixelWidth <= 0 || PixelHeight <= 0)
            return;

        if (pickSource || _retouchSource is null)
        {
            _retouchSource = coordinate;
            _retouchStrokeSourceAnchor = null;
            _retouchStrokeTargetAnchor = null;
            RetouchStatusText = Strings.Format(nameof(Strings.MainRetouchSourcePickedFormat), coordinate.X, coordinate.Y);
            RaiseRetouchSourceState();
            return;
        }

        _retouchStrokeSourceAnchor = _retouchSource;
        _retouchStrokeTargetAnchor = coordinate;
        AddRetouchStroke(coordinate);
    }

    public void UpdateRetouchStroke(PixelCoordinate coordinate)
    {
        if (!IsRetouchMode || _retouchStrokeSourceAnchor is null || _retouchStrokeTargetAnchor is null)
            return;

        AddRetouchStroke(coordinate);
    }

    public void EndRetouchStroke(PixelCoordinate coordinate)
    {
        if (_retouchStrokeSourceAnchor is not null && _retouchStrokeTargetAnchor is not null)
            AddRetouchStroke(coordinate);

        _retouchStrokeSourceAnchor = null;
        _retouchStrokeTargetAnchor = null;
    }

    internal void CancelActiveRetouchStroke()
    {
        _retouchStrokeSourceAnchor = null;
        _retouchStrokeTargetAnchor = null;
    }

    private void AddRetouchStroke(PixelCoordinate target)
    {
        if (_retouchStrokeSourceAnchor is not { } sourceAnchor || _retouchStrokeTargetAnchor is not { } targetAnchor)
            return;

        var source = new PixelCoordinate(
            sourceAnchor.X + target.X - targetAnchor.X,
            sourceAnchor.Y + target.Y - targetAnchor.Y);
        var stroke = RetouchBrushService.NormalizeStroke(
            source,
            target,
            RetouchRadius,
            RetouchNormalizedStrength,
            IsRetouchHealing,
            PixelWidth,
            PixelHeight);

        if (RetouchStrokes.Count > 0)
        {
            var previous = RetouchStrokes[RetouchStrokes.Count - 1];
            var dx = previous.TargetX - stroke.TargetX;
            var dy = previous.TargetY - stroke.TargetY;
            var minimumSpacing = Math.Max(2, stroke.Radius * 0.28);
            if ((dx * dx) + (dy * dy) < minimumSpacing * minimumSpacing)
                return;
        }

        RetouchStrokes.Add(stroke);
        RetouchStatusText = Strings.Format(nameof(Strings.MainRetouchStrokeAddedFormat), stroke.Heal ? Strings.MainUiHeal : Strings.MainUiClone);
        RaiseRetouchStrokeState();
    }

    private CropAspectPreset? EffectiveCropAspectPreset
    {
        get
        {
            if (!ShowCustomCropAspect)
                return SelectedCropAspectPreset;

            if (!int.TryParse(CustomCropAspectWidth, out var width) ||
                !int.TryParse(CustomCropAspectHeight, out var height) ||
                width <= 0 ||
                height <= 0)
            {
                return null;
            }

            return new CropAspectPreset(
                CropSelectionService.CustomAspectPresetId,
                $"{width}:{height}",
                Strings.Format(nameof(Strings.MainCropCustomAspectFormat), width, height),
                width,
                height);
        }
    }

    private void SetCropAspectPreset(object? parameter)
    {
        var id = parameter switch
        {
            CropAspectPreset preset => preset.Id,
            string value => value,
            _ => null
        };

        if (CropSelectionService.FindAspectPreset(id) is { } selectedPreset)
            SelectedCropAspectPreset = selectedPreset;
    }

    private async Task ApplyCropSelectionAsync()
    {
        if (!CanApplyCrop || CurrentPath is null)
            return;

        // Straightened with no crop drawn keeps the whole straightened frame.
        var straighten = StraightenDegrees;
        var crop = CropSelection ?? new PixelSelection(0, 0, PixelWidth, PixelHeight);
        var path = CurrentPath;
        var existingOperations = GetEnabledDisplayEditOperations(path, isArchiveBookPage: false);
        // See ApplyRotationToFileAsync: go the remembered way and offer the other in the toast.
        var canTrim = straighten == 0 && ImageExportService.TryPlanLosslessJpegCropTrimConfirmation(
            path,
            crop,
            PixelWidth,
            PixelHeight,
            existingOperations,
            _jpegTranRuntime) is not null;
        var allowLosslessJpegTrim = canTrim && PrefersLosslessJpegTrim;

        var operations = existingOperations.ToList();
        var kept = crop;
        if (straighten != 0)
        {
            operations.Add(new EditOperation(
                Guid.NewGuid().ToString("N"),
                "straighten",
                DateTimeOffset.UtcNow,
                Enabled: true,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["degrees"] = straighten.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                },
                $"Straighten {straighten.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} degrees"));
            kept = StraightenGeometry.ToKept(crop, PixelWidth, PixelHeight, straighten);
        }

        operations.Add(new EditOperation(
            Guid.NewGuid().ToString("N"),
            "crop",
            DateTimeOffset.UtcNow,
            Enabled: true,
            CropSelectionService.ToEditParameters(kept),
            $"Crop {kept.Width}x{kept.Height} at {kept.X},{kept.Y}"));

        BeginOperationStatus(Strings.MainOpApplyingCrop, Strings.Format(nameof(Strings.MainOpDetailOverwritingFormat), Path.GetFileName(path)));
        var cancel = BeginWriteback();
        try
        {
            await YieldForOperationStatusAsync();
            var backupPath = await Task.Run(() => WritebackGuardService.EnsureBackup(path, _settings));
            var (_, droppedParts) = await Task.Run(() => ImageExportService.OverwriteWithResult(path, operations, _jpegTranRuntime, _jpegTranProcessRunner, allowLosslessJpegTrim, cancel));
            EndWriteback();
            var record = _recoveryCenter.RecordWriteback(
                path,
                Strings.MainCropWriteback,
                Strings.Format(nameof(Strings.MainCropWritebackDetailFormat), Path.GetFileName(path), crop.Width, crop.Height, crop.X, crop.Y),
                backupPath);
            if (existingOperations.Count > 0)
            {
                var clearResult = _editStack.ClearMasterOperations(path);
                if (!clearResult.Success)
                    throw new IOException(clearResult.Message);
            }

            _preload.Reset();
            ShellChangeNotificationService.NotifyFileUpdated(path);
            var fileUpdated = LoadCurrent(startCropMode: false);
            IsCropMode = false;
            ClearCropSelection();

            if (canTrim)
                ToastLosslessJpegRoute(new LosslessJpegRouteEdit(path, operations, record, allowLosslessJpegTrim, IsCrop: true), droppedParts);
            else
                Toast(WithDroppedParts(fileUpdated ? Strings.MainToastCropAppliedToFile : Strings.MainToastCropSavedToFile, droppedParts));
        }
        catch (InPlaceEditRefusedException ex)
        {
            CropStatusText = ex.Message;
            Toast(ex.Message);
        }
        catch (OperationCanceledException)
        {
            CropStatusText = Strings.MainCropCanceledStatus;
            Toast(Strings.MainToastCropCanceled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            CropStatusText = Strings.MainToastCropFailed;
            ReportOperationFailure(ex, "Apply crop to file", Strings.MainToastCropFailed);
        }
        finally
        {
            EndWriteback();
            EndOperationStatus();
        }
    }

    private void OpenResizeDialog()
    {
        if (!CanUseResize || CurrentPath is null || PixelWidth <= 0 || PixelHeight <= 0)
            return;

        var dialog = new Images.ResizeDialogWindow(PixelWidth, PixelHeight)
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (dialog.ShowDialog() != true || dialog.Result is not { } plan)
            return;

        var result = _editStack.AppendOperation(CurrentPath, "resize", plan.ToEditParameters(), plan.Label);
        if (result.Success)
        {
            Toast(Strings.Format(nameof(Strings.MainToastResizeAddedFormat), plan.OutputWidth, plan.OutputHeight));
            ShowEdits(CurrentPath);
        }
        else
        {
            _log.LogWarning("Resize edit-stack update failed: {Message}", result.Message);
            Toast(Strings.MainToastResizeFailed);
        }
    }

    private void OpenAdjustments()
    {
        if (!CanUseAdjustments || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var window = new Images.AdjustmentsWindow(
            imagePath,
            plan => ApplyAdjustment(imagePath, plan),
            RawDevelopService.FindPlan(GetEnabledDisplayEditOperations(imagePath, isArchiveBookPage: false)),
            develop => ApplyRawDevelop(imagePath, develop))
        {
            Owner = TryGetApplicationMainWindow()
        };

        window.Show();
    }

    internal void ApplyAdjustment(string imagePath, ImageAdjustmentPlan plan)
    {
        if (!File.Exists(imagePath))
        {
            Toast(Strings.MainToastAdjustmentUnavailable);
            return;
        }

        var result = _editStack.AppendOperation(imagePath, "adjust", plan.ToEditParameters(), plan.Label);
        if (result.Success)
        {
            Toast(Strings.MainToastAdjustmentAdded);
            ShowEdits(imagePath);
        }
        else
        {
            _log.LogWarning("Adjustment edit-stack update failed: {Message}", result.Message);
            Toast(Strings.MainToastAdjustmentFailed);
        }
    }

    internal void ApplyRawDevelop(string imagePath, RawDevelopPlan develop)
    {
        if (!File.Exists(imagePath))
        {
            Toast(Strings.MainToastAdjustmentUnavailable);
            return;
        }

        var result = _editStack.SetDevelopStep(imagePath, develop);
        if (result.Success)
        {
            Toast(Strings.MainToastDevelopSaved);
            ShowEdits(imagePath);
        }
        else
        {
            _log.LogWarning("RAW develop edit-stack update failed: {Message}", result.Message);
            Toast(Strings.MainToastDevelopFailed);
        }
    }

    // Edits are drawn when a picture loads, so the open picture loads again to show one just saved.
    private void ShowEdits(string? imagePath)
    {
        if (imagePath is not null && string.Equals(imagePath, CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            _editsChangedPath = imagePath;
            _ = ReloadCurrentPreservingViewStateAsync(resetPreload: false);
        }
    }

    // The picture whose saved edits just changed. Its tile follows once it has loaded again.
    private string? _editsChangedPath;

    /// <summary>
    /// A picture's tile shows it the way the viewer does. With saved edits that is the open picture,
    /// which becomes the tile; once the edits are gone the tile goes back to the file's thumbnail.
    /// </summary>
    private void ShowEditsOnTile(string path, bool hasEdits)
    {
        var editsChanged = string.Equals(_editsChangedPath, path, StringComparison.OrdinalIgnoreCase);
        _editsChangedPath = null;
        if (hasEdits && PageIndex == 0 && CurrentTilePyramid is null && _rawImage is BitmapSource { IsFrozen: true } edited)
            _folderPreview.UseEditedPicture(path, edited);
        else if (editsChanged)
            _folderPreview.UseEditedPicture(path, null);
    }

    private void OpenEffects()
    {
        if (!CanUseEffects || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var window = new Images.EffectsWindow(
            imagePath,
            plan =>
            {
                if (!File.Exists(imagePath))
                {
                    Toast(Strings.MainToastEffectsUnavailable);
                    return;
                }

                var result = _editStack.AppendOperation(imagePath, "effects", plan.ToEditParameters(), plan.Label);
                if (result.Success)
                {
                    Toast(Strings.MainToastEffectsAdded);
                    ShowEdits(imagePath);
                }
                else
                {
                    _log.LogWarning("Effects edit-stack update failed: {Message}", result.Message);
                    Toast(Strings.MainToastEffectsFailed);
                }
            })
        {
            Owner = TryGetApplicationMainWindow()
        };

        window.Show();
    }

    // V70-03: an 8BF filter runs on the picture with its edits; the result is kept and added as a "filter" step.
    private void OpenFilterPlugins()
    {
        if (!CanUseEffects || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var window = new Images.FilterPluginsWindow((filter, owner, token) => ApplyFilterPluginAsync(imagePath, filter, owner, token))
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Show();
    }

    // V100-03: the gallery's selected photos go to Hugin; the panorama is saved beside the first and opened.
    private void StitchPanorama() => OpenHuginJob(Images.HuginJob.Panorama(), Strings.MainToastPanoramaSelect);

    // V100-04: a bracketed set from the gallery's selection is aligned and fused into one 16-bit TIFF.
    private void MergeExposures() => OpenHuginJob(Images.HuginJob.Fusion(), Strings.MainToastFusionSelect);

    private void OpenHuginJob(Images.HuginJob job, string selectFirst)
    {
        var picked = (SelectedGalleryPaths?.Invoke() ?? [])
            .Where(path => !SupportedImageFormats.IsArchive(path))
            .ToList();
        if (picked.Count < 2)
        {
            Toast(selectFirst);
            return;
        }

        var window = new Images.HuginWindow(job, picked, OpenFile)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Show();
    }

    // V70-02: G'MIC filters run through the gmic.exe the user picked; the result is kept and added as a "filter" step.
    private void OpenGmicFilters()
    {
        if (!CanUseEffects || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var session = new GmicFilterSession(imagePath, _editStack, () => SettingsService.Instance.GetString(Keys.GmicPath), FilterPluginService.ResultFolder);
        session.Applied += () => ShowEdits(imagePath);
        session.WarmUp(session.Closing);
        var window = new Images.GmicFiltersWindow(session.PreviewAsync, session.ApplyAsync)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Closed += (_, _) => session.Dispose();
        window.Show();
    }

    private async Task<FilterRunResult> ApplyFilterPluginAsync(string imagePath, FilterPlugin filter, IntPtr owner, CancellationToken cancellationToken)
    {
        if (!File.Exists(imagePath) || FilterPluginService.ResultFolder is not { } results)
            return new FilterRunResult(FilterRunStatus.Failed, Strings.MainToastEffectsUnavailable);

        var work = Path.Combine(Path.GetTempPath(), "Images", "filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var export = await Task.Run(() => _editStack.Export(imagePath, Path.Combine(work, "input.png"), cancellationToken: cancellationToken), cancellationToken);
            if (!export.Success)
                return new FilterRunResult(FilterRunStatus.Failed, export.Message);

            var output = Path.Combine(work, "output.png");
            var result = await Task.Run(() => FilterPluginService.Run(filter, export.OutputPath, output, owner, cancellationToken: cancellationToken), cancellationToken);
            if (result.Status != FilterRunStatus.Applied)
                return result;

            var name = Guid.NewGuid().ToString("N") + ".png";
            File.Move(output, Path.Combine(results, name));
            var added = _editStack.AppendOperation(
                imagePath,
                FilterPluginService.OperationKind,
                FilterPluginService.ToEditParameters(filter, name),
                Strings.Format(nameof(Strings.FilterPluginsStepLabelFormat), filter.Title));
            if (!added.Success)
                return new FilterRunResult(FilterRunStatus.Failed, added.Message);

            ShowEdits(imagePath);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "The 8BF filter {Filter} could not be applied to {Path}", filter.Title, imagePath);
            return new FilterRunResult(FilterRunStatus.Failed, ex.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug(ex, "Could not remove the filter work folder {Folder}", work);
            }
        }
    }

    private void ApplyAutoEnhance()
    {
        if (!CanUseAutoEnhance || CurrentPath is null)
            return;

        var result = _editStack.AppendOperation(
            CurrentPath,
            "auto-enhance",
            ImageAutoEnhancePlan.Balanced.ToEditParameters(),
            ImageAutoEnhancePlan.Balanced.Label);

        if (result.Success)
        {
            Toast(Strings.MainToastAutoEnhanceAdded);
            ShowEdits(CurrentPath);
        }
        else
        {
            _log.LogWarning("Auto-enhance edit-stack update failed: {Message}", result.Message);
            Toast(Strings.MainToastAutoEnhanceFailed);
        }
    }

    private void OpenAnnotations()
    {
        if (!CanUseAnnotations || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var window = new Images.AnnotationsWindow(
            imagePath,
            plan =>
            {
                if (!File.Exists(imagePath))
                {
                    Toast(Strings.MainToastAnnotationsUnavailable);
                    return;
                }

                var result = _editStack.AppendOperation(imagePath, "annotation", plan.ToEditParameters(), plan.Label);
                if (result.Success)
                {
                    Toast(Strings.MainToastAnnotationsAdded);
                    ShowEdits(imagePath);
                }
                else
                {
                    _log.LogWarning("Annotation edit-stack update failed: {Message}", result.Message);
                    Toast(Strings.MainToastAnnotationsFailed);
                }
            })
        {
            Owner = TryGetApplicationMainWindow()
        };

        window.Show();
    }

    private void OpenPerspective()
    {
        if (!CanUsePerspective || CurrentPath is null)
            return;

        var imagePath = CurrentPath;
        var window = new Images.PerspectiveCorrectionWindow(
            imagePath,
            plan =>
            {
                if (!File.Exists(imagePath))
                {
                    Toast(Strings.MainToastPerspectiveUnavailable);
                    return;
                }

                var result = _editStack.AppendOperation(imagePath, "perspective", plan.ToEditParameters(), plan.Label);
                if (result.Success)
                {
                    Toast(Strings.MainToastPerspectiveAdded);
                    ShowEdits(imagePath);
                }
                else
                {
                    _log.LogWarning("Perspective edit-stack update failed: {Message}", result.Message);
                    Toast(Strings.MainToastPerspectiveFailed);
                }
            })
        {
            Owner = TryGetApplicationMainWindow()
        };

        window.Show();
    }

    private void SetExposureBrushMode(object? parameter)
    {
        if (parameter is not string mode)
            return;

        if (mode.Equals("burn", StringComparison.OrdinalIgnoreCase))
        {
            IsExposureBrushBurn = true;
            ExposureBrushStatusText = IsExposureBrushMode
                ? Strings.MainExposureBurnActive
                : Strings.MainExposureBurnInactive;
        }
        else if (mode.Equals("dodge", StringComparison.OrdinalIgnoreCase))
        {
            IsExposureBrushBurn = false;
            ExposureBrushStatusText = IsExposureBrushMode
                ? Strings.MainExposureDodgeActive
                : Strings.MainExposureDodgeInactive;
        }
    }

    private void ApplyExposureBrush()
    {
        if (!CanApplyExposureBrush || CurrentPath is null)
            return;

        var strokes = ExposureBrushStrokes.ToList();
        var result = _editStack.AppendOperation(
            CurrentPath,
            "local-exposure",
            LocalExposureBrushService.ToEditParameters(strokes),
            LocalExposureBrushService.CreateLabel(strokes));

        if (result.Success)
        {
            IsExposureBrushMode = false;
            ClearExposureBrushStrokes(showToast: false);
            Toast(Strings.MainToastExposureBrushAdded);
            ShowEdits(CurrentPath);
        }
        else
        {
            _log.LogWarning("Exposure brush edit-stack update failed: {Message}", result.Message);
            ExposureBrushStatusText = Strings.MainToastExposureBrushFailed;
            Toast(Strings.MainToastExposureBrushFailed);
        }
    }

    private void CancelExposureBrushMode()
    {
        IsExposureBrushMode = false;
        ClearExposureBrushStrokes(showToast: false);
        Toast(Strings.MainToastExposureBrushCanceled);
    }

    private void ClearExposureBrushStrokes()
    {
        ClearExposureBrushStrokes(showToast: true);
    }

    private void ClearExposureBrushStrokes(bool showToast)
    {
        if (ExposureBrushStrokes.Count > 0)
            ExposureBrushStrokes.Clear();

        ExposureBrushStatusText = IsExposureBrushMode
            ? Strings.MainExposureActiveStatus
            : Strings.MainExposureInactiveStatus;
        RaiseExposureBrushStrokeState();

        if (showToast)
            Toast(Strings.MainToastExposureBrushCleared);
    }

    private void ApplyRedEyeCorrection()
    {
        if (!CanApplyRedEyeCorrection || CurrentPath is null)
            return;

        var marks = RedEyeCorrectionMarks.ToList();
        var result = _editStack.AppendOperation(
            CurrentPath,
            "red-eye",
            RedEyeCorrectionService.ToEditParameters(marks),
            RedEyeCorrectionService.CreateLabel(marks));

        if (result.Success)
        {
            IsRedEyeCorrectionMode = false;
            ClearRedEyeCorrectionMarks(showToast: false);
            Toast(Strings.MainToastRedEyeAdded);
            ShowEdits(CurrentPath);
        }
        else
        {
            _log.LogWarning("Red-eye edit-stack update failed: {Message}", result.Message);
            RedEyeCorrectionStatusText = Strings.MainToastRedEyeFailed;
            Toast(Strings.MainToastRedEyeFailed);
        }
    }

    private void CancelRedEyeCorrectionMode()
    {
        IsRedEyeCorrectionMode = false;
        ClearRedEyeCorrectionMarks(showToast: false);
        Toast(Strings.MainToastRedEyeCanceled);
    }

    private void ClearRedEyeCorrectionMarks()
    {
        ClearRedEyeCorrectionMarks(showToast: true);
    }

    private void ClearRedEyeCorrectionMarks(bool showToast)
    {
        if (RedEyeCorrectionMarks.Count > 0)
            RedEyeCorrectionMarks.Clear();

        RedEyeCorrectionStatusText = IsRedEyeCorrectionMode
            ? Strings.MainRedEyeActiveStatus
            : Strings.MainRedEyeInactiveStatus;
        RaiseRedEyeCorrectionMarkState();

        if (showToast)
            Toast(Strings.MainToastRedEyeCleared);
    }

    private void SetRetouchMode(object? parameter)
    {
        if (parameter is not string mode)
            return;

        if (mode.Equals("heal", StringComparison.OrdinalIgnoreCase))
        {
            IsRetouchHealing = true;
            RetouchStatusText = IsRetouchMode
                ? Strings.MainRetouchHealActive
                : Strings.MainRetouchHealInactive;
        }
        else if (mode.Equals("clone", StringComparison.OrdinalIgnoreCase))
        {
            IsRetouchHealing = false;
            RetouchStatusText = IsRetouchMode
                ? Strings.MainRetouchCloneActive
                : Strings.MainRetouchCloneInactive;
        }
    }

    private void ApplyRetouch()
    {
        if (!CanApplyRetouch || CurrentPath is null)
            return;

        var strokes = RetouchStrokes.ToList();
        var result = _editStack.AppendOperation(
            CurrentPath,
            "retouch",
            RetouchBrushService.ToEditParameters(strokes),
            RetouchBrushService.CreateLabel(strokes));

        if (result.Success)
        {
            IsRetouchMode = false;
            ClearRetouchState(showToast: false);
            Toast(Strings.MainToastRetouchAdded);
            ShowEdits(CurrentPath);
        }
        else
        {
            _log.LogWarning("Retouch edit-stack update failed: {Message}", result.Message);
            RetouchStatusText = Strings.MainToastRetouchFailed;
            Toast(Strings.MainToastRetouchFailed);
        }
    }

    private void CancelRetouchMode()
    {
        IsRetouchMode = false;
        ClearRetouchState(showToast: false);
        Toast(Strings.MainToastRetouchCanceled);
    }

    private void ClearRetouchStrokes()
    {
        if (RetouchStrokes.Count > 0)
            RetouchStrokes.Clear();

        RetouchStatusText = HasRetouchSource
            ? Strings.MainRetouchActiveWithSource
            : Strings.MainRetouchActiveNoSource;
        RaiseRetouchStrokeState();
        Toast(Strings.MainToastRetouchStrokesCleared);
    }

    private void ClearRetouchSource()
    {
        _retouchSource = null;
        _retouchStrokeSourceAnchor = null;
        _retouchStrokeTargetAnchor = null;
        RetouchStatusText = Strings.MainRetouchSourceClearedStatus;
        RaiseRetouchSourceState();
        Toast(Strings.MainToastRetouchSourceCleared);
    }

    private void ClearRetouchState(bool showToast)
    {
        if (RetouchStrokes.Count > 0)
            RetouchStrokes.Clear();

        _retouchSource = null;
        _retouchStrokeSourceAnchor = null;
        _retouchStrokeTargetAnchor = null;
        RetouchStatusText = IsRetouchMode
            ? Strings.MainRetouchActiveNoSource
            : Strings.MainRetouchInactiveStatus;
        RaiseRetouchSourceState();
        RaiseRetouchStrokeState();

        if (showToast)
            Toast(Strings.MainToastRetouchCleared);
    }

    private void CancelCropMode()
    {
        IsCropMode = false;
        ClearCropSelection();
        Toast(Strings.MainToastCropCanceled);
    }

    private void CancelSelectionMode()
    {
        IsSelectionMode = false;
        ClearCanvasSelection();
        Toast(Strings.MainToastSelectionCanceled);
    }

    private void CopyCanvasSelection()
    {
        if (!CanCopySelection || CurrentImage is not BitmapSource bitmap || CanvasSelection is not { } selection)
            return;

        try
        {
            ClipboardService.SetImage(ImageSelectionService.ExtractSelection(bitmap, selection));
            Toast(Strings.Format(nameof(Strings.MainToastCopiedSelectionFormat), selection.Width, selection.Height));
        }
        catch (Exception ex)
        {
            SelectionStatusText = Strings.MainToastSelectionCopyFailed;
            ReportOperationFailure(ex, "Copy pixel selection", Strings.MainToastSelectionCopyFailed);
        }
    }

    private void CopyInspectorValue(Func<PixelSample, string> valueSelector, string label)
    {
        if (_inspectorSample is not { } sample)
            return;

        try
        {
            ClipboardService.SetText(valueSelector(sample));
            Toast(Strings.Format(nameof(Strings.MainToastCopiedFormat), label));
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Copy inspector value", Strings.MainSecondaryCopyFailed);
        }
    }

    private void RaiseInspectorSampleState()
    {
        Raise(nameof(HasInspectorSample));
        Raise(nameof(InspectorCoordinateText));
        Raise(nameof(InspectorHexText));
        Raise(nameof(InspectorRgbText));
        Raise(nameof(InspectorHsvText));
        Raise(nameof(InspectorAlphaText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseInspectorSelectionState()
    {
        Raise(nameof(HasInspectorSelection));
        Raise(nameof(InspectorSelectionText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseSelectionModeState()
    {
        Raise(nameof(IsSelectionMode));
        Raise(nameof(ShowSelectionOverlay));
        Raise(nameof(IsCanvasSelectionMode));
        Raise(nameof(SelectionModeText));
        Raise(nameof(SelectionModeHelpText));
        Raise(nameof(CanCopySelection));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseSelectionState()
    {
        Raise(nameof(CanvasSelection));
        Raise(nameof(HasCanvasSelection));
        Raise(nameof(ShowSelectionOverlay));
        Raise(nameof(CanvasSelectionText));
        Raise(nameof(CanCopySelection));
        Raise(nameof(SelectionFieldLeft));
        Raise(nameof(SelectionFieldTop));
        Raise(nameof(SelectionFieldWidth));
        Raise(nameof(SelectionFieldHeight));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseCropModeState()
    {
        Raise(nameof(IsCropMode));
        Raise(nameof(ShowCropOverlay));
        Raise(nameof(IsCanvasSelectionMode));
        Raise(nameof(CropModeText));
        Raise(nameof(CropModeHelpText));
        Raise(nameof(CanApplyCrop));
        Raise(nameof(CropStraightenPreview));
        Raise(nameof(IsStraightenGridVisible));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseCropSelectionState()
    {
        Raise(nameof(CropSelection));
        Raise(nameof(HasCropSelection));
        Raise(nameof(ShowCropOverlay));
        Raise(nameof(CropSelectionText));
        Raise(nameof(CanApplyCrop));
        Raise(nameof(CropFieldLeft));
        Raise(nameof(CropFieldTop));
        Raise(nameof(CropFieldWidth));
        Raise(nameof(CropFieldHeight));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseCropAspectState()
    {
        Raise(nameof(SelectedCropAspectPreset));
        Raise(nameof(CropAspectText));
        Raise(nameof(CropAspectHelpText));
        Raise(nameof(ShowCustomCropAspect));
    }

    private void RaiseExposureBrushModeState()
    {
        Raise(nameof(IsExposureBrushMode));
        Raise(nameof(ShowExposureBrushOverlay));
        Raise(nameof(IsCanvasSelectionMode));
        Raise(nameof(ExposureBrushModeText));
        Raise(nameof(ExposureBrushModeHelpText));
        Raise(nameof(CanApplyExposureBrush));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseExposureBrushSettingsState()
    {
        Raise(nameof(IsExposureBrushBurn));
        Raise(nameof(ExposureBrushToneText));
        Raise(nameof(ExposureBrushRadiusText));
        Raise(nameof(ExposureBrushStrengthText));
    }

    private void RaiseExposureBrushStrokeState()
    {
        Raise(nameof(ExposureBrushStrokes));
        Raise(nameof(HasExposureBrushStrokes));
        Raise(nameof(ShowExposureBrushOverlay));
        Raise(nameof(ExposureBrushStrokeText));
        Raise(nameof(CanApplyExposureBrush));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseRedEyeCorrectionModeState()
    {
        Raise(nameof(IsRedEyeCorrectionMode));
        Raise(nameof(ShowRedEyeCorrectionOverlay));
        Raise(nameof(IsCanvasSelectionMode));
        Raise(nameof(RedEyeCorrectionModeText));
        Raise(nameof(RedEyeCorrectionModeHelpText));
        Raise(nameof(CanApplyRedEyeCorrection));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseRedEyeCorrectionSettingsState()
    {
        Raise(nameof(RedEyeCorrectionRadiusText));
        Raise(nameof(RedEyeCorrectionStrengthText));
        Raise(nameof(RedEyeCorrectionThresholdText));
    }

    private void RaiseRedEyeCorrectionMarkState()
    {
        Raise(nameof(RedEyeCorrectionMarks));
        Raise(nameof(HasRedEyeCorrectionMarks));
        Raise(nameof(ShowRedEyeCorrectionOverlay));
        Raise(nameof(RedEyeCorrectionMarkText));
        Raise(nameof(CanApplyRedEyeCorrection));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseRetouchModeState()
    {
        Raise(nameof(IsRetouchMode));
        Raise(nameof(ShowRetouchOverlay));
        Raise(nameof(IsCanvasSelectionMode));
        Raise(nameof(RetouchModeText));
        Raise(nameof(RetouchModeHelpText));
        Raise(nameof(CanApplyRetouch));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseRetouchSettingsState()
    {
        Raise(nameof(IsRetouchHealing));
        Raise(nameof(RetouchBrushModeText));
        Raise(nameof(RetouchRadiusText));
        Raise(nameof(RetouchStrengthText));
    }

    private void RaiseRetouchSourceState()
    {
        Raise(nameof(HasRetouchSource));
        Raise(nameof(RetouchSourceText));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RaiseRetouchStrokeState()
    {
        Raise(nameof(RetouchStrokes));
        Raise(nameof(HasRetouchStrokes));
        Raise(nameof(ShowRetouchOverlay));
        Raise(nameof(RetouchStrokeText));
        Raise(nameof(CanApplyRetouch));
        CommandManager.InvalidateRequerySuggested();
    }

    // V15-04: Reload re-enumerates the current file through the loader, re-applying WIC /
    // Magick / animated-GIF path as appropriate. Useful after external edit (Photoshop,
    // mspaint). View transforms are restored after the decode attempt so reload does not
    // surprise the user by resetting their current orientation.
    private async Task ReloadCurrentAsync()
    {
        if (!HasImage || IsOperationBusy) return;

        BeginOperationStatus(Strings.MainOpReloadingImage, Strings.MainOpReloadingDetail);
        try
        {
            await YieldForOperationStatusAsync();
            // Explicit reload must bypass the preload cache: a cached decode of
            // the pre-edit file would make reload a silent no-op.
            if (await ReloadCurrentPreservingViewStateAsync(resetPreload: true))
                Toast(Strings.MainToastReloaded);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    // V15-02 / V30-21: Set current image as the desktop wallpaper. Delegates to
    // WallpaperService which copies to %LOCALAPPDATA%\Images\wallpaper\current.<ext> before
    // calling SystemParametersInfo, so a later rename / move of the source file doesn't break
    // the desktop. V30-21 adds explicit Windows layout modes. V140-223: a format Windows can't
    // draw, or a turned or edited picture, goes over as a PNG of what the viewer shows, and the
    // copy or encode runs off the UI thread.
    private async Task SetAsWallpaperAsync(object? parameter)
    {
        if (CurrentPath is null) return;
        var path = CurrentPath;
        var layout = WallpaperService.TryParseLayout(parameter as string, out var parsed)
            ? parsed
            : WallpaperLayout.Fill;

        try
        {
            var shown = ShownForWallpaper(path);
            var dest = await Task.Run(() => _setWallpaper(path, layout, shown));
            Toast(Strings.Format(nameof(Strings.MainToastWallpaperSetFormat), WallpaperService.DisplayName(layout).ToLowerInvariant(), Path.GetFileName(dest)));
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Set desktop wallpaper", Strings.MainToastWallpaperFailed);
        }
    }

    private BitmapSource? ShownForWallpaper(string path)
    {
        var asShown = !WallpaperService.WindowsCanShow(path) ||
                      _editStack.HasEnabledOperations(path) ||
                      Math.Abs(Math.IEEERemainder(Rotation, 360)) > 0.5;
        return asShown ? WallpaperService.Rasterize(CurrentImage, Rotation) : null;
    }

    private async Task SetWallpaperOnMonitorAsync(object? parameter)
    {
        if (CurrentPath is null || parameter is not WallpaperMonitor monitor) return;
        var path = CurrentPath;

        try
        {
            var shown = ShownForWallpaper(path);
            var result = await Task.Run(() => SetWallpaperOnMonitor(path, monitor, shown));
            Toast(result.FellBack
                ? Strings.MainToastWallpaperMonitorFellBack
                : Strings.Format(nameof(Strings.MainToastWallpaperMonitorSetFormat), monitor.Number, Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Set desktop wallpaper on one monitor", Strings.MainToastWallpaperFailed);
        }
    }

    private void RevealInExplorer() => RevealPathInExplorer(CurrentPath);

    private void RevealPathInExplorer(string? path)
    {
        if (path is null) return;
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Normalize Explorer reveal path", Strings.MainToastRevealFailed);
            return;
        }

        if (!File.Exists(full))
        {
            Toast(Strings.MainToastFileNoLongerExists);
            return;
        }

        try
        {
            ShellIntegration.RevealPathInExplorer(full);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Reveal file in Explorer", Strings.MainToastRevealFailed);
        }
    }

    private void CopyPath() => CopyPath(CurrentPath);

    private void CopyPath(string? path)
    {
        if (path is null) return;
        try { ClipboardService.SetText(path); Toast(Strings.MainToastCopiedPath); }
        catch (Exception ex) { ReportOperationFailure(ex, "Copy path", Strings.MainSecondaryCopyFailed); }
    }

    private void CopyGenerationFact(GenerationFact? fact)
    {
        if (fact is null) return;
        try { ClipboardService.SetText(fact.Value); Toast(Strings.Format(nameof(Strings.MainToastCopiedValueFormat), fact.Label)); }
        catch (Exception ex) { ReportOperationFailure(ex, "Copy generation details", Strings.MainSecondaryCopyFailed); }
    }

    private void CopyPhotoLocation(MetadataFact? fact)
    {
        if (fact?.Location is not { } location) return;
        try { ClipboardService.SetText(location.CopyText); Toast(Strings.Format(nameof(Strings.MainToastCopiedValueFormat), fact.Label)); }
        catch (Exception ex) { ReportOperationFailure(ex, "Copy coordinates", Strings.MainSecondaryCopyFailed); }
    }

    // The browser fetches the map, so Images itself makes no request and the egress log stays empty.
    private void OpenPhotoLocationMap(MetadataFact? fact)
    {
        if (fact?.Location is not { } location) return;
        try { _openShellTarget(location.MapUrl); }
        catch (Exception ex) { ReportOperationFailure(ex, "Open the map", Strings.MetadataLocationOpenMapFailed); }
    }

    private void CopyCurrentImage()
    {
        if (CurrentImage is not BitmapSource bitmap) return;
        try
        {
            _copyImageToClipboard(bitmap);
            Toast(Strings.MainToastCopiedImage);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Copy image", Strings.MainSecondaryCopyFailed);
        }
    }

    private void CopyCurrentImageAndPath()
    {
        if (CurrentImage is not BitmapSource bitmap || CurrentPath is null) return;
        try
        {
            _copyImageAndPathToClipboard(bitmap, CurrentPath);
            Toast(Strings.MainToastCopiedImageAndPath);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Copy image and path", Strings.MainSecondaryCopyFailed);
        }
    }

    private async Task TransferCurrentImageAsync(ImageFileTransferMode mode, string? destinationFolder)
    {
        if (CurrentPath is null || IsOperationBusy) return;

        var sourcePath = CurrentPath;
        if (string.IsNullOrWhiteSpace(destinationFolder))
        {
            try
            {
                destinationFolder = _pickFolder(mode == ImageFileTransferMode.Copy
                    ? Strings.MainDialogCopyToFolder
                    : Strings.MainDialogMoveToFolder);
            }
            catch (Exception ex)
            {
                ReportOperationFailure(ex, "Choose transfer folder", Strings.MainToastFolderPickerFailed);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(destinationFolder))
            return;

        if (mode == ImageFileTransferMode.Copy)
            BeginOperationStatus(Strings.MainOpCopyingImage, Strings.Format(nameof(Strings.MainOpDetailCopyingFormat), Path.GetFileName(sourcePath), DisplayFolderName(destinationFolder)));
        else
            BeginOperationStatus(Strings.MainOpMovingImage, Strings.Format(nameof(Strings.MainOpDetailMovingFormat), Path.GetFileName(sourcePath), DisplayFolderName(destinationFolder)));
        try
        {
            await YieldForOperationStatusAsync();
            // A RAW+JPEG pair moves and copies as one photo.
            var pairedPath = _nav.GetPairCompanion(sourcePath);
            var result = await Task.Run(() => _fileTransfer.Transfer(sourcePath, destinationFolder, mode, pairedPath));
            await HandleTransferResultAsync(result, destinationFolder);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    private async Task HandleTransferResultAsync(ImageFileTransferResult result, string requestedDestinationFolder)
    {
        switch (result.Status)
        {
            case ImageFileTransferStatus.Succeeded:
                await HandleSuccessfulTransferAsync(result, requestedDestinationFolder);
                break;
            case ImageFileTransferStatus.AlreadyInDestination:
                Toast(Strings.Format(nameof(Strings.MainToastAlreadyInFormat), DisplayFolderName(requestedDestinationFolder)));
                break;
            case ImageFileTransferStatus.SourceMissing:
                ShowSecondaryStatus(
                    Strings.MainSecondaryFileGone,
                    Strings.MainSecondaryTransferSourceDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE783");
                Toast(Strings.MainToastFileNoLongerExists);
                break;
            case ImageFileTransferStatus.DestinationMissing:
                ShowSecondaryStatus(
                    Strings.MainSecondaryTransferFolderGone,
                    Strings.MainSecondaryTransferFolderGoneDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE8B7");
                RefreshRecentTransferFolders();
                Toast(Strings.MainToastTransferFolderGone);
                break;
            case ImageFileTransferStatus.UnsupportedSource:
                ShowSecondaryStatus(
                    Strings.MainSecondaryFileTypeNotSupported,
                    Strings.MainSecondaryTransferNotSupportedDetail,
                    SecondaryStatusToneKind.Warning,
                    "\uE783");
                Toast(Strings.MainToastTransferUnsupported);
                break;
            default:
                _log.LogWarning(
                    "{Mode} transfer failed for {Source}: {Message}",
                    result.Mode,
                    result.SourcePath,
                    result.Message);
                var failureTitle = result.Mode == ImageFileTransferMode.Copy
                    ? Strings.MainSecondaryCopyFailed
                    : Strings.MainSecondaryMoveFailed;
                ShowSecondaryStatus(
                    failureTitle,
                    Strings.MainFailureSeeDiagnostics,
                    SecondaryStatusToneKind.Error,
                    "\uE783");
                Toast(failureTitle);
                break;
        }
    }

    private async Task HandleSuccessfulTransferAsync(ImageFileTransferResult result, string requestedDestinationFolder)
    {
        var destinationFolder = Path.GetDirectoryName(result.DestinationPath) ?? requestedDestinationFolder;
        _settings.TouchRecentTransferFolder(destinationFolder);
        RefreshRecentTransferFolders();

        ShellChangeNotificationService.NotifyFileUpdated(result.DestinationPath);
        ShellChangeNotificationService.NotifyFileUpdated(result.SourcePath);

        ClearSecondaryStatus();
        var destinationLabel = $"{DisplayFolderName(destinationFolder)}\\{Path.GetFileName(result.DestinationPath)}";
        if (result.Mode == ImageFileTransferMode.Move && result.PairedSourcePath is { } pairedSource && result.PairedDestinationPath is { } pairedDestination)
        {
            // Both files of a RAW+JPEG pair share one batch, so one undo puts both back.
            ShellChangeNotificationService.NotifyFileUpdated(pairedDestination);
            ShellChangeNotificationService.NotifyFileUpdated(pairedSource);
            var batchId = Guid.NewGuid().ToString("N");
            var pairedResult = result with
            {
                SourcePath = pairedSource,
                DestinationPath = pairedDestination,
                SidecarDestinationPaths = result.PairedSidecarDestinationPaths,
            };
            foreach (var moved in new[] { result, pairedResult })
            {
                _recoveryCenter.RecordMove(
                    moved.SourcePath,
                    moved.DestinationPath,
                    Strings.MainMovedImage,
                    Strings.Format(nameof(Strings.MainMoveDetailFormat), Path.GetFileName(moved.SourcePath), DisplayFolderName(destinationFolder)),
                    BuildRecoverySidecarMoves(moved),
                    batchId);
            }

            var pairNames = Strings.Format(
                nameof(Strings.MainRawJpegPairNamesFormat),
                Path.GetFileName(result.DestinationPath),
                Path.GetFileName(pairedDestination));
            await OpenFileAsync(result.DestinationPath);
            ToastWithUndo(Strings.Format(nameof(Strings.MainToastMovedToFormat), destinationLabel), () => UndoPairMove(batchId, result.SourcePath, pairNames));
            return;
        }

        if (result.Mode == ImageFileTransferMode.Move)
        {
            _recoveryCenter.RecordMove(
                result.SourcePath,
                result.DestinationPath,
                Strings.MainMovedImage,
                Strings.Format(nameof(Strings.MainMoveDetailFormat), Path.GetFileName(result.SourcePath), DisplayFolderName(destinationFolder)),
                BuildRecoverySidecarMoves(result));
            await OpenFileAsync(result.DestinationPath);
            Toast(Strings.Format(nameof(Strings.MainToastMovedToFormat), destinationLabel));
            return;
        }

        if (result.PairedDestinationPath is { } pairedCopy)
        {
            ShellChangeNotificationService.NotifyFileUpdated(pairedCopy);
            destinationLabel = $"{DisplayFolderName(destinationFolder)}\\{Strings.Format(nameof(Strings.MainRawJpegPairNamesFormat), Path.GetFileName(result.DestinationPath), Path.GetFileName(pairedCopy))}";
        }

        Toast(Strings.Format(nameof(Strings.MainToastCopiedToFormat), destinationLabel));
    }

    private async void UndoPairMove(string batchId, string sourcePath, string pairNames)
    {
        var restored = _recoveryCenter.RestoreBatch(batchId);
        if (restored.FailedCount > 0 || restored.RestoredCount == 0 || !File.Exists(sourcePath))
        {
            _log.LogWarning("Could not move {Files} back: {Message}", pairNames, restored.Message);
            Toast(Strings.Format(nameof(Strings.MainToastPairMoveUndoFailedFormat), pairNames));
            return;
        }

        await OpenFileAsync(sourcePath);
        Toast(Strings.Format(nameof(Strings.MainToastPairMoveUndoneFormat), pairNames));
    }

    private static string? PickFolder(string title)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    // P-04: checks GitHub Releases API for a newer tag. userInitiated=true fires regardless of
    // the 24-h throttle (manual check from the About dialog); userInitiated=false obeys the
    // throttle (silent startup check).
    public Task CheckForUpdatesAsync(bool userInitiated)
        => _updateCheck.CheckAsync(userInitiated);

    public string? LatestUpdateTag => _updateCheck.LatestUpdateTag;

    public string? LatestUpdateUrl => _updateCheck.LatestUpdateUrl;

    public bool HasUpdateAvailable => _updateCheck.HasUpdateAvailable;

    public bool IsCheckingForUpdates => _updateCheck.IsCheckingForUpdates;

    public string UpdateCheckStatusText => _updateCheck.UpdateCheckStatusText;

    public bool HasUpdateCheckIssue => _updateCheck.HasUpdateCheckIssue;
    public string UpdateCheckIssueTitle => _updateCheck.UpdateCheckIssueTitle;
    public string UpdateCheckIssueDetail => _updateCheck.UpdateCheckIssueDetail;

    private void SyncUpdateCheckSecondaryStatus()
    {
        if (_updateCheck.HasUpdateCheckIssue)
        {
            ShowSecondaryStatus(
                _updateCheck.UpdateCheckIssueTitle,
                _updateCheck.UpdateCheckIssueDetail,
                SecondaryStatusToneKind.Warning,
                "\uE783",
                SecondaryStatusSource.UpdateCheck);
            return;
        }

        ClearSecondaryStatus(SecondaryStatusSource.UpdateCheck);
    }

    private void BeginOperationStatus(string title, string detail)
    {
        OperationStatusTitle = title;
        OperationStatusDetail = detail;
        IsOperationBusy = true;
    }

    private T RunWithOperationBusyGuard<T>(Func<T> action)
    {
        var wasBusy = IsOperationBusy;
        if (!wasBusy)
            IsOperationBusy = true;

        try
        {
            return action();
        }
        finally
        {
            if (!wasBusy)
            {
                IsOperationBusy = false;
                ApplyPendingDisplayColorReload();
                ApplyPendingRemovalLoad();
            }
        }
    }

    private Task YieldForOperationStatusAsync()
        => _uiDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle).Task;

    private void EndOperationStatus()
    {
        IsOperationBusy = false;
        OperationStatusTitle = "";
        OperationStatusDetail = "";
        if (_pendingAutoStartCropMode)
        {
            _pendingAutoStartCropMode = false;
            StartFreehandCropModeForCurrentImage();
        }
        ApplyPendingDisplayColorReload();
        ApplyPendingRemovalLoad();
    }

    /// <summary>Holds the busy state the way a running export or batch does. Tests only.</summary>
    internal void BeginOperationForTests() => BeginOperationStatus("", "");

    internal void EndOperationForTests() => EndOperationStatus();

    /// <summary>Takes one slideshow step, as the slideshow's timer does. Tests only.</summary>
    internal Task<bool> StepSlideshowForTests(SlideshowStep step, int index = 0) => MoveSlideshowAsync(step, index);

    private void ApplyPendingDisplayColorReload()
    {
        if (!_displayColorReloadPending)
            return;

        _displayColorReloadPending = false;
        if (ImageLoader.ColorManagedDisplay && HasDisplayImage && !IsTilePyramidActive)
            ReloadCurrentPreservingViewState(resetPreload: true);
    }

    /// <summary>
    /// Re-decodes monitor-profiled pixels after the window crosses displays or Windows changes
    /// the display topology. Tile-backed images remain on their documented unmanaged path.
    /// </summary>
    internal void OnDisplayColorStateChanged()
    {
        Raise(nameof(HdrDisplayStatus));
        // The automatic OpenColorIO display follows the monitor even with color management off.
        var ocioFollowsMonitor = ToneMapService.ViewTransformEnabled && ToneMapService.ViewDisplay == OcioDisplay.Automatic;
        if (!ImageLoader.ColorManagedDisplay && !ocioFollowsMonitor)
            return;

        _preload.Reset();
        if (!HasDisplayImage || IsTilePyramidActive)
            return;

        if (IsOperationBusy)
        {
            _displayColorReloadPending = true;
            return;
        }

        _displayColorReloadPending = false;
        ReloadCurrentPreservingViewState(resetPreload: false);
    }

    // E6/V100-01: save a copy of the decoded frame, applying persisted edit-stack operations
    // when they exist. Temporary viewing transforms stay temporary.
    private async Task SaveAsCopyAsync()
    {
        if (CurrentImage is not System.Windows.Media.Imaging.BitmapSource bs || CurrentPath is null) return;
        var sourcePath = CurrentPath;
        var pageIndex = PageIndex;

        var sourceExtension = ImageExportService.DefaultExportExtension(sourcePath, GetEnabledDisplayEditOperations(sourcePath, isArchiveBookPage: false));

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Strings.MainDialogSaveCopy,
            FileName = Path.GetFileNameWithoutExtension(sourcePath) + "_copy" + sourceExtension,
            Filter = ImageExportService.ExportFilter,
            DefaultExt = sourceExtension.TrimStart('.'),
            AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(sourcePath),
        };
        // Said before the file is written, since no export keeps the HDR layer.
        var gainMapNotice = _photoMetadata.GainMap.Present ? " " + Strings.ExportWarningGainMap : string.Empty;
        if (gainMapNotice.Length > 0)
            Toast(Strings.ExportWarningGainMap);
        if (dlg.ShowDialog() != true) return;

        string targetPath;
        try
        {
            targetPath = ImageExportService.ResolveWritablePath(dlg.FileName);
            if (PathsReferToSameFile(targetPath, sourcePath))
            {
                Toast(Strings.MainChooseDifferentFilename);
                return;
            }
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Resolve Save a copy destination", Strings.MainToastSaveFailed);
            return;
        }

        BeginOperationStatus(Strings.MainOpSavingCopy, Strings.Format(nameof(Strings.MainOpDetailExportingFormat), Path.GetFileName(targetPath)));
        try
        {
            await YieldForOperationStatusAsync();
            if (_editStack.HasEnabledOperations(sourcePath))
            {
                var result = await Task.Run(() => _editStack.Export(sourcePath, targetPath, pageIndex: pageIndex));
                if (result.Success)
                    Toast(Strings.Format(nameof(Strings.MainToastSavedEditedCopyFormat), Path.GetFileName(result.OutputPath), result.C2paHandoff?.Summary ?? Strings.MainC2paNotWritten) + gainMapNotice);
                else
                {
                    _log.LogWarning("Edit-stack export failed for {Path}: {Message}", sourcePath, result.Message);
                    Toast(Strings.MainToastSaveFailed);
                }
            }
            else
            {
                // Save-a-copy writes the page on screen; tell the user if the source had more so an
                // animated GIF or multi-page TIFF is not silently flattened without notice.
                var multiFrameNotice = PageCount > 1 ? " " + Strings.Format(nameof(Strings.MainSavedCopyPageOnlyFormat), pageIndex + 1)
                    : IsAnimated ? " " + Strings.MainSavedCopyFirstFrameOnly
                    : string.Empty;
                var result = await Task.Run(() => ImageExportService.SaveCopyWithC2paHandoff(
                    sourcePath, bs, targetPath, pageIndex: pageIndex));
                Toast(Strings.Format(nameof(Strings.MainToastSavedCopyFormat), Path.GetFileName(result.OutputPath), multiFrameNotice, result.C2paHandoff.Summary) + gainMapNotice);
            }
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Save a copy", Strings.MainToastSaveFailed);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    private static bool PathsReferToSameFile(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    // V15-10: print current image via PrintDialog. Prints the CurrentImage exactly as decoded —
    // rotation + flip aren't applied to the printed output (same convention as Preview / Photos).
    // If users want the rotated version printed, they save-as-copy first (E6) then print that.
    private void PrintCurrent()
    {
        if (CurrentImage is not System.Windows.Media.Imaging.BitmapSource bs || CurrentPath is null) return;
        try
        {
            var title = System.IO.Path.GetFileName(CurrentPath);
            if (PrintService.Print(bs, title))
                Toast(Strings.MainToastSentToPrinter);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Print image", Strings.MainToastPrintFailed);
        }
    }

    private void PrintCurrentToDefault()
    {
        if (CurrentImage is not System.Windows.Media.Imaging.BitmapSource bs || CurrentPath is null) return;
        try
        {
            _printDefault(bs, System.IO.Path.GetFileName(CurrentPath));
            Toast(Strings.MainToastSentToDefaultPrinter);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Print image to default printer", Strings.MainToastPrintFailed);
        }
    }

    // V15-06: open the About dialog. Owner is resolved via the active main window so the dialog
    // centers on-owner rather than on-screen and inherits taskbar semantics.
    private void ShowAboutWindow()
    {
        var about = new Images.AboutWindow
        {
            Owner = TryGetApplicationMainWindow()
        };
        about.ShowDialog();
    }

    private void OpenReferenceBoard()
    {
        var board = new Images.ReferenceBoardWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (!string.IsNullOrWhiteSpace(CurrentPath) && File.Exists(CurrentPath))
            board.AddFiles([CurrentPath]);

        board.Show();
    }

    internal static bool TryParseRating(object? parameter, out int rating)
    {
        rating = parameter switch
        {
            int value => value,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) => value,
            _ => -1
        };
        return rating is >= 0 and <= 5;
    }

    private void SetRating(int rating)
        => ApplyPhotoFlags(
            (flags, path) => flags.SetRating(path, rating),
            _ => rating == 0 ? Strings.MainToastRatingCleared : Strings.Format(nameof(Strings.MainToastRatedFormat), rating));

    private void SetColorLabel(string? value)
    {
        if (!PhotoFlagSidecar.TryNormalizeLabel(value, out var label))
            return;

        ApplyPhotoFlags(
            (flags, path) => flags.SetLabel(path, label),
            _ => label is null ? Strings.MainToastLabelCleared : Strings.Format(nameof(Strings.MainToastLabelFormat), PhotoFlagText.LabelName(label)));
    }

    private void TogglePick()
        => ApplyPhotoFlags(
            (flags, path) => flags.TogglePick(path),
            result => result.Pick == PhotoPick.Picked ? Strings.MainToastPicked : Strings.MainToastPickCleared);

    private void ToggleReject()
        => ApplyPhotoFlags(
            (flags, path) => flags.ToggleReject(path),
            result => result.Pick == PhotoPick.Rejected ? Strings.MainToastRejected : Strings.MainToastRejectCleared);

    private void ApplyPhotoFlags(Func<PhotoFlagService, string, PhotoFlags> change, Func<PhotoFlags, string> describe)
    {
        var path = CurrentPath;
        if (!CanSetPhotoFlags || path is null)
            return;

        try
        {
            var marks = change(PhotoFlagWriter, path);
            if (ShowGalleryMarks)
                _folderPreview.UseMarks(path, marks);
            Toast(describe(marks));
        }
        catch (Exception ex) when (PhotoFlagService.IsSidecarFailure(ex))
        {
            _log.LogWarning(ex, "Could not save culling marks for a {Extension} file", Path.GetExtension(path));
            Toast(Strings.Format(nameof(Strings.MainToastFlagWriteFailedFormat), ex.Message));
        }
    }

    private void OpenLightTable()
    {
        var files = _nav.Files.ToArray();
        if (new LightTableSet(files, _nav.CurrentIndex).Paths.Count < LightTableSet.MinimumTiles)
        {
            Toast(Strings.MainToastLightTableNeedsTwo);
            return;
        }

        var table = new Images.LightTableWindow(files, _nav.CurrentIndex, DontEnlargeSmallPictures)
        {
            Owner = TryGetApplicationMainWindow()
        };
        table.Show();
    }

    private void OpenDuplicateCleanup()
    {
        var cleanup = new Images.DuplicateCleanupWindow(_recoveryCenter)
        {
            Owner = TryGetApplicationMainWindow()
        };
        cleanup.CompareRequested += (_, e) => StartCompareWithPair(e.PrimaryPath, e.SecondaryPath);

        if (!string.IsNullOrWhiteSpace(CurrentFolder) && Directory.Exists(CurrentFolder))
            cleanup.AddScanFolder(CurrentFolder);

        cleanup.Show();
    }

    private void OpenFileHealthScan()
    {
        var scan = new Images.FileHealthScanWindow(_recoveryCenter)
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (!string.IsNullOrWhiteSpace(CurrentFolder) && Directory.Exists(CurrentFolder))
            scan.AddScanFolder(CurrentFolder);

        scan.Show();
    }

    private void OpenRecoveryCenter()
    {
        var recovery = new Images.RecoveryCenterWindow(_recoveryCenter)
        {
            Owner = TryGetApplicationMainWindow()
        };

        recovery.Show();
    }

    private void OpenModelManager()
    {
        var manager = new Images.ModelManagerWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        manager.Show();
    }

    private void OpenFaceReview()
    {
        var workbench = new Images.FaceReviewWindow(
            CurrentPath,
            _nav.Files.ToArray(),
            analyze: null,
            merge: null)
        {
            Owner = TryGetApplicationMainWindow()
        };

        workbench.Show();
    }

    private void OpenSemanticSearch()
    {
        var semanticSearch = new Images.SemanticSearchWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (Directory.Exists(CurrentFolder))
            semanticSearch.AddSearchRoot(CurrentFolder);

        semanticSearch.OpenRequested += (_, args) => BeginOpenFile(args.Path);
        semanticSearch.Show();
    }

    private void FindSimilarPhotos()
    {
        if (CurrentPath is not { } path || !File.Exists(path))
            return;

        var semanticSearch = new Images.SemanticSearchWindow
        {
            Owner = TryGetApplicationMainWindow()
        };
        semanticSearch.OpenRequested += (_, args) => BeginOpenFile(args.Path);
        semanticSearch.Show();
        _ = semanticSearch.FindSimilarToAsync(path);
    }

    // Two or more photos picked in the gallery are renamed; otherwise the whole folder is.
    private void OpenRenamePattern()
    {
        var picked = SelectedGalleryPaths?.Invoke() ?? [];
        var photos = picked.Count > 1 ? picked : _nav.Files;
        if (photos.Count == 0)
            return;

        var window = new Images.RenamePatternWindow(photos.ToList(), _rename)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Renamed += (_, entry) => OnBatchRenamed(entry);
        window.Show();
    }

    // V40-33: two or more photos picked in the gallery are matched; otherwise the whole folder is.
    // V30-24: a scanned page is saved by the scan window and then opened here.
    private void OpenScan()
    {
        var window = new Images.ScanWindow(OpenFile)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Show();
    }

    private void OpenGpxMatch()
    {
        var picked = SelectedGalleryPaths?.Invoke() ?? [];
        var photos = (picked.Count > 1 ? picked : _nav.Files)
            .Where(path => !SupportedImageFormats.IsArchive(path))
            .ToList();
        if (photos.Count == 0)
            return;

        var window = new Images.GpxMatchWindow(photos, _metadataEditor.ApplyLocationsAsync)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Show();
    }

    // V140-189: the gallery's picks, or the whole folder, like the GPX match.
    private void OpenShiftCaptureTime()
    {
        var picked = SelectedGalleryPaths?.Invoke() ?? [];
        var photos = (picked.Count > 1 ? picked : _nav.Files)
            .Where(path => !SupportedImageFormats.IsArchive(path))
            .ToList();
        if (photos.Count == 0)
            return;

        var window = new Images.ShiftCaptureTimeWindow(photos, _metadataEditor.ShiftCaptureTimesAsync)
        {
            Owner = TryGetApplicationMainWindow()
        };
        window.Show();
    }

    private void OnBatchRenamed(RenameService.UndoEntry entry)
    {
        CarryStackCovers(entry);
        FollowBatchRename(entry.Batch ?? [entry]);
        var count = entry.Batch?.Count ?? 1;
        ToastWithUndo(Strings.Format(nameof(Strings.MainToastBatchRenamedFormat), count), () => UndoOne(entry));
    }

    // The open photo keeps showing under its new name.
    private void FollowBatchRename(IReadOnlyList<RenameService.UndoEntry> moves)
    {
        foreach (var move in moves)
        {
            if (!string.Equals(CurrentPath, move.FromPath, StringComparison.OrdinalIgnoreCase))
                continue;

            _nav.UpdateCurrentPath(move.FromPath, move.ToPath, null);
            CurrentPath = move.ToPath;
            _externalEditReload.Arm(move.ToPath);
            SyncRenameEditorFromDisk();
            return;
        }
    }

    private void OpenSmartCollections()
        => _showSmartCollections(Directory.Exists(CurrentFolder) ? CurrentFolder : null, ShowCollectionPhotosAsync);

    private void ShowSmartCollectionsWindow(string? folder, Func<string, IReadOnlyList<string>, Task> showPhotos)
    {
        // Two windows would each save their own copy of the list, and the last one would win.
        foreach (var open in Application.Current.Windows.OfType<Images.SmartCollectionsWindow>().ToArray())
            open.Close();

        new Images.SmartCollectionsWindow(folder, showPhotos)
        {
            Owner = TryGetApplicationMainWindow()
        }.Show();
    }

    /// <summary>Opens a collection's photos the way a browsed folder opens: as a list, in the gallery.</summary>
    private async Task ShowCollectionPhotosAsync(string name, IReadOnlyList<string> paths)
    {
        if (_isDisposed) return;

        GalleryFilterText = "";
        await OpenFileListAsync(paths);
        IsGalleryOpen = true;
        Toast(Strings.Format(nameof(Strings.MainToastSmartCollectionFormat), name, paths.Count));
    }

    // V40-31: one map at a time; opening it again brings the open one forward.
    private void OpenPhotoMap() => _showPhotoMap(ShowCollectionPhotosAsync);

    private void ShowPhotoMapWindow(Func<string, IReadOnlyList<string>, Task> showPhotos)
    {
        if (Application.Current.Windows.OfType<Images.PhotoMapWindow>().FirstOrDefault() is { } open)
        {
            open.Activate();
            return;
        }

        new Images.PhotoMapWindow(showPhotos)
        {
            Owner = TryGetApplicationMainWindow()
        }.Show();
    }

    private void OpenTagGraph()
    {
        var tagGraph = new Images.TagGraphWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        tagGraph.SetCurrentImage(CurrentPath);
        tagGraph.Show();
    }

    private void OpenImportInbox()
    {
        var inbox = new Images.ImportInboxWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (!string.IsNullOrWhiteSpace(CurrentPath) && File.Exists(CurrentPath))
            inbox.AddSource(CurrentPath);

        inbox.Show();
        if (!string.IsNullOrWhiteSpace(CurrentPath) && File.Exists(CurrentPath))
            _ = inbox.ReloadAsync();
    }

    private void OpenMacroActions()
    {
        var macros = new Images.MacroActionWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (!string.IsNullOrWhiteSpace(CurrentPath) && File.Exists(CurrentPath))
            macros.AddSource(CurrentPath);

        macros.Show();
    }

    private void OpenBatchProcessor()
    {
        var batch = new Images.BatchProcessorWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        if (!string.IsNullOrWhiteSpace(CurrentPath) && File.Exists(CurrentPath))
            batch.AddSource(CurrentPath);

        batch.Show();
    }

    private void OpenContactSheet()
    {
        var photos = PhotosShown();
        if (photos.Length == 0)
        {
            Toast(Strings.MainToastContactSheetNoPhotos);
            return;
        }

        _showContactSheet(photos);
    }

    // V50-31: the same photos a contact sheet would take, several to a sheet of paper.
    private void OpenPrintLayout()
    {
        var photos = PhotosShown();
        if (photos.Length == 0)
        {
            Toast(Strings.MainToastPrintLayoutNoPhotos);
            return;
        }

        new Images.PrintLayoutWindow(photos)
        {
            Owner = TryGetApplicationMainWindow()
        }.Show();
    }

    // The gallery may show only some of the open photos. What people see is what goes on a sheet or in a player.
    private string[] PhotosShown()
    {
        var shown = IsGalleryOpen && HasGalleryFilter ? _galleryFilteredPaths : _nav.Files;
        return shown.Where(path => !SupportedImageFormats.IsArchive(path)).ToArray();
    }

    // V30-34: the player keeps the slideshow's pace and its start-over choice.
    private void OpenSlideshowExport()
    {
        var photos = PhotosShown();
        if (photos.Length == 0)
        {
            Toast(Strings.MainToastSlideshowExportNoPhotos);
            return;
        }

        new Images.SlideshowExportWindow(photos, SlideshowIntervalSeconds, SlideshowLoop)
        {
            Owner = TryGetApplicationMainWindow()
        }.Show();
    }

    private void ShowContactSheetWindow(IReadOnlyList<string> photos)
        => new Images.ContactSheetWindow(photos)
        {
            Owner = TryGetApplicationMainWindow()
        }.Show();

    private void OpenExportWorkbench()
    {
        if (CurrentImage is not BitmapSource bitmap)
            return;

        // An animation's frame on screen can be any frame, so only stills and pages read the file.
        var original = CurrentPath is { } path && !IsAnimated && !IsArchiveBook
            ? new ExportOriginal(path, PageIndex, GetEnabledDisplayEditOperations(path, isArchiveBookPage: false))
            : null;
        var extension = CurrentPath is null
            ? ".jpg"
            : ImageExportService.DefaultExportExtension(CurrentPath, original?.Operations ?? []);
        var window = new Images.ExportPreviewWindow(bitmap, CurrentPath, extension, original)
        {
            Owner = TryGetApplicationMainWindow()
        };

        window.Show();
    }

    private void OpenEditStack()
    {
        var edits = new Images.EditStackWindow
        {
            Owner = TryGetApplicationMainWindow()
        };

        edits.SetCurrentImage(CurrentPath, PageIndex);
        edits.Show();
    }

    // Item 2: Settings window — opens modal, then re-reads persistent prefs so the viewer
    // immediately reflects any toggle the user flipped (e.g. filmstrip, metadata HUD).
    private void ShowSettingsWindow()
    {
        var settings = new Images.SettingsWindow
        {
            Owner = TryGetApplicationMainWindow()
        };
        settings.ShowDialog();
        RefreshSettingsFromStore();
        RefreshExportActions();
        RefreshCommandPalette();
    }

    internal void RefreshSettingsFromStore()
    {
        var filmstrip = _settings.GetBool(Keys.FilmstripVisible, true);
        if (_isFilmstripVisible != filmstrip)
        {
            _isFilmstripVisible = filmstrip;
            Raise(nameof(IsFilmstripVisible));
            RaiseFolderPreviewState();
        }

        var hud = _settings.GetBool(Keys.MetadataHudVisible, false);
        if (_isMetadataHudVisible != hud)
        {
            _isMetadataHudVisible = hud;
            Raise(nameof(IsMetadataHudVisible));
            Raise(nameof(ShowMetadataHud));
        }

        if (_archiveReader.ApplyRightToLeft(_settings.GetBool(Keys.ArchiveRightToLeft, false)))
        {
            Raise(nameof(CanTurnLeftBookPage));
            Raise(nameof(CanTurnRightBookPage));
            CommandManager.InvalidateRequerySuggested();
        }

        if (_archiveReader.ApplyOldScanFilter(_settings.GetBool(Keys.ArchiveOldScanFilter, false))
            && IsArchiveBook && HasDisplayImage && !IsOperationBusy)
        {
            ReloadCurrentPreservingViewState(resetPreload: false);
        }

        var (continuousModeChanged, spreadModeChanged) = _archiveReader.ApplyReadingModes(
            _settings.GetBool(Keys.ArchiveSpreadMode, false),
            _settings.GetBool(Keys.ArchiveContinuousMode, false));
        if (continuousModeChanged)
            RaiseContinuousArchiveModeState();

        if (IsArchiveBook && HasDisplayImage && !IsOperationBusy)
        {
            if (ArchiveContinuousModeEnabled)
            {
                if (spreadModeChanged)
                    ReloadCurrentPreservingViewState(resetPreload: false);
                else
                    RebuildContinuousArchivePages();
            }
            else
            {
                ClearContinuousArchivePages();
                if (continuousModeChanged || spreadModeChanged)
                    ReloadCurrentPreservingViewState(resetPreload: false);
            }
        }

        _nav.SiblingFolderAutoSwitch = _settings.GetBool(Keys.SiblingFolderAutoSwitch, false);
        // Turning pairing on or off rescans the folder, and the list-changed handler updates the view.
        _nav.SetPairRawAndJpeg(_settings.GetBool(Keys.PairRawAndJpeg, false));
        _nav.StopAtEnds = _settings.GetBool(Keys.StopAtEnds, false);
        WheelNavigation = _settings.GetBool(Keys.WheelNavigation, false);
        DontEnlargeSmallPictures = _settings.GetBool(Keys.DontEnlargeSmallPictures, false);
        ShowGalleryMarks = _settings.GetBool(Keys.GalleryShowMarks, true);
        StackGalleryBursts = _settings.GetBool(Keys.GalleryStackBursts, true);
        // V140-317: the privacy reset takes the chosen stack covers out of settings and its Undo
        // puts them back, so the open gallery reads them again.
        if (_galleryStacks.ReloadChosenCovers() && (IsGalleryOpen || HasGalleryFilter))
            RefreshGalleryItems();

        BioFormatsBridge.Configure(_settings.GetString(Keys.BioFormatsTools), _settings.GetString(Keys.BioFormatsJava));
        OiioToolRuntime.Enabled = _settings.GetBool(Keys.OiioSidecar, false);
        WasmDecodeSandbox.Enabled = _settings.GetBool(Keys.WasmWebpSandbox, false);
        TileService.StreamTiffs = _settings.GetBool(Keys.StreamTiffPyramids, false);
        Raise(nameof(ShowMeasureDifference));

        // The Lab Pack lists slide files, so turning it on or off rescans the folder.
        WholeSlideService.Enabled = _settings.GetBool(Keys.WholeSlideImages, false);
        if (_wholeSlidesListed != WholeSlideService.Enabled)
        {
            _wholeSlidesListed = WholeSlideService.Enabled;
            _nav.Refresh();
        }

        // Color management is a decode-time transform. When it changes, drop preloaded neighbors
        // (decoded under the old mode) and re-decode the current image so the toggle applies now.
        var colorManaged = _settings.GetBool(Keys.ColorManagement, false);
        var toneMapOperator = ToneMapService.ParseOperator(
            _settings.GetString(Keys.HdrToneMapOperator, ToneMapOperator.Reinhard.ToString()));
        var hdrOcioView = _settings.GetBool(Keys.HdrOcioView, false);
        var hdrOcioDisplay = ToneMapService.ParseDisplay(_settings.GetString(Keys.HdrOcioDisplay, nameof(OcioDisplay.Automatic)));
        if (ImageLoader.ColorManagedDisplay != colorManaged || ImageLoader.HdrToneMapOperator != toneMapOperator ||
            _hdrOcioViewApplied != hdrOcioView || _hdrOcioDisplayApplied != hdrOcioDisplay)
        {
            ImageLoader.ColorManagedDisplay = colorManaged;
            ImageLoader.HdrToneMapOperator = toneMapOperator;
            ToneMapService.ViewTransformEnabled = _hdrOcioViewApplied = hdrOcioView;
            ToneMapService.ViewDisplay = _hdrOcioDisplayApplied = hdrOcioDisplay;
            _preload.Reset();
            if (HasDisplayImage && !IsOperationBusy && !IsTilePyramidActive)
                ReloadCurrentPreservingViewState(resetPreload: true);
        }

        RefreshSoftProof();
        _ = Task.Run(() => WatchFolderHost.Apply(_settings));

        Raise(nameof(LoupeMagnification));
        Raise(nameof(FirstRunPrivacyText));
    }

    // P-01: Strip GPS location data from the current file using Magick.NET.
    // Writes atomically (temp-file swap) and reloads so the metadata HUD updates.
    private async Task StripLocationAsync()
    {
        if (CurrentPath is null || IsOperationBusy) return;
        var path = CurrentPath;

        BeginOperationStatus(Strings.MainOpRemovingLocation, Strings.Format(nameof(Strings.MainOpDetailUpdatingFormat), Path.GetFileName(path)));
        try
        {
            // V140-135, V140-243: a file can keep its location only in its XMP sidecar, a JPEG's
            // included, so that is emptied too, in the same Recovery Center group, and one Undo
            // puts every copy back. V140-250: a sidecar that can't be written keeps that Undo.
            var batchId = Guid.NewGuid().ToString("N");
            var result = await Task.Run(() => _metadataWrite.StripLocation(path, Strings.MainGpsWriteback, batchId));
            var removed = result.RemovedFromPhoto;
            if (removed == 0 && !result.SidecarCleared)
            {
                if (result.SidecarFailure is { } failure)
                    ReportOperationFailure(failure, "Remove GPS metadata", Strings.MainToastGpsStripFailed);
                else
                    Toast(Strings.MainToastNoGpsData);
                return;
            }

            _preload.Reset();
            LoadCurrent();
            var message = result.SidecarFailure is not null ? Strings.MainToastGpsSidecarFailed
                : removed > 0 ? Strings.FormatPlural("MainToastGpsRemovedFormat", removed)
                : Strings.MainToastGpsRemovedFromSidecar;
            message = result.Describe(message);
            // V140-136: the copies kept before the writes put the coordinates back byte for byte.
            if (result.Undoable)
                ToastWithUndo(message, () => _ = PutLocationBackAsync(path, batchId));
            else
                Toast(message);
        }
        catch (InPlaceEditRefusedException ex)
        {
            Toast(ex.Message);
        }
        catch (Exception ex)
        {
            ReportOperationFailure(ex, "Remove GPS metadata", Strings.MainToastGpsStripFailed);
        }
        finally
        {
            EndOperationStatus();
        }
    }

    /// <summary>Puts back the copies kept before Strip location, off the window's thread, and reloads.</summary>
    private async Task PutLocationBackAsync(string path, string batchId)
    {
        var (restored, failed) = await Task.Run(() => _metadataWrite.Undo(batchId));
        if (_isDisposed)
            return;

        if (restored > 0)
        {
            _preload.Reset();
            ShellChangeNotificationService.NotifyFileUpdated(path);
            if (string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase))
                LoadCurrent();
        }

        if (failed > 0 || restored == 0)
        {
            _log.LogWarning("Could not put the location of {File} back: {Failed} copies failed", path, failed);
            Toast(Strings.Format(nameof(Strings.MainToastGpsPutBackFailedFormat), Path.GetFileName(path)));
            return;
        }

        Toast(Strings.MainToastGpsPutBack);
    }

    private async Task StripMetadataAsync(MetadataStripCategory categories)
    {
        if (CurrentPath is null || IsOperationBusy) return;
        var path = CurrentPath;
        var label = MetadataEditService.CategoryLabel(categories);

        BeginOperationStatus(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.MainOpStrippingMetadata, label),
            Strings.Format(nameof(Strings.MainOpDetailUpdatingFormat), Path.GetFileName(path)));
        try
        {
            string? backupPath = null;
            var result = await Task.Run(() => MetadataEditService.StripMetadata(
                path,
                categories,
                () => backupPath = WritebackGuardService.EnsureBackup(path, _settings)));
            if (result.RemovedCount == 0)
            {
                Toast(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    Strings.MainToastNoMetadataFound, label));
            }
            else
            {
                _recoveryCenter.RecordWriteback(
                    path,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.MainMetadataWriteback, label),
                    result.Describe(result.RemovedCount == 1
                        ? Strings.Format(nameof(Strings.MainMetadataWritebackDetailOneFormat), label, Path.GetFileName(path))
                        : Strings.Format(nameof(Strings.MainMetadataWritebackDetailManyFormat), result.RemovedCount, label, Path.GetFileName(path))),
                    backupPath);
                _preload.Reset();
                LoadCurrent();
                Toast(result.Describe(Strings.FormatPlural("MainToastMetadataStripped", result.RemovedCount, label, result.RemovedCount), toast: true));
            }
        }
        catch (InPlaceEditRefusedException ex)
        {
            Toast(ex.Message);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not strip metadata category {Category} from {Path}", label, path);
            Toast(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                Strings.MainToastMetadataStripFailed, label));
        }
        finally
        {
            EndOperationStatus();
        }
    }

    private async Task ExtractMotionVideoAsync()
    {
        if (CurrentPath is null) return;
        var path = CurrentPath;

        if (_motionPhoto is not null)
        {
            var output = await Task.Run(() => MotionPhotoService.ExtractEmbeddedVideo(path, _motionPhoto));
            if (output is not null)
                Toast(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    Strings.MainToastMotionVideoExtracted, Path.GetFileName(output)));
            else
                Toast(Strings.MainToastMotionVideoFailed);
        }
        else if (CompanionVideoPath is not null)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = CompanionVideoPath,
                    UseShellExecute = true
                });
                Toast(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    Strings.MainToastCompanionVideoOpened, Path.GetFileName(CompanionVideoPath)));
            }
            catch
            {
                Toast(Strings.MainToastCompanionVideoFailed);
            }
        }
    }

    private async Task PlayMotionVideoAsync()
    {
        if (CurrentPath is null) return;
        var path = CurrentPath;
        StopMotionVideo();

        if (_motionPhoto is not null)
        {
            var tempDir = AppStorage.TryGetAppDirectory("motion-video");
            if (tempDir is null) return;
            Directory.CreateDirectory(tempDir);
            var output = await Task.Run(() => MotionPhotoService.ExtractEmbeddedVideo(path, _motionPhoto, tempDir));
            if (output is not null)
                MotionVideoPath = output;
            else
                Toast(Strings.MainToastMotionVideoFailed);
        }
        else if (CompanionVideoPath is not null)
        {
            MotionVideoPath = CompanionVideoPath;
        }
    }

    private void StopMotionVideo()
    {
        var previous = _motionVideoPath;
        MotionVideoPath = null;
        if (previous is not null && previous.Contains("motion-video", StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(previous); } catch { }
        }
    }

    // Item 61: silent reload used by the external-edit debounce so the position/rotation state
    // is preserved but no "Reloaded" toast is emitted. The caller decides whether to show a
    // success message based on the returned decode result.
    private Task<bool> ReloadCurrentSilentAsync()
        => ReloadCurrentPreservingViewStateAsync(resetPreload: true);

    private bool ReloadCurrentPreservingViewState(bool resetPreload)
    {
        var savedRotation = Rotation;
        var savedFlipH = FlipHorizontal;
        var savedFlipV = FlipVertical;
        if (resetPreload)
            _preload.Reset();
        var loaded = LoadCurrent();
        Rotation = savedRotation;
        FlipHorizontal = savedFlipH;
        FlipVertical = savedFlipV;
        return loaded;
    }

    private async Task<bool> ReloadCurrentPreservingViewStateAsync(bool resetPreload)
    {
        var savedRotation = Rotation;
        var savedFlipH = FlipHorizontal;
        var savedFlipV = FlipVertical;
        if (resetPreload)
            _preload.Reset();
        var loaded = await LoadCurrentAsync();
        Rotation = savedRotation;
        FlipHorizontal = savedFlipH;
        FlipVertical = savedFlipV;
        return loaded;
    }

    private void RefreshFolder()
    {
        _nav.Refresh();
        RefreshFromNav();
        Toast(Strings.MainToastFolderRefreshed);
    }

    private bool RefreshFromNav() => LoadCurrent();

    private void ClearCurrentState()
    {
        StopSlideshow(showToast: false);
        _renameEditor.StopTimer();
        _externalEditReload.Disarm();
        IsColorInverted = false;
        IsPinnedOverlayMode = false;
        ClearCompareMode(showToast: false);
        CurrentTilePyramid = null;
        SetCurrentImageWithChannel(null);
        CurrentAnimation = null;
        CurrentPath = null;
        PixelWidth = PixelHeight = 0;
        _fileSize = 0;
        Rotation = 0;
        FlipHorizontal = false;
        FlipVertical = false;
        ClearLoadError();
        DecoderUsed = null;
        CurrentToneMapping = ToneMapping.None;
        ClearInspectorState();
        IsSelectionMode = false;
        ClearCanvasSelection();
        IsCropMode = false;
        ClearCropSelection();
        IsExposureBrushMode = false;
        ClearExposureBrushStrokes(showToast: false);
        IsRedEyeCorrectionMode = false;
        ClearRedEyeCorrectionMarks(showToast: false);
        IsRetouchMode = false;
        ClearRetouchState(showToast: false);
        ResetPageState();
        StopMotionVideo();
        _motionPhoto = null;
        CompanionVideoPath = null;
        Raise(nameof(IsMotionPhoto));
        Raise(nameof(CompanionVideoPath));
        ClearPhotoMetadata();
        ClearColorAnalysis();
        ClearC2paInspection();
        _stack.Clear();
        _folderPreview.Clear();
        RenameStatus = RenameStatusKind.Idle;
        SyncRenameEditorFromDisk();
        Raise(nameof(FileSizeText));
        Raise(nameof(DimensionsText));
        CommandManager.InvalidateRequerySuggested();
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {units[i]}";
    }

    private static IReadOnlyList<RecoverySidecarMove> BuildRecoverySidecarMoves(ImageFileTransferResult result)
    {
        if (result.SidecarDestinationPaths.Count == 0)
            return [];

        var moves = new List<RecoverySidecarMove>();
        var sourceDirectory = Path.GetDirectoryName(result.SourcePath);
        var sourceStem = Path.GetFileNameWithoutExtension(result.SourcePath);
        foreach (var sidecarDestination in result.SidecarDestinationPaths)
        {
            if (string.IsNullOrWhiteSpace(sidecarDestination))
                continue;

            if (sidecarDestination.Equals(result.DestinationPath + ".xmp", StringComparison.OrdinalIgnoreCase))
            {
                moves.Add(new RecoverySidecarMove(result.SourcePath + ".xmp", sidecarDestination));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(sourceDirectory) &&
                !string.IsNullOrWhiteSpace(sourceStem) &&
                Path.GetFileName(sidecarDestination).Equals(
                    Path.GetFileNameWithoutExtension(result.DestinationPath) + ".xmp",
                    StringComparison.OrdinalIgnoreCase))
            {
                moves.Add(new RecoverySidecarMove(Path.Combine(sourceDirectory, sourceStem + ".xmp"), sidecarDestination));
            }
        }

        return moves;
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        FlushPendingRename();
        _isDisposed = true;

        _renameEditor.Dispose();
        _toastTimer.Stop();
        _animationTimer.Stop();
        _hintTimer.Stop();
        _photoCullingOverlayCts?.Cancel();
        _photoCullingOverlayCts?.Dispose();
        _photoCullingOverlayCts = null;
        _galleryStackCts?.Cancel();
        ClearContinuousArchivePages();
        _slideshow.Dispose();
        _listenService?.Dispose();
        _externalEditReload.Dispose();

        AsyncRelayCommand.CommandFaulted -= OnCommandFaulted;
        BackgroundJobsService.Changed -= OnBackgroundJobsChanged;
        _nav.ListChanged -= OnDirectoryListChanged;
        _nav.FileChanged -= OnDirectoryFileChanged;
        _ocrWorkflow.Dispose();
        _photoMetadata.Dispose();
        _metadataEditor.Dispose();
        _colorAnalysis.Dispose();
        _c2paInspection.Dispose();
        _stack.Dispose();
        _folderPreview.Dispose();
        _preload.Dispose();
        _nav.Dispose();
        _archiveReader.Dispose();

        GC.SuppressFinalize(this);
    }
}

