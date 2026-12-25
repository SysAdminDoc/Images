using System.IO;
using System.Windows;
using System.Windows.Interop;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

/// <summary>V30-34: saves the pictures someone is looking at as a slideshow that plays without Images.</summary>
public partial class SlideshowExportWindow : Window
{
    private readonly SlideshowExportViewModel _viewModel;
    private readonly string? _folder;

    public SlideshowExportWindow(IReadOnlyList<string> photos, int secondsPerPicture, bool loop)
        : this(photos, secondsPerPicture, loop, pickOutput: null, revealFile: null)
    {
    }

    internal SlideshowExportWindow(IReadOnlyList<string> photos, int secondsPerPicture, bool loop, Func<string?>? pickOutput, Action<string>? revealFile)
    {
        InitializeComponent();
        _folder = photos.Count == 0 ? null : Path.GetDirectoryName(photos[0]);
        _viewModel = new SlideshowExportViewModel(
            photos,
            secondsPerPicture,
            loop,
            pickOutput ?? PickOutput,
            revealFile ?? ShellIntegration.RevealPathInExplorer);
        DataContext = _viewModel;

        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Closed += (_, _) => _viewModel.Cancel();
    }

    internal SlideshowExportViewModel ViewModel => _viewModel;

    private string? PickOutput()
    {
        var dialog = new SaveFileDialog
        {
            Title = Strings.SlideshowExportSaveDialogTitle,
            Filter = Strings.SlideshowExportSaveDialogFilter,
            FileName = Strings.SlideshowExportDefaultFileName,
            AddExtension = true,
            DefaultExt = ".exe"
        };
        if (Directory.Exists(_folder))
            dialog.InitialDirectory = _folder;

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }
}
