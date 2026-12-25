using System.IO;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images.ViewModels;

/// <summary>
/// V110-09: the inline rename editor's state (the name being typed, the extension and its lock,
/// the preview and the status) and its 600 ms commit debounce, moved out of MainViewModel. Its
/// properties carry MainViewModel's names, so the viewer relays them unchanged. Committing the
/// rename stays in the viewer, which owns the navigator, undo and toasts.
/// </summary>
public sealed class RenameEditorController : ObservableObject, IDisposable
{
    private static readonly TimeSpan CommitDelay = TimeSpan.FromMilliseconds(600);

    private readonly Func<string?> _currentPath;
    private readonly Func<bool> _hasImage;
    private readonly DispatcherTimer _timer;
    private bool _suppressStemChange;
    private string _editableStem = string.Empty;
    private string _extension = string.Empty;
    private bool _isExtensionUnlocked;
    private MainViewModel.RenameStatusKind _renameStatus = MainViewModel.RenameStatusKind.Idle;

    /// <param name="commit">Commits the typed name; runs when typing has paused for the debounce.</param>
    public RenameEditorController(
        Dispatcher uiDispatcher,
        Func<bool> isDisposed,
        Func<string?> currentPath,
        Func<bool> hasImage,
        Action commit)
    {
        ArgumentNullException.ThrowIfNull(uiDispatcher);
        ArgumentNullException.ThrowIfNull(isDisposed);
        ArgumentNullException.ThrowIfNull(commit);
        _currentPath = currentPath ?? throw new ArgumentNullException(nameof(currentPath));
        _hasImage = hasImage ?? throw new ArgumentNullException(nameof(hasImage));
        _timer = new DispatcherTimer(DispatcherPriority.Background, uiDispatcher) { Interval = CommitDelay };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            if (!isDisposed())
                commit();
        };
    }

    /// <summary>The name part of the file as it is on disk, which a canceled edit goes back to.</summary>
    internal string CommittedStem { get; set; } = string.Empty;

    public string EditableStem
    {
        get => _editableStem;
        set
        {
            if (!Set(ref _editableStem, value)) return;
            if (_suppressStemChange) return;
            Raise(nameof(RenamePreview));
            RenameStatus = MainViewModel.RenameStatusKind.Pending;
            RestartTimer();
        }
    }

    public string Extension
    {
        get => _extension;
        set
        {
            var normalized = RenameService.NormalizeExtension(value ?? string.Empty);
            if (!Set(ref _extension, normalized)) return;
            Raise(nameof(RenamePreview));
            Raise(nameof(ExtensionLockText));
            if (IsExtensionUnlocked)
            {
                RenameStatus = MainViewModel.RenameStatusKind.Pending;
                RestartTimer();
            }
        }
    }

    public bool IsExtensionUnlocked
    {
        get => _isExtensionUnlocked;
        set
        {
            if (Set(ref _isExtensionUnlocked, value))
            {
                Raise(nameof(ExtensionLockText));
                Raise(nameof(ExtensionLockHelpText));
            }
        }
    }

    public string ExtensionLockText => IsExtensionUnlocked
        ? Strings.Format(nameof(Strings.MainExtensionUnlockedFormat), Extension)
        : Strings.Format(nameof(Strings.MainExtensionLockedFormat), Extension);

    public string ExtensionLockHelpText => IsExtensionUnlocked
        ? Strings.MainExtensionUnlockedHelp
        : Strings.MainExtensionLockedHelp;

    /// <summary>
    /// Preview of what the target name will be after commit, including any " (2)" conflict suffix.
    /// </summary>
    public string RenamePreview
    {
        get
        {
            if (_currentPath() is not { } currentPath) return "";
            var clean = RenameService.Sanitize(EditableStem);
            if (string.IsNullOrEmpty(clean)) return "";
            if (!RenameService.IsSupportedTargetExtension(Extension, currentPath))
                return Strings.MainRenameUnsupportedExt;

            var target = RenameService.ResolveTargetPath(
                Path.GetDirectoryName(currentPath)!, clean, Extension, currentPath);
            var targetName = Path.GetFileName(target);
            return string.Equals(targetName, Path.GetFileName(currentPath), StringComparison.OrdinalIgnoreCase)
                ? ""
                : $"→ {targetName}";
        }
    }

    public MainViewModel.RenameStatusKind RenameStatus
    {
        get => _renameStatus;
        set
        {
            if (Set(ref _renameStatus, value))
                Raise(nameof(RenameStatusText));
        }
    }

    public string RenameStatusText => RenameStatus switch
    {
        MainViewModel.RenameStatusKind.Pending => Strings.MainRenameUnsaved,
        MainViewModel.RenameStatusKind.Saved => Strings.MainRenameSaved,
        MainViewModel.RenameStatusKind.Conflict => Strings.MainRenameConflict,
        MainViewModel.RenameStatusKind.Error => Strings.MainRenameError,
        _ when _hasImage() => Strings.MainRenameCurrent,
        _ => Strings.MainRenameOpenImage
    };

    /// <summary>Shows a name without treating it as an edit to commit.</summary>
    internal void SetStemQuietly(string stem)
    {
        _suppressStemChange = true;
        EditableStem = stem;
        _suppressStemChange = false;
    }

    internal void RaisePreview() => Raise(nameof(RenamePreview));

    internal void StopTimer() => _timer.Stop();

    internal void StartTimer() => _timer.Start();

    public void Dispose() => _timer.Stop();

    private void RestartTimer()
    {
        _timer.Stop();
        _timer.Start();
    }
}
