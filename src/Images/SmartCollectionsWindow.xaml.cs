using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

/// <summary>Finds the template for a rule by its input, so a new rule needs no change in the window.</summary>
public sealed class SmartRuleTemplateSelector : DataTemplateSelector
{
    public override DataTemplate? SelectTemplate(object? item, DependencyObject container)
        => item is SmartRuleRow row && container is FrameworkElement element
            ? (DataTemplate)element.FindResource("SmartRule" + row.Input)
            : null;
}

/// <summary>Creates, renames, deletes and opens smart collections.</summary>
public partial class SmartCollectionsWindow : Window
{
    private readonly SmartCollectionsViewModel _viewModel;

    /// <param name="openFolder">The folder open in the viewer, or null.</param>
    /// <param name="showPhotos">Shows the photos of the named collection in the viewer.</param>
    public SmartCollectionsWindow(string? openFolder, Func<string, IReadOnlyList<string>, Task> showPhotos)
        : this(new SmartCollectionService(), openFolder, showPhotos, pickFolder: null)
    {
    }

    internal SmartCollectionsWindow(
        SmartCollectionService service,
        string? openFolder,
        Func<string, IReadOnlyList<string>, Task> showPhotos,
        Func<string?>? pickFolder)
    {
        InitializeComponent();
        _viewModel = new SmartCollectionsViewModel(service, openFolder, showPhotos, pickFolder ?? PickFolder);
        DataContext = _viewModel;

        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Closing += (_, _) => StoreFocusedText();
        Closed += (_, _) => _viewModel.Cancel();
    }

    internal SmartCollectionsViewModel ViewModel => _viewModel;

    private void NewButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.Create();
        CollectionsList.ScrollIntoView(_viewModel.Selected);
        NameTextBox.Focus();
        NameTextBox.SelectAll();
    }

    // A text box stores its text when it loses focus, which closing the window does not do.
    private void StoreFocusedText()
        => (FocusManager.GetFocusedElement(this) as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

    private string? PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = Strings.SmartCollectionsPickFolderTitle };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }
}
