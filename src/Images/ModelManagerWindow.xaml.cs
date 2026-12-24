using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Localization;
using Images.Services;
using Microsoft.Win32;

namespace Images;

public partial class ModelManagerWindow : Window
{
    private readonly ModelManagerService _modelManager;
    private readonly ObservableCollection<LocalModelStatus> _models = [];
    private LocalModelManagerSnapshot? _snapshot;
    private CancellationTokenSource? _importCts;

    public ModelManagerWindow()
        : this(null)
    {
    }

    internal ModelManagerWindow(ModelManagerService? modelManager)
    {
        _modelManager = modelManager ?? new ModelManagerService();
        InitializeComponent();

        ModelsList.ItemsSource = _models;
        RefreshModels();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
        Closed += (_, _) => _importCts?.Cancel();
    }

    private LocalModelStatus? SelectedModel => ModelsList.SelectedItem as LocalModelStatus;

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => RefreshModels();

    private void ModelsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => RenderSelectedModel();

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        // While an import runs, this button is its Cancel.
        if (_importCts is not null)
        {
            _importCts.Cancel();
            return;
        }

        var model = SelectedModel;
        if (model is null)
        {
            SetStatus(Strings.ModelManagerSelectBeforeImporting, ModelStatusTone.Warning);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Strings.ModelManagerImportDialogTitle,
            Filter = Strings.ModelManagerImportDialogFilter,
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
            return;

        var modelId = model.Definition.Id;
        var displayName = model.DisplayName;
        var sourcePath = dialog.FileName;
        var cts = new CancellationTokenSource();
        _importCts = cts;
        SetImporting(true);
        var progress = new Progress<double>(fraction =>
        {
            // Progress posts can land after the import ends; only the running import may write.
            if (ReferenceEquals(_importCts, cts))
                SetStatus(Strings.Format(nameof(Strings.ModelImportProgressFormat), displayName, (int)(fraction * 100)), ModelStatusTone.Ready);
        });
        SetStatus(Strings.Format(nameof(Strings.ModelImportProgressFormat), displayName, 0), ModelStatusTone.Ready);

        LocalModelImportResult result;
        try
        {
            result = await Task.Run(() => _modelManager.ImportLocalModel(modelId, sourcePath, progress, cts.Token));
        }
        finally
        {
            _importCts = null;
            cts.Dispose();
            SetImporting(false);
        }

        if (!IsLoaded)
            return;

        RefreshModels(result.Model?.Definition.Id ?? modelId);
        SetStatus(
            result.Message,
            result.Status switch
            {
                LocalModelImportStatus.Imported => ModelStatusTone.Ready,
                LocalModelImportStatus.HashMismatch or LocalModelImportStatus.Cancelled => ModelStatusTone.Warning,
                _ => ModelStatusTone.Error
            });
    }

    private void SetImporting(bool importing)
    {
        ImportButtonText.Text = importing ? Strings.ModelManagerCancelImport : Strings.ModelManagerImportFile;
        ModelsList.IsEnabled = !importing;
        RefreshButton.IsEnabled = !importing;
        ValidateButton.IsEnabled = !importing;
        DeleteButton.IsEnabled = !importing && SelectedModel?.CanDelete == true;
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var model = SelectedModel;
        if (model is null)
        {
            SetStatus(Strings.ModelManagerSelectBeforeDeleting, ModelStatusTone.Warning);
            return;
        }

        var deleted = _modelManager.DeleteLocalModel(model.Definition.Id, out var message);
        RefreshModels(model.Definition.Id);
        SetStatus(message, deleted ? ModelStatusTone.Ready : ModelStatusTone.Error);
    }

