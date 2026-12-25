using Images.Localization;
using Images.Services;

namespace Images.ViewModels;

public sealed class UpdateCheckController : ObservableObject
{
    public static string LatestVersionMessage => Strings.UpdateCheckLatestVersion;

    private readonly Func<bool> _isDueForBackgroundCheck;
    private readonly Func<CancellationToken, Task<UpdateCheckService.CheckResult>> _checkAsync;
    private readonly Action<UpdateCheckService.CheckResult> _recordLastChecked;
    private readonly Action<string> _notify;
    private readonly Action<string> _openTarget;
    private readonly Action _invalidateCommands;
    private string? _latestUpdateTag;
    private string? _latestUpdateUrl;
    private bool _isCheckingForUpdates;
    private string _updateCheckStatusText = "";
    private string _updateCheckIssueTitle = "";
    private string _updateCheckIssueDetail = "";

    public UpdateCheckController(
        Action<string> notify,
        Func<bool>? isDueForBackgroundCheck = null,
        Func<CancellationToken, Task<UpdateCheckService.CheckResult>>? checkAsync = null,
        Action<UpdateCheckService.CheckResult>? recordLastChecked = null,
        Action<string>? openTarget = null,
        Action? invalidateCommands = null)
    {
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _isDueForBackgroundCheck = isDueForBackgroundCheck ?? UpdateCheckService.IsDueForBackgroundCheck;
        _checkAsync = checkAsync ?? (token => UpdateCheckService.CheckAsync(token));
        _recordLastChecked = recordLastChecked ?? UpdateCheckService.RecordLastCheckedIfAppropriate;
        _openTarget = openTarget ?? ShellIntegration.OpenShellTarget;
        _invalidateCommands = invalidateCommands ?? (() => { });
    }

    public string? LatestUpdateTag
    {
        get => _latestUpdateTag;
        private set
        {
            if (Set(ref _latestUpdateTag, value))
            {
                Raise(nameof(HasUpdateAvailable));
                _invalidateCommands();
            }
        }
    }

    public string? LatestUpdateUrl
    {
        get => _latestUpdateUrl;
        private set => Set(ref _latestUpdateUrl, value);
    }

    public bool HasUpdateAvailable => !string.IsNullOrEmpty(LatestUpdateTag);

    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (Set(ref _isCheckingForUpdates, value))
                _invalidateCommands();
        }
    }

    public string UpdateCheckStatusText
    {
        get => _updateCheckStatusText;
        private set => Set(ref _updateCheckStatusText, value);
    }

    public string UpdateCheckIssueTitle
    {
        get => _updateCheckIssueTitle;
        private set
        {
            if (Set(ref _updateCheckIssueTitle, value))
                Raise(nameof(HasUpdateCheckIssue));
        }
    }

    public string UpdateCheckIssueDetail
    {
        get => _updateCheckIssueDetail;
        private set
        {
            if (Set(ref _updateCheckIssueDetail, value))
                Raise(nameof(HasUpdateCheckIssue));
        }
    }

    public bool HasUpdateCheckIssue
        => !string.IsNullOrWhiteSpace(UpdateCheckIssueTitle)
            || !string.IsNullOrWhiteSpace(UpdateCheckIssueDetail);

    public async Task CheckAsync(bool userInitiated, CancellationToken token = default)
    {
        if (!userInitiated && !_isDueForBackgroundCheck())
            return;

        if (IsCheckingForUpdates)
        {
            if (userInitiated)
                _notify(Strings.UpdateCheckAlreadyRunning);
            return;
        }

        IsCheckingForUpdates = true;
        UpdateCheckStatusText = userInitiated
            ? Strings.UpdateCheckChecking
            : Strings.UpdateCheckCheckingInBackground;

        try
        {
            var taskName = userInitiated ? "update-check:manual" : "update-check:background";
            var result = await BackgroundTaskTracker
                .RunAsync(taskName, () => _checkAsync(token), token)
                .ConfigureAwait(true);
            _recordLastChecked(result);

            if (result.Error is not null)
            {
                SetUpdateCheckIssue(result);
                if (userInitiated)
                    _notify(Strings.Format(nameof(Strings.UpdateCheckFailedFormat), result.Error));
                return;
            }

            ClearUpdateCheckIssue();
            if (result.NewerAvailable)
            {
                LatestUpdateUrl = result.LatestHtmlUrl;
                LatestUpdateTag = result.LatestTag;
                _notify(Strings.Format(nameof(Strings.UpdateCheckNewVersionFormat), result.LatestTag ?? ""));
            }
            else if (userInitiated)
            {
                _notify(LatestVersionMessage);
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
            UpdateCheckStatusText = "";
        }
    }

    private void SetUpdateCheckIssue(UpdateCheckService.CheckResult result)
    {
        var error = result.Error ?? Strings.UpdateCheckUnknownError;
        var transient = !result.ShouldUpdateLastChecked
            || error.StartsWith("network:", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timed out", StringComparison.OrdinalIgnoreCase);

        UpdateCheckIssueTitle = transient
            ? Strings.UpdateCheckUnavailableTitle
            : Strings.UpdateCheckFailedTitle;
        UpdateCheckIssueDetail = transient
            ? Strings.UpdateCheckUnavailableDetail
            : Strings.Format(nameof(Strings.UpdateCheckFailedDetailFormat), error);
    }

    private void ClearUpdateCheckIssue()
    {
        UpdateCheckIssueTitle = "";
        UpdateCheckIssueDetail = "";
    }

    public void OpenLatestUpdate()
    {
        if (string.IsNullOrWhiteSpace(LatestUpdateUrl))
            return;

        try
        {
            _openTarget(LatestUpdateUrl);
        }
        catch (Exception ex)
        {
            _notify($"Could not open release page: {ex.Message}");
        }
    }
}
