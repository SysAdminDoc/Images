using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Images.Localization;
using Images.Services;

namespace Images.ViewModels;

/// <summary>
/// Backing ViewModel for the Settings window.  Each property reads and
/// writes SettingsService directly so changes take effect immediately
/// without requiring an explicit OK/Apply step.
/// </summary>
public sealed class SettingsViewModel : INotifyPropertyChanged
{
    public enum SettingsStatusToneKind { Info, Success, Warning }

    private readonly SettingsService _settings;
    private readonly CommandShortcutService _shortcutService;
    private readonly SettingsTransferService _settingsTransfer;
    private readonly LocalDataStoreRegistry _localDataStores;
    private readonly PluginService _plugins;
    private readonly ScriptActionService _scripts;
    private readonly RecoveryCenterService _recovery;
    private OcrCapabilityService.OcrCapabilityStatus _ocrStatus = OcrCapabilityService.GetStatus();
    private string? _settingsStatusText;
    private SettingsStatusToneKind _settingsStatusTone = SettingsStatusToneKind.Info;

    public SettingsViewModel()
        : this(SettingsService.Instance)
    {
    }

    internal SettingsViewModel(
        SettingsService settings,
        LocalDataStoreRegistry? localDataStores = null,
        SettingsTransferService? settingsTransfer = null,
        PluginService? plugins = null,
        ScriptActionService? scripts = null,
        RecoveryCenterService? recovery = null)
    {
        _settings = settings;
        _shortcutService = new CommandShortcutService(settings);
        _settingsTransfer = settingsTransfer ?? new SettingsTransferService(settings);
        _localDataStores = localDataStores ?? new LocalDataStoreRegistry();
        _plugins = plugins ?? new PluginService(settings);
        _scripts = scripts ?? new ScriptActionService(settings);
        _recovery = recovery ?? new RecoveryCenterService();
        RefreshOcrStatusCommand = new RelayCommand(RefreshOcrStatus);
        OpenOcrLanguageSettingsCommand = new RelayCommand(OpenOcrLanguageSettings);
        OpenAppDataCommand = new RelayCommand(OpenAppData);
        OpenLogsCommand = new RelayCommand(OpenLogs);
        RefreshStorageDetailCommand = new RelayCommand(RefreshStorageDetail);
        ClearThumbnailCacheCommand = new RelayCommand(ClearThumbnailCache);
        ClearLogsCommand = new RelayCommand(ClearLogs);
        ClearRecoveryLogCommand = new RelayCommand(ClearRecoveryLog);
        ClearNetworkLogCommand = new RelayCommand(ClearNetworkLog);
        ClearDerivedDataCommand = new RelayCommand(ClearDerivedData);
        ApplyShortcutCommand = new RelayCommand(ApplyShortcut, p => p is ShortcutSettingRow);
        ResetShortcutCommand = new RelayCommand(ResetShortcut, p => p is ShortcutSettingRow);
        RefreshPluginsCommand = new RelayCommand(() => _ = RefreshPluginsAsync(showStatus: true));
        OpenPluginsFolderCommand = new RelayCommand(() => OpenStoragePath(_plugins.PluginRoot, Strings.SettingsPluginsFolderOpenedStatus));
        RefreshScriptsCommand = new RelayCommand(() => _ = RefreshScriptsAsync(showStatus: true));
        OpenScriptsFolderCommand = new RelayCommand(OpenScriptsFolder);
        AddSampleScriptsCommand = new RelayCommand(() => _ = AddSampleScriptsAsync());
        AddWatchFolderCommand = new RelayCommand(AddWatchFolder);
        RemoveWatchFolderCommand = new RelayCommand(RemoveWatchFolder, p => p is WatchFolderRow);
        LoadWatchFolders();
        RefreshShortcutRows();
        RefreshStorageDetail();
        PluginsLoaded = RefreshPluginsAsync();
        ScriptsLoaded = RefreshScriptsAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ---- Language ----

    /// <summary>
    /// Available locale options for the language picker. Each item is a display-name / IETF-tag
    /// pair. Empty string = system default (whatever <see cref="CultureInfo.CurrentUICulture"/>
    /// resolves to at startup).
    /// </summary>
    public IReadOnlyList<LocaleOption> AvailableLocales { get; } = new[]
    {
        new LocaleOption(Strings.SettingsLanguageSystemDefault, string.Empty),
        new LocaleOption("English", "en"),
    };

    public IReadOnlyList<ThemeOption> AvailableThemes { get; } =
    [
        new ThemeOption(Strings.SettingsThemeDark, "dark"),
        new ThemeOption(Strings.SettingsThemeLight, "latte"),
        new ThemeOption(Strings.SettingsThemeHighContrast, "high-contrast"),
        new ThemeOption(Strings.SettingsThemeSystem, "system"),
    ];

    public LocaleOption SelectedLocale
    {
        get
        {
            var persisted = _settings.GetString(Keys.Locale, string.Empty) ?? string.Empty;
            foreach (var opt in AvailableLocales)
            {
                if (string.Equals(opt.Tag, persisted, StringComparison.OrdinalIgnoreCase))
                    return opt;
            }
            return AvailableLocales[0];
        }
        set
        {
            var tag = value.Tag;
            _settings.SetString(Keys.Locale, tag);

            // Apply to the static Culture immediately so any runtime-generated strings (code-behind,
            // toasts, status messages) pick up the new locale for the remainder of this session.
            Strings.Culture = string.IsNullOrEmpty(tag)
                ? null
                : new CultureInfo(tag);

            Raise(nameof(SelectedLocale));
            SetStatus(Strings.SettingsLanguageRestartNotice, SettingsStatusToneKind.Warning);
        }
    }

    /// <summary>True while Windows High Contrast is on; it overrides the theme list, which says so.</summary>
    public bool ThemeLockedBySystem => System.Windows.SystemParameters.HighContrast;

    public ThemeOption SelectedTheme
    {
        get
        {
            var persisted = _settings.GetString(Keys.ThemeMode, "dark") ?? "dark";
            return AvailableThemes.FirstOrDefault(option =>
                       string.Equals(option.Key, persisted, StringComparison.OrdinalIgnoreCase))
                   ?? AvailableThemes[0];
        }
        set
        {
            if (value is null) return;

            _settings.SetString(Keys.ThemeMode, value.Key);
            ThemeService.ApplyFromSettings(_settings);
            Raise(nameof(SelectedTheme));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsThemeChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    public IReadOnlyList<LoupeMagnificationOption> AvailableLoupeMagnifications { get; } =
    [
        new LoupeMagnificationOption("2×", 2.0),
        new LoupeMagnificationOption("3×", 3.0),
        new LoupeMagnificationOption("4×", 4.0),
        new LoupeMagnificationOption("6×", 6.0),
    ];

    public IReadOnlyList<ToneMapOption> AvailableToneMapOperators { get; } =
    [
        new ToneMapOption(Strings.SettingsToneMapReinhard, ToneMapOperator.Reinhard),
        new ToneMapOption(Strings.SettingsToneMapHable, ToneMapOperator.Hable),
        new ToneMapOption(Strings.SettingsToneMapAces, ToneMapOperator.Aces),
    ];

    public LoupeMagnificationOption SelectedLoupeMagnification
    {
        get
        {
            var persisted = _settings.GetDouble(Keys.LoupeFactor, 2.0);
            return AvailableLoupeMagnifications.FirstOrDefault(option =>
                       Math.Abs(option.Factor - persisted) < 0.01)
                   ?? AvailableLoupeMagnifications[0];
        }
        set
        {
            if (value is null) return;
            _settings.SetDouble(Keys.LoupeFactor, value.Factor);
            Raise(nameof(SelectedLoupeMagnification));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsLoupeMagnificationChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    public ToneMapOption SelectedToneMapOperator
    {
        get
        {
            var persisted = ToneMapService.ParseOperator(
                _settings.GetString(Keys.HdrToneMapOperator, ToneMapOperator.Reinhard.ToString()));
            return AvailableToneMapOperators.First(option => option.Operator == persisted);
        }
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.HdrToneMapOperator, value.Operator.ToString());
            ImageLoader.HdrToneMapOperator = value.Operator;
            Raise(nameof(SelectedToneMapOperator));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsToneMapChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    public IReadOnlyList<OcioDisplayOption> AvailableOcioDisplays { get; } =
    [
        new OcioDisplayOption(Strings.SettingsOcioDisplayAutomatic, OcioDisplay.Automatic),
        new OcioDisplayOption(Strings.SettingsOcioDisplaySrgb, OcioDisplay.Srgb),
        new OcioDisplayOption(Strings.SettingsOcioDisplayP3, OcioDisplay.DisplayP3),
    ];

    public OcioDisplayOption SelectedOcioDisplay
    {
        get
        {
            var persisted = ToneMapService.ParseDisplay(_settings.GetString(Keys.HdrOcioDisplay, nameof(OcioDisplay.Automatic)));
            return AvailableOcioDisplays.First(option => option.Display == persisted);
        }
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.HdrOcioDisplay, value.Display.ToString());
            // The main window re-decodes the open picture when settings close.
            ToneMapService.ViewDisplay = value.Display;
            Raise(nameof(SelectedOcioDisplay));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsOcioDisplayChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    public bool HdrOcioView
    {
        get => _settings.GetBool(Keys.HdrOcioView, false);
        set
        {
            _settings.SetBool(Keys.HdrOcioView, value);
            // The main window re-decodes the open picture when settings close.
            ToneMapService.ViewTransformEnabled = value;
            Raise(nameof(HdrOcioView));
            if (!value)
                SetStatus(Strings.SettingsHdrViewOffStatus, SettingsStatusToneKind.Success);
            else if (ToneMapService.ViewTransform is not null)
                SetStatus(Strings.SettingsHdrViewOnStatus, SettingsStatusToneKind.Success);
            else
                SetStatus(Strings.SettingsHdrViewMissingStatus, SettingsStatusToneKind.Warning);
        }
    }

    // ---- Soft proof (V140-131) ----

    /// <summary>The output ICC profile the main window proofs against.</summary>
    public string SoftProofProfile
    {
        get => _settings.GetString(Keys.SoftProofProfile) ?? string.Empty;
        set
        {
            var path = (value ?? string.Empty).Trim().Trim('"');
            _settings.SetString(Keys.SoftProofProfile, path);
            Raise(nameof(SoftProofProfile));
            if (path.Length == 0)
            {
                SetStatus(Strings.SettingsSoftProofProfileClearedStatus, SettingsStatusToneKind.Success);
                return;
            }

            if (SoftProofService.Load(path, SoftProofIntent.RelativeColorimetric, false, false, null, out var reason) is { } loaded)
                SetStatus(Strings.Format(nameof(Strings.SettingsSoftProofProfileStatusFormat), loaded.ProfileName), SettingsStatusToneKind.Success);
            else
                SetStatus(Strings.Format(nameof(Strings.SettingsSoftProofProfileInvalidFormat), reason ?? string.Empty), SettingsStatusToneKind.Warning);
        }
    }

    public IReadOnlyList<SoftProofIntentOption> AvailableSoftProofIntents { get; } =
    [
        new SoftProofIntentOption(Strings.SettingsSoftProofIntentRelative, SoftProofIntent.RelativeColorimetric),
        new SoftProofIntentOption(Strings.SettingsSoftProofIntentPerceptual, SoftProofIntent.Perceptual),
    ];

    public SoftProofIntentOption SelectedSoftProofIntent
    {
        get
        {
            var persisted = Enum.TryParse<SoftProofIntent>(_settings.GetString(Keys.SoftProofIntent), out var intent)
                ? intent
                : SoftProofIntent.RelativeColorimetric;
            return AvailableSoftProofIntents.First(option => option.Intent == persisted);
        }
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.SoftProofIntent, value.Intent.ToString());
            Raise(nameof(SelectedSoftProofIntent));
            SetStatus(Strings.SettingsSoftProofChangedStatus, SettingsStatusToneKind.Success);
        }
    }

    public bool SoftProofBlackPoint
    {
        get => _settings.GetBool(Keys.SoftProofBlackPoint, true);
        set
        {
            _settings.SetBool(Keys.SoftProofBlackPoint, value);
            Raise(nameof(SoftProofBlackPoint));
            SetStatus(Strings.SettingsSoftProofChangedStatus, SettingsStatusToneKind.Success);
        }
    }

    public bool SoftProofGamutWarning
    {
        get => _settings.GetBool(Keys.SoftProofGamutWarning, false);
        set
        {
            _settings.SetBool(Keys.SoftProofGamutWarning, value);
            Raise(nameof(SoftProofGamutWarning));
            SetStatus(Strings.SettingsSoftProofChangedStatus, SettingsStatusToneKind.Success);
        }
    }

    // ---- Watch folders (V50-07) ----

    /// <summary>Off by default; the main window starts or stops the watch when Settings closes.</summary>
    public bool WatchFoldersEnabled
    {
        get => _settings.GetBool(Keys.WatchFoldersEnabled, false);
        set
        {
            _settings.SetBool(Keys.WatchFoldersEnabled, value);
            Raise(nameof(WatchFoldersEnabled));
            SetStatus(value ? Strings.SettingsWatchFoldersOnStatus : Strings.SettingsWatchFoldersOffStatus, SettingsStatusToneKind.Success);
        }
    }

    public ObservableCollection<WatchFolderRow> WatchFolders { get; } = new();

    public bool HasWatchFolders => WatchFolders.Count > 0;

    private string _newWatchFolder = string.Empty;
    private string _newWatchPreset = string.Empty;
    private string _newWatchOutput = string.Empty;

    public string NewWatchFolder
    {
        get => _newWatchFolder;
        set { _newWatchFolder = value ?? string.Empty; Raise(nameof(NewWatchFolder)); }
    }

    public string NewWatchPreset
    {
        get => _newWatchPreset;
        set { _newWatchPreset = value ?? string.Empty; Raise(nameof(NewWatchPreset)); }
    }

    public string NewWatchOutput
    {
        get => _newWatchOutput;
        set { _newWatchOutput = value ?? string.Empty; Raise(nameof(NewWatchOutput)); }
    }

    public ICommand AddWatchFolderCommand { get; }
    public ICommand RemoveWatchFolderCommand { get; }

    private void LoadWatchFolders()
    {
        WatchFolders.Clear();
        foreach (var rule in WatchFolderRule.ParseList(_settings.GetString(Keys.WatchFolders)))
            WatchFolders.Add(new WatchFolderRow(rule));
        Raise(nameof(HasWatchFolders));
    }

    private void SaveWatchFolders()
    {
        _settings.SetString(Keys.WatchFolders, WatchFolderRule.SerializeList(WatchFolders.Select(row => row.Rule)));
        Raise(nameof(HasWatchFolders));
    }

    private void AddWatchFolder()
    {
        static string Clean(string value) => value.Trim().Trim('"');
        var rule = new WatchFolderRule(Clean(NewWatchFolder), Clean(NewWatchPreset), Clean(NewWatchOutput));
        if (rule.Problem() is { } problem)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsWatchFolderProblemFormat), problem), SettingsStatusToneKind.Warning);
            return;
        }