    private void DeleteLeftoverButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LocalModelLeftover leftover)
            return;

        var deleted = _modelManager.DeleteLeftoverFile(leftover.RelativePath, out var message);
        RefreshModels();
        SetStatus(message, deleted ? ModelStatusTone.Ready : ModelStatusTone.Error);
    }

    private void ValidateButton_Click(object sender, RoutedEventArgs e)
    {
        SetStatus(Strings.ModelManagerValidating, ModelStatusTone.Ready);
        try
        {
            var result = _modelManager.ValidateClipPipeline();
            if (result.Success)
            {
                SetStatus(result.Summary, ModelStatusTone.Ready);
            }
            else
            {
                var reason = result.FirstFailureReason ?? "Unknown failure";
                SetStatus(Strings.Format(nameof(Strings.ModelManagerValidationFailedFormat), reason), ModelStatusTone.Error);
            }
        }
        catch (Exception ex)
        {
            SetStatus(Strings.Format(nameof(Strings.ModelManagerValidationErrorFormat), ex.Message), ModelStatusTone.Error);
        }
    }

    private void RevealRootButton_Click(object sender, RoutedEventArgs e)
    {
        var root = _modelManager.GetModelRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            SetStatus(Strings.ModelManagerStorageNotAvailable, ModelStatusTone.Warning);
            return;
        }

        try
        {
            ShellIntegration.OpenFolder(root);
            SetStatus(Strings.ModelManagerStorageOpened, ModelStatusTone.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.Format("ModelManagerStorageOpenFailedFormat", ex.Message), ModelStatusTone.Error);
        }
    }

    private void OpenSourceButton_Click(object sender, RoutedEventArgs e)
    {
        var model = SelectedModel;
        if (model is null)
        {
            SetStatus(Strings.ModelManagerSelectFirst, ModelStatusTone.Warning);
            return;
        }

        try
        {
            ShellIntegration.OpenShellTarget(model.Definition.SourceUrl);
            SetStatus(Strings.ModelManagerSourceOpened, ModelStatusTone.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.Format("ModelManagerSourceOpenFailedFormat", ex.Message), ModelStatusTone.Error);
        }
    }

    private void RefreshModels(string? selectId = null)
    {
        selectId ??= SelectedModel?.Definition.Id;
        _snapshot = _modelManager.GetSnapshot();
        _models.Clear();
        foreach (var model in _snapshot.Models)
            _models.Add(model);

        RuntimeStatusText.Text = _snapshot.Runtime.StatusText;
        ModelCountText.Text = _snapshot.RegistrySummary;

        var leftovers = _modelManager.GetLeftoverFiles();
        LeftoversList.ItemsSource = leftovers;
        LeftoversPanel.Visibility = leftovers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(selectId))
        {
            var match = _models.FirstOrDefault(model => model.Definition.Id.Equals(selectId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                ModelsList.SelectedItem = match;
        }

        if (ModelsList.SelectedItem is null && _models.Count > 0)
            ModelsList.SelectedIndex = 0;

        RenderSelectedModel();
        SetStatus(Strings.ModelManagerRefreshed, ModelStatusTone.Ready);
    }

    private void RenderSelectedModel()
    {
        var model = SelectedModel;
        var hasModel = model is not null;
        EmptyState.Visibility = hasModel ? Visibility.Collapsed : Visibility.Visible;
        DetailPanel.Visibility = hasModel ? Visibility.Visible : Visibility.Collapsed;
        ImportButton.IsEnabled = hasModel;
        DeleteButton.IsEnabled = model?.CanDelete == true;

        if (model is null)
            return;

        DetailTitle.Text = model.DisplayName;
        DetailStatus.Text = model.StatusText;
        PurposeText.Text = model.CommandLineOnlyText is { } commandLineOnly ? $"{model.Purpose} {commandLineOnly}" : model.Purpose;
        LicenseText.Text = model.Definition.License;
        RuntimeText.Text = model.Definition.RuntimeContract;
        SourceText.Text = model.Definition.SourceUrl;
        DownloadText.Text = model.Definition.DownloadUrl;
        ExpectedShaText.Text = model.Definition.ExpectedSha256;
        LocalShaText.Text = model.Sha256 ?? Strings.ModelManagerNotImported;
        LocalPathText.Text = model.InstalledPath ?? Strings.ModelManagerNotImported;
        ImportedText.Text = model.ImportedText;
        NotesText.Text = Strings.Format("ModelManagerNotesExpectedSizeFormat", model.Definition.Notes, model.Definition.ExpectedSizeText);
        ActionText.Text = model.ActionText;
    }

    private void SetStatus(string message, ModelStatusTone tone)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(tone switch
        {
            ModelStatusTone.Warning => "YellowBrush",
            ModelStatusTone.Error => "RedBrush",
            _ => "GreenBrush"
        });
    }

    private enum ModelStatusTone
    {
        Ready,
        Warning,
        Error
    }
}
