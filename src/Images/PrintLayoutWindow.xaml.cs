using System.Windows;
using System.Windows.Interop;
using Images.Services;
using Images.ViewModels;

namespace Images;

/// <summary>V50-31: prints several of the photos someone is looking at on each sheet of paper.</summary>
public partial class PrintLayoutWindow : Window
{
    private readonly PrintLayoutViewModel _viewModel;

    public PrintLayoutWindow(IReadOnlyList<string> photos)
        : this(photos, print: null)
    {
    }

    internal PrintLayoutWindow(IReadOnlyList<string> photos, PrintLayoutPrinter? print)
    {
        InitializeComponent();
        _viewModel = new PrintLayoutViewModel(photos, print);
        DataContext = _viewModel;

        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await _viewModel.RefreshPreviewAsync();
        Closed += (_, _) => _viewModel.Cancel();
    }

    internal PrintLayoutViewModel ViewModel => _viewModel;
}