        var folder = WatchFolderRule.Normalize(rule.Folder);
        if (WatchFolders.Any(row => WatchFolderRule.Normalize(row.Rule.Folder).Equals(folder, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus(Strings.SettingsWatchFolderDuplicate, SettingsStatusToneKind.Warning);
            return;
        }

        WatchFolders.Add(new WatchFolderRow(rule));
        SaveWatchFolders();
        NewWatchFolder = NewWatchPreset = NewWatchOutput = string.Empty;
        SetStatus(Strings.Format(nameof(Strings.SettingsWatchFolderAddedFormat), rule.Folder), SettingsStatusToneKind.Success);
    }

    private void RemoveWatchFolder(object? parameter)
    {
        if (parameter is not WatchFolderRow row)
            return;
        var index = WatchFolders.IndexOf(row);
        if (index < 0)
            return;

        WatchFolders.RemoveAt(index);
        SaveWatchFolders();
        SetStatus(Strings.Format(nameof(Strings.SettingsWatchFolderRemovedFormat), row.Rule.Folder), SettingsStatusToneKind.Success);
        // V140-285: Undo puts the rule back in its place while it's offered.
        StatusUndo.Offer(() =>
        {
            WatchFolders.Insert(Math.Min(index, WatchFolders.Count), row);
            SaveWatchFolders();
            SetStatus(Strings.Format(nameof(Strings.SettingsWatchFolderRestoredFormat), row.Rule.Folder), SettingsStatusToneKind.Success);
        });
    }

    // ---- File changes ----

    public IReadOnlyList<ThemeOption> AvailableWritebackBackupModes { get; } =
    [
        new ThemeOption(Strings.SettingsWritebackBackupAppLocal, "app-local"),
        new ThemeOption(Strings.SettingsWritebackBackupSameFolder, "same-folder"),
        new ThemeOption(Strings.SettingsWritebackBackupOff, "none"),
    ];

    public ThemeOption SelectedWritebackBackupMode
    {
        get
        {
            var key = WritebackGuardService.GetBackupMode(_settings) switch
            {
                WritebackBackupMode.None => "none",
                WritebackBackupMode.SameFolder => "same-folder",
                _ => "app-local",
            };
            return AvailableWritebackBackupModes.First(option => option.Key == key);
        }
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.WritebackBackupPolicy, value.Key);
            Raise(nameof(SelectedWritebackBackupMode));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsWritebackBackupChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    public IReadOnlyList<ThemeOption> AvailableWritebackBackupCaps { get; } =
    [
        new ThemeOption("500 MB", "500"),
        new ThemeOption("2 GB", "2048"),
        new ThemeOption("10 GB", "10240"),
    ];

    public ThemeOption SelectedWritebackBackupCap
    {
        get
        {
            var megabytes = _settings.GetInt(Keys.WritebackBackupCapMb, WritebackGuardService.DefaultBackupCapMegabytes)
                .ToString(CultureInfo.InvariantCulture);
            return AvailableWritebackBackupCaps.FirstOrDefault(option => option.Key == megabytes)
                ?? AvailableWritebackBackupCaps[1];
        }
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.WritebackBackupCapMb, value.Key);
            Raise(nameof(SelectedWritebackBackupCap));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsWritebackBackupCapChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    // ---- Viewer ----

    public bool RememberWindowPlacement
    {
        get => _settings.GetBool(Keys.RememberWindowPlacement, true);
        set
        {
            _settings.SetBool(Keys.RememberWindowPlacement, value);
            Raise(nameof(RememberWindowPlacement));
            SetStatus(
                value ? Strings.SettingsRememberWindowOnStatus : Strings.SettingsRememberWindowOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool IndexPhotoText
    {
        get => _settings.GetBool(Keys.PhotoTextIndex, false);
        set
        {
            _settings.SetBool(Keys.PhotoTextIndex, value);
            if (value)
                _ = PhotoTextIndexer.Shared.Start();
            else
                _ = PhotoTextIndexer.Shared.Stop();
            Raise(nameof(IndexPhotoText));
            SetStatus(
                value ? Strings.SettingsPhotoTextIndexOnStatus : Strings.SettingsPhotoTextIndexOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public string PhotoTextIndexState
    {
        get
        {
            var indexer = PhotoTextIndexer.Shared;
            if (indexer.OcrMissing)
                return Strings.SettingsPhotoTextIndexOcrMissing;
            if (indexer.IsPaused)
                return Strings.Format(nameof(Strings.SettingsPhotoTextIndexPausedFormat), indexer.Done, indexer.Total);
            if (indexer.IsRunning)
                return Strings.Format(nameof(Strings.SettingsPhotoTextIndexProgressFormat), indexer.Done, indexer.Total);
            return IndexPhotoText && indexer.Total > 0 && indexer.Done == indexer.Total
                ? CloudFileState.WithNote(Strings.SettingsPhotoTextIndexIdle, indexer.LeftInCloud)
                : "";
        }
    }

    public bool CanPausePhotoTextIndex => PhotoTextIndexer.Shared.IsRunning;

    public string PhotoTextIndexPauseLabel
        => PhotoTextIndexer.Shared.IsPaused ? Strings.SettingsPhotoTextIndexResume : Strings.SettingsPhotoTextIndexPause;

    public void TogglePhotoTextIndexPause()
    {
        if (PhotoTextIndexer.Shared.IsPaused)
            PhotoTextIndexer.Shared.Resume();
        else
            PhotoTextIndexer.Shared.Pause();
        RaisePhotoTextIndexState();
    }

    internal void WatchPhotoTextIndex(bool watch)
    {
        if (watch)
            PhotoTextIndexer.Shared.StateChanged += OnPhotoTextIndexChanged;
        else
            PhotoTextIndexer.Shared.StateChanged -= OnPhotoTextIndexChanged;
    }

    private void OnPhotoTextIndexChanged(object? sender, EventArgs e)
        => System.Windows.Application.Current?.Dispatcher.BeginInvoke(RaisePhotoTextIndexState);

    private void RaisePhotoTextIndexState()
    {
        Raise(nameof(PhotoTextIndexState));
        Raise(nameof(CanPausePhotoTextIndex));
        Raise(nameof(PhotoTextIndexPauseLabel));
    }

    public bool ReuseWindow
    {
        get => _settings.GetBool(Keys.ReuseWindow, false);
        set
        {
            _settings.SetBool(Keys.ReuseWindow, value);
            Raise(nameof(ReuseWindow));
            SetStatus(
                value ? Strings.SettingsReuseWindowOnStatus : Strings.SettingsReuseWindowOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool WheelNavigation
    {
        get => _settings.GetBool(Keys.WheelNavigation, false);
        set
        {
            _settings.SetBool(Keys.WheelNavigation, value);
            Raise(nameof(WheelNavigation));
            SetStatus(
                value ? Strings.SettingsWheelNavigationOnStatus : Strings.SettingsWheelNavigationOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool DontEnlargeSmallPictures
    {
        get => _settings.GetBool(Keys.DontEnlargeSmallPictures, false);
        set
        {
            _settings.SetBool(Keys.DontEnlargeSmallPictures, value);
            Raise(nameof(DontEnlargeSmallPictures));
            SetStatus(
                value ? Strings.SettingsDontEnlargeSmallOnStatus : Strings.SettingsDontEnlargeSmallOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool FollowExplorerSort
    {
        get => _settings.GetBool(Keys.FollowExplorerSort, true);
        set
        {
            _settings.SetBool(Keys.FollowExplorerSort, value);
            Raise(nameof(FollowExplorerSort));
            SetStatus(
                value ? Strings.SettingsFollowExplorerSortOnStatus : Strings.SettingsFollowExplorerSortOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool RestoreLastSession
    {
        get => _settings.GetBool(Keys.RestoreLastSession, false);
        set
        {
            _settings.SetBool(Keys.RestoreLastSession, value);
            Raise(nameof(RestoreLastSession));
            SetStatus(
                value ? Strings.SettingsRestoreSessionOnStatus : Strings.SettingsRestoreSessionOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    /// <summary>The usual choices, plus the saved number when it is a different one.</summary>
    public IReadOnlyList<ThemeOption> AvailableSemanticSearchLimits
        => SemanticSearchService.MaxSearchCandidateChoices
            .Append(SemanticSearchService.GetMaxSearchCandidates(_settings))
            .Distinct()
            .Order()
            .Select(ToSemanticSearchLimitOption)
            .ToArray();

    public ThemeOption SelectedSemanticSearchLimit
    {
        get => ToSemanticSearchLimitOption(SemanticSearchService.GetMaxSearchCandidates(_settings));
        set
        {
            if (value is null) return;
            _settings.SetString(Keys.SemanticSearchMaxCandidates, value.Key);
            Raise(nameof(SelectedSemanticSearchLimit));
            SetStatus(
                Strings.Format(nameof(Strings.SettingsSemanticSearchLimitChangedStatusFormat), value.DisplayName),
                SettingsStatusToneKind.Success);
        }
    }

    private static ThemeOption ToSemanticSearchLimitOption(int limit)
        => new(limit.ToString("N0", CultureInfo.CurrentCulture), limit.ToString(CultureInfo.InvariantCulture));

    public bool ColorManagedDisplay
    {
        get => _settings.GetBool(Keys.ColorManagement, false);
        set
        {
            _settings.SetBool(Keys.ColorManagement, value);
            // Static loader flag takes effect on the next image decode.
            ImageLoader.ColorManagedDisplay = value;
            Raise(nameof(ColorManagedDisplay));
            SetStatus(
                value ? Strings.SettingsColorManagementOnStatus : Strings.SettingsColorManagementOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool FilmstripVisibleOnStartup
    {
        get => _settings.GetBool(Keys.FilmstripVisible, true);
        set
        {
            _settings.SetBool(Keys.FilmstripVisible, value);
            Raise(nameof(FilmstripVisibleOnStartup));
            SetStatus(
                value ? Strings.SettingsFilmstripOnStatus : Strings.SettingsFilmstripOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool MetadataHudVisibleOnStartup
    {
        get => _settings.GetBool(Keys.MetadataHudVisible, false);
        set
        {
            _settings.SetBool(Keys.MetadataHudVisible, value);
            Raise(nameof(MetadataHudVisibleOnStartup));
            SetStatus(
                value ? Strings.SettingsMetadataHudOnStatus : Strings.SettingsMetadataHudOffStatus,
                SettingsStatusToneKind.Success);
        }
    }


    public bool SiblingFolderAutoSwitch
    {
        get => _settings.GetBool(Keys.SiblingFolderAutoSwitch, false);
        set
        {
            _settings.SetBool(Keys.SiblingFolderAutoSwitch, value);
            Raise(nameof(SiblingFolderAutoSwitch));
            SetStatus(
                value ? Strings.SettingsSiblingFolderOnStatus : Strings.SettingsSiblingFolderOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool PairRawAndJpeg
    {
        get => _settings.GetBool(Keys.PairRawAndJpeg, false);
        set
        {
            _settings.SetBool(Keys.PairRawAndJpeg, value);
            Raise(nameof(PairRawAndJpeg));
            SetStatus(
                value ? Strings.SettingsRawJpegPairOnStatus : Strings.SettingsRawJpegPairOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool GalleryShowMarks
    {
        get => _settings.GetBool(Keys.GalleryShowMarks, true);
        set
        {
            _settings.SetBool(Keys.GalleryShowMarks, value);
            Raise(nameof(GalleryShowMarks));
            SetStatus(
                value ? Strings.SettingsGalleryMarksOnStatus : Strings.SettingsGalleryMarksOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool GalleryStackBursts
    {
        get => _settings.GetBool(Keys.GalleryStackBursts, true);
        set
        {
            _settings.SetBool(Keys.GalleryStackBursts, value);
            Raise(nameof(GalleryStackBursts));
            SetStatus(
                value ? Strings.SettingsGalleryStacksOnStatus : Strings.SettingsGalleryStacksOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool StopAtEnds
    {
        get => _settings.GetBool(Keys.StopAtEnds, false);
        set
        {
            _settings.SetBool(Keys.StopAtEnds, value);
            Raise(nameof(StopAtEnds));
            SetStatus(
                value ? Strings.SettingsStopAtEndsOnStatus : Strings.SettingsStopAtEndsOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool KeepModifiedDate
    {
        get => _settings.GetBool(Keys.KeepModifiedDate, false);
        set
        {
            _settings.SetBool(Keys.KeepModifiedDate, value);
            Raise(nameof(KeepModifiedDate));
            SetStatus(
                value ? Strings.SettingsKeepModifiedDateOnStatus : Strings.SettingsKeepModifiedDateOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool ExcludeFromCapture
    {
        get => _settings.GetBool(Keys.ExcludeFromCapture, false);
        set
        {
            _settings.SetBool(Keys.ExcludeFromCapture, value);
            WindowCaptureGuard.SetEnabled(value);
            Raise(nameof(ExcludeFromCapture));
            SetStatus(
                value ? Strings.SettingsCaptureGuardOnStatus : Strings.SettingsCaptureGuardOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    // V140-279: until the user chooses, Reduce motion follows Windows' Animation effects switch.
    public bool ReduceMotion
    {
        get => MotionPolicy.Resolve(_settings, SystemParameters.ClientAreaAnimation);
        set
        {
            _settings.SetBool(Keys.AccessibilityReduceMotion, value);
            MotionPolicy.NotifyChanged();
            Raise(nameof(ReduceMotion));
            SetStatus(
                value ? Strings.SettingsReduceMotionOnStatus : Strings.SettingsReduceMotionOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool ArchiveRightToLeft
    {
        get => _settings.GetBool(Keys.ArchiveRightToLeft, false);
        set
        {
            _settings.SetBool(Keys.ArchiveRightToLeft, value);
            Raise(nameof(ArchiveRightToLeft));
            SetStatus(
                value ? Strings.SettingsArchiveRtlOnStatus : Strings.SettingsArchiveRtlOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool ArchiveOldScanFilter
    {
        get => _settings.GetBool(Keys.ArchiveOldScanFilter, false);
        set
        {
            _settings.SetBool(Keys.ArchiveOldScanFilter, value);
            Raise(nameof(ArchiveOldScanFilter));
            SetStatus(
                value ? Strings.SettingsArchiveCleanScanOnStatus : Strings.SettingsArchiveCleanScanOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool ArchiveSpreadMode
    {
        get => !_settings.GetBool(Keys.ArchiveContinuousMode, false)
            && _settings.GetBool(Keys.ArchiveSpreadMode, false);
        set
        {
            _settings.SetBool(Keys.ArchiveSpreadMode, value);
            if (value)
            {
                _settings.SetBool(Keys.ArchiveContinuousMode, false);
                Raise(nameof(ArchiveContinuousMode));
            }
            Raise(nameof(ArchiveSpreadMode));
            SetStatus(
                value ? Strings.SettingsArchiveSpreadOnStatus : Strings.SettingsArchiveSpreadOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public bool ArchiveContinuousMode
    {
        get => _settings.GetBool(Keys.ArchiveContinuousMode, false);
        set
        {
            _settings.SetBool(Keys.ArchiveContinuousMode, value);
            if (value)
            {
                _settings.SetBool(Keys.ArchiveSpreadMode, false);
                Raise(nameof(ArchiveSpreadMode));
            }
            Raise(nameof(ArchiveContinuousMode));
            SetStatus(
                value ? Strings.SettingsArchiveContinuousOnStatus : Strings.SettingsArchiveContinuousOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    // ---- Plugins ----

    public ObservableCollection<PluginSettingRow> Plugins { get; } = new();

    public bool HasPlugins => Plugins.Count > 0;

    public ICommand RefreshPluginsCommand { get; }

    public ICommand OpenPluginsFolderCommand { get; }

    /// <summary>The first look at the plugins folder, which runs off the UI thread.</summary>
    internal Task PluginsLoaded { get; }

    internal async Task RefreshPluginsAsync(bool showStatus = false)
    {
        var found = await Task.Run(_plugins.Discover);
        Plugins.Clear();
        foreach (var plugin in found)
            Plugins.Add(new PluginSettingRow(plugin, SetPluginEnabledAsync));
        Raise(nameof(HasPlugins));
        if (showStatus)
            SetStatus(Strings.Format(nameof(Strings.SettingsPluginsRefreshedStatusFormat), found.Count), SettingsStatusToneKind.Info);
    }

    internal async Task SetPluginEnabledAsync(PluginSettingRow row, bool enabled)
    {
        PluginInfo plugin;
        try
        {
            plugin = await Task.Run(() => _plugins.SetEnabled(row.Id, enabled));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(
                Strings.Format(nameof(Strings.SettingsPluginEnableFailedFormat), row.DisplayName, ex.Message),
                SettingsStatusToneKind.Warning);
            await RefreshPluginsAsync();
            return;
        }

        row.Update(plugin);
        if (enabled && plugin.State != PluginState.On)
        {
            SetStatus(
                Strings.Format(
                    nameof(Strings.SettingsPluginEnableFailedFormat),
                    plugin.DisplayName,
                    PluginService.DescribeProblem(plugin.Problem, plugin.ProblemDetail)),
                SettingsStatusToneKind.Warning);
            return;
        }

        SetStatus(
            Strings.Format(
                enabled ? nameof(Strings.SettingsPluginEnabledStatusFormat) : nameof(Strings.SettingsPluginDisabledStatusFormat),
                plugin.DisplayName),
            SettingsStatusToneKind.Success);
    }

    // ---- Scripts ----

    public ObservableCollection<PluginSettingRow> Scripts { get; } = new();

    public bool HasScripts => Scripts.Count > 0;

    public ICommand RefreshScriptsCommand { get; }

    public ICommand OpenScriptsFolderCommand { get; }

    public ICommand AddSampleScriptsCommand { get; }

    /// <summary>The first look at the scripts folder, which runs off the UI thread.</summary>
    internal Task ScriptsLoaded { get; }

    internal async Task RefreshScriptsAsync(bool showStatus = false)
    {
        var found = await Task.Run(_scripts.Discover);
        Scripts.Clear();
        foreach (var script in found)
            Scripts.Add(new PluginSettingRow(script, SetScriptEnabledAsync));
        Raise(nameof(HasScripts));
        if (showStatus)
            SetStatus(Strings.Format(nameof(Strings.SettingsScriptsRefreshedStatusFormat), found.Count), SettingsStatusToneKind.Info);
    }

    internal async Task AddSampleScriptsAsync()
    {
        try
        {
            var added = await Task.Run(_scripts.AddSamples);
            await RefreshScriptsAsync();
            SetStatus(Strings.Format(nameof(Strings.SettingsScriptsSamplesAddedStatusFormat), added), SettingsStatusToneKind.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsScriptsSamplesFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }
    }

    internal async Task SetScriptEnabledAsync(PluginSettingRow row, bool enabled)
    {
        PluginInfo script;
        try
        {
            script = await Task.Run(() => _scripts.SetEnabled(row.Id, enabled));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(
                Strings.Format(nameof(Strings.SettingsPluginEnableFailedFormat), row.DisplayName, ex.Message),
                SettingsStatusToneKind.Warning);
            await RefreshScriptsAsync();
            return;
        }

        row.Update(script);
        if (enabled && script.State != PluginState.On)
        {
            SetStatus(
                Strings.Format(
                    nameof(Strings.SettingsPluginEnableFailedFormat),
                    script.DisplayName,
                    PluginService.DescribeProblem(script.Problem, script.ProblemDetail)),
                SettingsStatusToneKind.Warning);
            return;
        }

        SetStatus(
            Strings.Format(
                enabled ? nameof(Strings.SettingsScriptEnabledStatusFormat) : nameof(Strings.SettingsPluginDisabledStatusFormat),
                script.DisplayName),
            SettingsStatusToneKind.Success);
    }

    private void OpenScriptsFolder()
    {
        try
        {
            if (_scripts.ScriptRoot is { } root)
                Directory.CreateDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // OpenStoragePath reports the folder it could not open.
        }

        OpenStoragePath(_scripts.ScriptRoot, Strings.SettingsScriptsFolderOpenedStatus);
    }

    public bool WholeSlideImages
    {
        get => _settings.GetBool(Keys.WholeSlideImages, false);
        set
        {
            _settings.SetBool(Keys.WholeSlideImages, value);
            // Takes effect on the next folder scan and the next file opened.
            WholeSlideService.Enabled = value;
            Raise(nameof(WholeSlideImages));
            if (!value)
                SetStatus(Strings.SettingsWholeSlideOffStatus, SettingsStatusToneKind.Success);
            else if (WholeSlideService.IsStaged())
                SetStatus(Strings.SettingsWholeSlideOnStatus, SettingsStatusToneKind.Success);
            else
                SetStatus(Strings.SettingsWholeSlideMissingStatus, SettingsStatusToneKind.Warning);
        }
    }

    public bool WasmWebpSandbox
    {
        get => _settings.GetBool(Keys.WasmWebpSandbox, false);
        set
        {
            _settings.SetBool(Keys.WasmWebpSandbox, value);
            WasmDecodeSandbox.Enabled = value;
            Raise(nameof(WasmWebpSandbox));
            if (!value)
                SetStatus(Strings.SettingsWasmSandboxOffStatus, SettingsStatusToneKind.Success);
            else if (WasmDecodeSandbox.IsAvailable)
                SetStatus(Strings.SettingsWasmSandboxOnStatus, SettingsStatusToneKind.Success);
            else
                SetStatus(Strings.SettingsWasmSandboxMissingStatus, SettingsStatusToneKind.Warning);
        }
    }

    public bool StreamTiffPyramids
    {
        get => _settings.GetBool(Keys.StreamTiffPyramids, false);
        set
        {
            _settings.SetBool(Keys.StreamTiffPyramids, value);
            // Takes effect on the next huge TIFF opened; pyramids already built are kept.
            TileService.StreamTiffs = value;
            Raise(nameof(StreamTiffPyramids));
        }
    }

    public bool OpenImageIoSidecar
    {
        get => _settings.GetBool(Keys.OiioSidecar, false);
        set
        {
            _settings.SetBool(Keys.OiioSidecar, value);
            OiioToolRuntime.Enabled = value;
            Raise(nameof(OpenImageIoSidecar));
            if (!value)
                SetStatus(Strings.SettingsOiioOffStatus, SettingsStatusToneKind.Success);
            else if (!OiioToolRuntime.IsStaged)
                SetStatus(Strings.SettingsOiioMissingStatus, SettingsStatusToneKind.Warning);
            else if (OiioToolRuntime.ExrHoldNote is { } held)
                SetStatus(Strings.Format(nameof(Strings.SettingsOiioOnDpxOnlyStatusFormat), held), SettingsStatusToneKind.Warning);
            else
                SetStatus(Strings.SettingsOiioOnStatus, SettingsStatusToneKind.Success);
        }
    }

    public string BioFormatsToolsFolder
    {
        get => _settings.GetString(Keys.BioFormatsTools) ?? string.Empty;
        set
        {
            _settings.SetString(Keys.BioFormatsTools, value.Trim());
            ApplyBioFormats();
            Raise(nameof(BioFormatsToolsFolder));
        }
    }

    public string BioFormatsJava
    {
        get => _settings.GetString(Keys.BioFormatsJava) ?? string.Empty;
        set
        {
            _settings.SetString(Keys.BioFormatsJava, value.Trim());
            ApplyBioFormats();
            Raise(nameof(BioFormatsJava));
        }
    }

    public string BioFormatsStateText => BioFormatsBridge.State switch
    {
        BioFormatsToolsState.Ready => Strings.SettingsBioFormatsStateReady,
        BioFormatsToolsState.JarMissing => Strings.SettingsBioFormatsStateJarMissing,
        BioFormatsToolsState.JarTooOld => BioFormatsBridge.JarVersion is { } version
            ? Strings.Format(nameof(Strings.SettingsBioFormatsStateJarTooOldFormat), version.ToString(3))
            : Strings.SettingsBioFormatsStateJarVersionUnknown,
        BioFormatsToolsState.JavaMissing => Strings.SettingsBioFormatsStateJavaMissing,
        _ => Strings.SettingsBioFormatsStateNotSet,
    };

    private void ApplyBioFormats()
    {
        BioFormatsBridge.Configure(_settings.GetString(Keys.BioFormatsTools), _settings.GetString(Keys.BioFormatsJava));
        Raise(nameof(BioFormatsStateText));
    }

    // ---- Privacy ----

    public bool UpdateCheckEnabled
    {
        get => UpdateCheckService.OptedIn;
        set
        {
            UpdateCheckService.OptedIn = value;
            Raise(nameof(UpdateCheckEnabled));
            SetStatus(
                value
                    ? Strings.SettingsUpdateCheckOnStatus
                    : Strings.SettingsUpdateCheckOffStatus,
                SettingsStatusToneKind.Success);
        }
    }

    public string UpdateCheckDescription =>
        Strings.SettingsUpdateCheckDescription;

    // ---- Text extraction ----

    public bool IsOcrAvailable => _ocrStatus.IsAvailable;

    public string OcrStatusTitle => _ocrStatus.StatusTitle;

    public string OcrStatusDescription => _ocrStatus.StatusDetail;

    public string OcrLanguageSummary => _ocrStatus.LanguageSummary;

    public string OcrStatusBadge => _ocrStatus.BadgeText;

    public ICommand RefreshOcrStatusCommand { get; }

    public ICommand OpenOcrLanguageSettingsCommand { get; }

    public ICommand OpenAppDataCommand { get; }

    public ICommand OpenLogsCommand { get; }

    public ICommand ApplyShortcutCommand { get; }

    public ICommand ResetShortcutCommand { get; }

    public ObservableCollection<ShortcutSettingRow> ShortcutRows { get; } = new();

    public string HotkeySummary
    {
        get
        {
            var snapshots = _shortcutService.GetSnapshots();
            var customizedCount = snapshots.Count(s => s.IsCustomized);
            var format = customizedCount == 0
                ? Strings.SettingsHotkeySummaryDefaultFormat
                : Strings.SettingsHotkeySummaryCustomizedFormat;
            return string.Format(CultureInfo.CurrentCulture, format, snapshots.Count, customizedCount);
        }
    }

    public string DiagnosticsStorageSummary =>
        Strings.SettingsDiagnosticsStorageSummary;

    private string _storageDetail = "";

    public string StorageDetail
    {
        get => _storageDetail;
        private set
        {
            if (_storageDetail == value) return;
            _storageDetail = value;
            Raise(nameof(StorageDetail));
        }
    }

    public ICommand RefreshStorageDetailCommand { get; }

    public ICommand ClearThumbnailCacheCommand { get; }

    public ICommand ClearLogsCommand { get; }

    public ICommand ClearRecoveryLogCommand { get; }

    public ICommand ClearNetworkLogCommand { get; }

    public ICommand ClearDerivedDataCommand { get; }

    public string? SettingsStatusText
    {
        get => _settingsStatusText;
        private set
        {
            if (_settingsStatusText == value) return;
            _settingsStatusText = value;
            Raise(nameof(SettingsStatusText));
        }
    }

    public SettingsStatusToneKind SettingsStatusTone
    {
        get => _settingsStatusTone;
        private set
        {
            if (_settingsStatusTone == value) return;
            _settingsStatusTone = value;
            Raise(nameof(SettingsStatusTone));
            Raise(nameof(SettingsStatusIcon));
        }
    }

    public string SettingsStatusIcon => SettingsStatusTone switch
    {
        SettingsStatusToneKind.Success => "\uE73E",
        SettingsStatusToneKind.Warning => "\uE783",
        _ => "\uE930"
    };

    /// <summary>Undo for the last import or local data reset. A new status message ends it.</summary>
    public TimedUndo StatusUndo { get; } = new();

    private void SetStatus(string message, SettingsStatusToneKind tone)
    {
        StatusUndo.Expire();
        SettingsStatusTone = tone;
        SettingsStatusText = message;
    }

    internal void ExportPortableSettings(string path)
    {
        try
        {
            var result = _settingsTransfer.Export(path);
            SetStatus(
                Strings.Format(
                    nameof(Strings.SettingsTransferExportSuccessFormat),
                    result.SettingsCount,
                    result.HotkeyCount),
                SettingsStatusToneKind.Success);
        }
        catch
        {
            SetStatus(Strings.SettingsTransferExportFailed, SettingsStatusToneKind.Warning);
        }
    }

    internal SettingsTransferPreview? PreviewPortableSettingsImport(string path)
    {
        try
        {
            return _settingsTransfer.PreviewImport(path);
        }
        catch
        {
            SetStatus(Strings.SettingsTransferImportInvalid, SettingsStatusToneKind.Warning);
            return null;
        }
    }

    /// <summary>What an import changed and what it left alone, shown once it has been applied.</summary>
    internal static string BuildPortableSettingsImportStatus(SettingsTransferPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var status = Strings.Format(
            nameof(Strings.SettingsTransferImportedFormat),
            Strings.FormatPlural("SettingsTransferImportedSettingsFormat", preview.Settings.Count),
            Strings.FormatPlural("SettingsTransferImportedShortcutsFormat", preview.Hotkeys.Count),
            preview.IgnoredCount);
        if (preview.WeakenedSafetySettings.Count == 0)
            return status;

        var names = preview.WeakenedSafetySettings.Select(key => key switch
        {
            Keys.WritebackBackupPolicy => Strings.SettingsTransferWeakenedBackups,
            Keys.WritebackConfirmFirst => Strings.SettingsTransferWeakenedConfirmFirst,
            _ => key,
        });
        return Strings.Format(nameof(Strings.SettingsTransferWeakenedFormat), string.Join(", ", names)) + " " + status;
    }

    /// <summary>Applies the import at once and offers Undo, which puts the replaced values back.</summary>
    internal void ApplyPortableSettingsImport(SettingsTransferPreview preview)
    {
        SettingsTransferSnapshot before;
        try
        {
            before = _settingsTransfer.CaptureBeforeImport(preview);
            _settingsTransfer.ApplyImport(preview);
        }
        catch
        {
            SetStatus(Strings.SettingsTransferImportFailed, SettingsStatusToneKind.Warning);
            return;
        }

        RefreshAfterPortableSettingsImport();
        SetStatus(
            BuildPortableSettingsImportStatus(preview),
            preview.WeakenedSafetySettings.Count == 0 ? SettingsStatusToneKind.Success : SettingsStatusToneKind.Warning);
        StatusUndo.Offer(() => UndoPortableSettingsImport(before));
    }

    private void UndoPortableSettingsImport(SettingsTransferSnapshot before)
    {
        try
        {
            _settingsTransfer.RestoreSnapshot(before);
        }
        catch
        {
            SetStatus(Strings.SettingsTransferUndoFailed, SettingsStatusToneKind.Warning);
            return;
        }

        RefreshAfterPortableSettingsImport();
        SetStatus(Strings.SettingsTransferImportUndone, SettingsStatusToneKind.Success);
    }

    private void RefreshAfterPortableSettingsImport()
    {
        var locale = _settings.GetString(Keys.Locale, string.Empty) ?? string.Empty;
        Strings.Culture = string.IsNullOrEmpty(locale) ? null : CultureInfo.GetCultureInfo(locale);
        ImageLoader.HdrToneMapOperator = ToneMapService.ParseOperator(
            _settings.GetString(Keys.HdrToneMapOperator, ToneMapOperator.Reinhard.ToString()));
        ThemeService.ApplyFromSettings(_settings);

        Raise(nameof(SelectedLocale));
        Raise(nameof(SelectedTheme));
        Raise(nameof(SelectedLoupeMagnification));
        Raise(nameof(SelectedToneMapOperator));
        Raise(nameof(RememberWindowPlacement));
        Raise(nameof(RestoreLastSession));
        Raise(nameof(FollowExplorerSort));
        Raise(nameof(ColorManagedDisplay));
        Raise(nameof(ReuseWindow));
        Raise(nameof(WheelNavigation));
        Raise(nameof(DontEnlargeSmallPictures));
        Raise(nameof(IndexPhotoText));
        Raise(nameof(FilmstripVisibleOnStartup));
        Raise(nameof(MetadataHudVisibleOnStartup));
        Raise(nameof(SelectedWritebackBackupMode));
        Raise(nameof(SelectedWritebackBackupCap));
        Raise(nameof(SiblingFolderAutoSwitch));
        Raise(nameof(PairRawAndJpeg));
        Raise(nameof(GalleryShowMarks));
        Raise(nameof(GalleryStackBursts));
        Raise(nameof(StopAtEnds));
        Raise(nameof(SelectedSemanticSearchLimit));
        MotionPolicy.NotifyChanged();
        Raise(nameof(ReduceMotion));
        Raise(nameof(ArchiveRightToLeft));
        Raise(nameof(ArchiveOldScanFilter));
        Raise(nameof(ArchiveSpreadMode));
        Raise(nameof(ArchiveContinuousMode));
        WholeSlideService.Enabled = _settings.GetBool(Keys.WholeSlideImages, false);
        Raise(nameof(WholeSlideImages));
        TileService.StreamTiffs = _settings.GetBool(Keys.StreamTiffPyramids, false);
        Raise(nameof(StreamTiffPyramids));
        ApplyBioFormats();
        OiioToolRuntime.Enabled = _settings.GetBool(Keys.OiioSidecar, false);
        Raise(nameof(OpenImageIoSidecar));
        WasmDecodeSandbox.Enabled = _settings.GetBool(Keys.WasmWebpSandbox, false);
        Raise(nameof(WasmWebpSandbox));
        Raise(nameof(BioFormatsToolsFolder));
        Raise(nameof(BioFormatsJava));
        ToneMapService.ViewTransformEnabled = _settings.GetBool(Keys.HdrOcioView, false);
        Raise(nameof(HdrOcioView));
        ToneMapService.ViewDisplay = ToneMapService.ParseDisplay(_settings.GetString(Keys.HdrOcioDisplay, nameof(OcioDisplay.Automatic)));
        Raise(nameof(SelectedOcioDisplay));
        Raise(nameof(SoftProofProfile));
        Raise(nameof(SelectedSoftProofIntent));
        Raise(nameof(SoftProofBlackPoint));
        Raise(nameof(SoftProofGamutWarning));
        Raise(nameof(WatchFoldersEnabled));
        LoadWatchFolders();
        RefreshShortcutRows();
    }

    private void RefreshShortcutRows()
    {
        ShortcutRows.Clear();
        foreach (var item in _shortcutService.GetSnapshots())
        {
            ShortcutRows.Add(new ShortcutSettingRow(
                item.Id,
                item.Name,
                item.Category,
                item.Shortcut,
                item.DefaultShortcut,
                item.IsCustomized));
        }

        Raise(nameof(HotkeySummary));
    }

    private void ApplyShortcut(object? parameter)
    {
        if (parameter is not ShortcutSettingRow row)
            return;

        var result = _shortcutService.SetShortcut(row.Id, row.ShortcutText);
        switch (result.Kind)
        {
            case ShortcutUpdateResultKind.Saved:
            case ShortcutUpdateResultKind.Reset:
                RefreshShortcutRows();
                var refreshed = _shortcutService.GetDefinition(row.Id);
                SetStatus(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        result.Kind == ShortcutUpdateResultKind.Saved
                            ? Strings.SettingsHotkeySavedFormat
                            : Strings.SettingsHotkeyResetFormat,
                        refreshed.Name,
                        _shortcutService.GetShortcutText(row.Id)),
                    SettingsStatusToneKind.Success);
                break;
            case ShortcutUpdateResultKind.Conflict:
                SetStatus(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.SettingsHotkeyConflictFormat,
                        result.ConflictDefinition?.Name ?? row.ActionName,
                        row.ShortcutText),
                    SettingsStatusToneKind.Warning);
                break;
            case ShortcutUpdateResultKind.Invalid:
            case ShortcutUpdateResultKind.UnknownCommand:
                SetStatus(
                    string.Format(CultureInfo.CurrentCulture, Strings.SettingsHotkeyInvalidFormat, row.ActionName),
                    SettingsStatusToneKind.Warning);
                break;
        }
    }

    private void ResetShortcut(object? parameter)
    {
        if (parameter is not ShortcutSettingRow row)
            return;

        _shortcutService.ResetShortcut(row.Id);
        RefreshShortcutRows();
        SetStatus(
            string.Format(
                CultureInfo.CurrentCulture,
                Strings.SettingsHotkeyResetFormat,
                row.ActionName,
                _shortcutService.GetShortcutText(row.Id)),
            SettingsStatusToneKind.Success);
    }

    private void RefreshOcrStatus()
    {
        _ocrStatus = OcrCapabilityService.GetStatus();
        Raise(nameof(IsOcrAvailable));
        Raise(nameof(OcrStatusTitle));
        Raise(nameof(OcrStatusDescription));
        Raise(nameof(OcrLanguageSummary));
        Raise(nameof(OcrStatusBadge));
        SetStatus(Strings.SettingsOcrRefreshedStatus, SettingsStatusToneKind.Success);
    }

    private void OpenOcrLanguageSettings()
    {
        try
        {
            ShellIntegration.OpenShellTarget("ms-settings:regionlanguage");
            SetStatus(Strings.SettingsLanguageSettingsOpenedStatus, SettingsStatusToneKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus(
                string.Format(CultureInfo.CurrentCulture, Strings.SettingsLanguageSettingsFailedFormat, ex.Message),
                SettingsStatusToneKind.Warning);
        }
    }

    private void RefreshStorageDetail()
    {
        try
        {
            StorageDetail = _localDataStores.BuildReport(includePaths: false).TrimEnd();
        }
        catch
        {
            StorageDetail = Strings.SettingsStorageReadFailed;
        }
    }

    private void ClearThumbnailCache()
    {
        try
        {
            ThumbnailCache.Instance.Clear();
            SetStatus(Strings.SettingsThumbnailCacheCleared, SettingsStatusToneKind.Success);
            RefreshStorageDetail();
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsThumbnailCacheClearFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }
    }

    private void ClearLogs() => ClearLogsIn(AppStorage.TryGetAppDirectory("Logs"));

    /// <summary>V140-285: deletes the logs in <paramref name="dir"/> and says how many couldn't be deleted.</summary>
    internal void ClearLogsIn(string? dir)
    {
        try
        {
            var kept = 0;
            if (dir is not null && Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "images-*.log"))
                {
                    try { File.Delete(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { kept++; }
                }
            }
            SetStatus(
                kept == 0 ? Strings.SettingsLogsCleared : Strings.FormatPlural("SettingsLogsClearedPartialFormat", kept),
                kept == 0 ? SettingsStatusToneKind.Success : SettingsStatusToneKind.Warning);
            RefreshStorageDetail();
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsLogsClearFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }
    }

    /// <summary>
    /// Clears at once, keeping the records that can still put a file back. The old log waits aside
    /// while Undo is offered and is deleted when the offer ends. No backup file is touched.
    /// </summary>
    private void ClearRecoveryLog()
    {
        try
        {
            var cleared = _recovery.ClearLog();
            SetStatus(
                cleared is { KeptCount: > 0 }
                    ? Strings.FormatPlural("SettingsRecoveryLogClearedKeptFormat", cleared.KeptCount)
                    : Strings.SettingsRecoveryLogCleared,
                SettingsStatusToneKind.Success);
            RefreshStorageDetail();
            if (cleared is not null)
                StatusUndo.Offer(() => UndoClearRecoveryLog(cleared), () => _recovery.FinishClearLog(cleared));
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsRecoveryLogClearFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }
    }

    private void UndoClearRecoveryLog(RecoveryLogClearing cleared)
    {
        try
        {
            _recovery.UndoClearLog(cleared);
            SetStatus(Strings.SettingsRecoveryLogRestored, SettingsStatusToneKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsRecoveryLogRestoreFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }

        RefreshStorageDetail();
    }

    private void ClearNetworkLog()
    {
        try
        {
            NetworkEgressService.ClearAll();
            SetStatus(Strings.SettingsNetworkLogCleared, SettingsStatusToneKind.Success);
            RefreshStorageDetail();
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.SettingsNetworkLogClearFailedFormat), ex.Message), SettingsStatusToneKind.Warning);
        }
    }

    /// <summary>
    /// Clears at once. The stores go to a dated quarantine folder first, so Undo can put them back
    /// and the copy stays there for 7 days. The tags the user entered are never part of it.
    /// </summary>
    private void ClearDerivedData()
    {
        var result = _localDataStores.QuarantinePrivacyResetStores();
        // V140-350: the work copies a rotate, crop, repack or export left in %TEMP%\Images are full
        // copies of photos, location included. They're deleted, not kept for Undo.
        LeftoverTidyService.CleanWorkFolders(LeftoverTidyService.TempRoot, DateTimeOffset.UtcNow, privacyReset: true);
        // V140-314: the photos picked to stand for gallery stacks sit in settings.db, which the reset
        // keeps, so they are taken out here. Nothing is when the quarantine folder couldn't be made.
        var covers = result.Succeeded || result.BatchDirectory is not null ? GalleryStackCovers.Wipe(_settings) : null;
        RefreshStorageDetail();
        if (result.BatchDirectory is null)
        {
            if (covers is not null)
            {
                SetStatus(Strings.SettingsLocalDataOnlyStackCoversCleared, SettingsStatusToneKind.Success);
                StatusUndo.Offer(() => UndoClearStackCovers(covers));
                return;
            }

            SetStatus(
                result.Succeeded ? Strings.SettingsLocalDataNothingToClear : Strings.SettingsLocalDataQuarantineUnavailable,
                result.Succeeded ? SettingsStatusToneKind.Info : SettingsStatusToneKind.Warning);
            return;
        }

        SetStatus(
            result.Succeeded
                ? Strings.FormatPlural(
                    covers is null ? "SettingsLocalDataQuarantinedFormat" : "SettingsLocalDataQuarantinedWithStackCoversFormat",
                    result.ClearedStores,
                    result.ClearedStores,
                    LocalDataStoreRegistry.FormatBytes(result.ClearedBytes),
                    result.BatchDirectory)
                : Strings.FormatPlural(
                    covers is null ? "SettingsLocalDataQuarantinedPartialFormat" : "SettingsLocalDataQuarantinedPartialWithStackCoversFormat",
                    result.ClearedStores,
                    result.ClearedStores,
                    result.FailedStoreIds.Count,
                    result.BatchDirectory),
            result.Succeeded ? SettingsStatusToneKind.Success : SettingsStatusToneKind.Warning);
        if (result.Moved.Count > 0 || covers is not null)
            StatusUndo.Offer(() => UndoClearDerivedData(result, covers));
    }

    private void UndoClearDerivedData(LocalDataQuarantineResult cleared, string? covers)
    {
        if (covers is not null)
            GalleryStackCovers.Restore(_settings, covers);
        var result = _localDataStores.RestoreQuarantined(cleared);
        RefreshStorageDetail();
        SetStatus(
            result.Succeeded
                ? Strings.SettingsLocalDataRestored
                : Strings.Format(nameof(Strings.SettingsLocalDataRestorePartialFormat), cleared.BatchDirectory),
            result.Succeeded ? SettingsStatusToneKind.Success : SettingsStatusToneKind.Warning);
    }

    private void UndoClearStackCovers(string covers)
    {
        GalleryStackCovers.Restore(_settings, covers);
        SetStatus(Strings.SettingsLocalDataRestored, SettingsStatusToneKind.Success);
    }

    private void OpenAppData()
    {
        OpenStoragePath(AppStorage.TryGetAppDirectory(), Strings.SettingsAppDataOpenedStatus);
    }

    private void OpenLogs()
    {
        OpenStoragePath(AppStorage.TryGetAppDirectory("Logs"), Strings.SettingsLogsOpenedStatus);
    }

    private void OpenStoragePath(string? path, string successMessage)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                SetStatus(Strings.SettingsStorageUnavailableStatus, SettingsStatusToneKind.Warning);
                return;
            }

            Directory.CreateDirectory(path);
            ShellIntegration.OpenShellTarget(path);
            SetStatus(successMessage, SettingsStatusToneKind.Success);
        }
        catch (Exception ex)
        {
            SetStatus(
                string.Format(CultureInfo.CurrentCulture, Strings.SettingsStorageOpenFailedFormat, ex.Message),
                SettingsStatusToneKind.Warning);
        }
    }
}

/// <summary>
/// A display-name / IETF-tag pair for the language picker ComboBox.
/// </summary>
public sealed record LocaleOption(string DisplayName, string Tag)
{
    public override string ToString() => DisplayName;
}

public sealed record ThemeOption(string DisplayName, string Key)
{
    public override string ToString() => DisplayName;
}

/// <summary>A display label / magnification-factor pair for the loupe magnification picker.</summary>
public sealed record LoupeMagnificationOption(string DisplayName, double Factor)
{
    public override string ToString() => DisplayName;
}

public sealed record ToneMapOption(string DisplayName, ToneMapOperator Operator)
{
    public override string ToString() => DisplayName;
}

public sealed record OcioDisplayOption(string DisplayName, OcioDisplay Display)
{
    public override string ToString() => DisplayName;
}

public sealed record SoftProofIntentOption(string DisplayName, SoftProofIntent Intent)
{
    public override string ToString() => DisplayName;
}

public sealed record WatchFolderRow(WatchFolderRule Rule)
{
    public string Detail => Strings.Format(nameof(Strings.SettingsWatchFolderDetailFormat), Path.GetFileName(Rule.PresetPath), Rule.OutputFolder);

    /// <summary>
    /// V140-253: why the rule isn't watched, read when Settings opens: what the running watch hit
    /// when it started the rule, else what the rule itself lacks (a preset or folder that's gone).
    /// </summary>
    public string? Problem { get; } = WatchFolderHost.ProblemFor(Rule) ?? Rule.Problem();

    public bool HasProblem => Problem is not null;

    public string? ProblemText => Problem is null ? null : Strings.Format(nameof(Strings.SettingsWatchFolderOffFormat), Problem);

    public override string ToString() => Rule.Folder;
}

/// <summary>One plugin in Settings: what it is, whether it is on, and why not.</summary>
public sealed class PluginSettingRow : ObservableObject
{
    private readonly Func<PluginSettingRow, bool, Task> _setEnabled;
    private bool _isEnabled;

    internal PluginSettingRow(PluginInfo plugin, Func<PluginSettingRow, bool, Task> setEnabled)
    {
        Id = plugin.Id;
        _setEnabled = setEnabled;
        Update(plugin);
    }

    public string Id { get; }

    public string DisplayName { get; private set; } = "";

    public string Description { get; private set; } = "";

    public string StatusText { get; private set; } = "";

    public bool CanEnable { get; private set; }

    /// <summary>Checking or clearing it turns the plugin on or off at once.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (!Set(ref _isEnabled, value))
                return;
            PendingChange = _setEnabled(this, value);
        }
    }

    /// <summary>The turn-on or turn-off the check box started last. For tests.</summary>
    internal Task? PendingChange { get; private set; }

    internal void Update(PluginInfo plugin)
    {
        var version = plugin.Manifest?.Version;
        DisplayName = string.IsNullOrEmpty(version) ? plugin.DisplayName : $"{plugin.DisplayName} {version}";
        Description = plugin.Manifest?.Description ?? "";
        CanEnable = plugin.State != PluginState.Unusable;
        StatusText = plugin.State switch
        {
            PluginState.On => Strings.Format(nameof(Strings.SettingsPluginStateOnFormat), plugin.Sha256?[..12]),
            PluginState.ChangedSinceEnabled => Strings.SettingsPluginStateChanged,
            PluginState.Unusable => Strings.Format(
                nameof(Strings.SettingsPluginStateUnusableFormat),
                PluginService.DescribeProblem(plugin.Problem, plugin.ProblemDetail)),
            _ => Strings.SettingsPluginStateOff,
        };
        _isEnabled = plugin.State == PluginState.On;
        Raise(nameof(DisplayName));
        Raise(nameof(Description));
        Raise(nameof(CanEnable));
        Raise(nameof(StatusText));
        Raise(nameof(IsEnabled));
    }

    public override string ToString() => DisplayName;
}

public sealed class ShortcutSettingRow : ObservableObject
{
    private string _shortcutText;
    private bool _isCustomized;

    public ShortcutSettingRow(
        string id,
        string actionName,
        string category,
        string shortcutText,
        string defaultShortcutText,
        bool isCustomized)
    {
        Id = id;
        ActionName = actionName;
        Category = category;
        _shortcutText = shortcutText;
        DefaultShortcutText = defaultShortcutText;
        _isCustomized = isCustomized;
    }

    public string Id { get; }
    public string ActionName { get; }
    public string Category { get; }
    public string DefaultShortcutText { get; }

    public string ShortcutText
    {
        get => _shortcutText;
        set => Set(ref _shortcutText, value);
    }

    public bool IsCustomized
    {
        get => _isCustomized;
        set
        {
            if (Set(ref _isCustomized, value))
                Raise(nameof(StateText));
        }
    }

    public string StateText => IsCustomized
        ? Strings.SettingsHotkeyStateCustom
        : Strings.SettingsHotkeyStateDefault;

    public override string ToString() => ActionName;
}
