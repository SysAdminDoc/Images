using Images.Localization;

namespace Images.ViewModels;

/// <summary>
/// One row of the recent-folder list. A folder on a share that is switched off, or on a drive
/// that isn't plugged in, stays in the list and is marked unavailable until it answers again.
/// </summary>
public sealed class RecentFolderEntry(string folder) : ObservableObject
{
    private bool _isAvailable = true;

    public string Folder { get; } = folder;

    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            if (Set(ref _isAvailable, value))
                Raise(nameof(Description));
        }
    }

    /// <summary>The path, with a note when the folder can't be reached right now.</summary>
    public string Description => IsAvailable
        ? Folder
        : Strings.Format(nameof(Strings.RecentFolderUnavailableFormat), Folder);
}
