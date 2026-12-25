using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

/// <summary>Saves the photos someone is looking at as one picture with labels, or as PDF pages to print.</summary>
public partial class ContactSheetWindow : Window
{
    private readonly ContactSheetViewModel _viewModel;
    private readonly string? _folder;

    public ContactSheetWindow(IReadOnlyList<string> photos)
        : this(photos, pickOutput: null, openFile: null)
    {
    }

    internal ContactSheetWindow(IReadOnlyList<string> photos, Func<string?>? pickOutput, Action<string>? openFile)
    {
        InitializeComponent();
        _folder = photos.Count == 0 ? null : Path.GetDirectoryName(photos[0]);
        _viewModel = new ContactSheetViewModel(
            photos,
            new ContactSheetOptions(
                BackgroundColor: ThemeColor("BaseBrush"),
                TextColor: ThemeColor("TextBrush"),
                PlaceholderColor: ThemeColor("Surface1Brush")),
            pickOutput ?? PickOutput,
            openFile ?? ShellIntegration.OpenShellTarget);
        DataContext = _viewModel;

        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Closed += (_, _) => _viewModel.Cancel();
    }

    internal ContactSheetViewModel ViewModel => _viewModel;

    // The sheet is a picture, so it keeps the colors of the theme it was made in.
    private MagickColor? ThemeColor(string key)
        => TryFindResource(key) is SolidColorBrush { Color: var color }
            ? MagickColor.FromRgb(color.R, color.G, color.B)
            : null;

    private string? PickOutput()
    {
        var dialog = new SaveFileDialog
        {
            Title = Strings.ContactSheetSaveDialogTitle,
            Filter = _viewModel.IsPdf ? Strings.ContactSheetSaveDialogPdfFilter : Strings.ContactSheetSaveDialogFilter,
            FileName = Strings.ContactSheetDefaultFileName,
            AddExtension = true,
            DefaultExt = _viewModel.IsPdf ? ".pdf" : ".png"
        };
        if (Directory.Exists(_folder))
            dialog.InitialDirectory = _folder;

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }
}
