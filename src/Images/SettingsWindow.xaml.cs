using System.Windows;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        DataContext = new SettingsViewModel();
        InitializeComponent();

        // Dark native caption — same pattern as MainWindow and AboutWindow.
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
        Closed += (_, _) =>
        {
            (DataContext as SettingsViewModel)?.StatusUndo.Expire();
            (DataContext as SettingsViewModel)?.WatchPhotoTextIndex(false);
        };
        (DataContext as SettingsViewModel)?.WatchPhotoTextIndex(true);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void PhotoTextIndexPause_Click(object sender, RoutedEventArgs e)
        => (DataContext as SettingsViewModel)?.TogglePhotoTextIndexPause();

    private void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new SaveFileDialog
        {
            Title = Strings.SettingsTransferExportDialogTitle,
            Filter = $"{Strings.SettingsTransferJsonFilter}|*.json|{Strings.SettingsTransferAllFilesFilter}|*.*",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = "images-settings.json"
        };

        if (dialog.ShowDialog(this) == true)
            viewModel.ExportPortableSettings(dialog.FileName);
    }

    private void BrowseBioFormatsTools_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new OpenFolderDialog { Title = Strings.SettingsBioFormatsToolsDialogTitle, Multiselect = false };
        if (dialog.ShowDialog(this) == true)
            viewModel.BioFormatsToolsFolder = dialog.FolderName;
    }

    private void BrowseBioFormatsJava_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new OpenFileDialog
        {
            Title = Strings.SettingsBioFormatsJavaDialogTitle,
            Filter = "java.exe|java.exe",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            viewModel.BioFormatsJava = dialog.FileName;
    }

    private void BrowseSoftProofProfile_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new OpenFileDialog
        {
            Title = Strings.SettingsSoftProofDialogTitle,
            Filter = "ICC profiles (*.icc;*.icm)|*.icc;*.icm",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color"),
        };
        if (dialog.ShowDialog(this) == true)
            viewModel.SoftProofProfile = dialog.FileName;
    }

    private void BrowseWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel &&
            new OpenFolderDialog { Title = Strings.SettingsWatchFolderDialogTitle, Multiselect = false } is var dialog &&
            dialog.ShowDialog(this) == true)
            viewModel.NewWatchFolder = dialog.FolderName;
    }

    private void BrowseWatchOutput_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel viewModel &&
            new OpenFolderDialog { Title = Strings.SettingsWatchOutputDialogTitle, Multiselect = false } is var dialog &&
            dialog.ShowDialog(this) == true)
            viewModel.NewWatchOutput = dialog.FolderName;
    }

    private void BrowseWatchPreset_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new OpenFileDialog
        {
            Title = Strings.SettingsWatchPresetDialogTitle,
            Filter = $"{Strings.BatchPresetFilterLabel}|*.json",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
            viewModel.NewWatchPreset = dialog.FileName;
    }

    private void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel viewModel)
            return;

        var dialog = new OpenFileDialog
        {
            Title = Strings.SettingsTransferImportDialogTitle,
            Filter = $"{Strings.SettingsTransferJsonFilter}|*.json|{Strings.SettingsTransferAllFilesFilter}|*.*",
            DefaultExt = ".json",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
            return;

        if (viewModel.PreviewPortableSettingsImport(dialog.FileName) is { } preview)
            viewModel.ApplyPortableSettingsImport(preview);
    }
}
