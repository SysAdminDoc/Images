using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

public partial class SettingsWindow : Window
{
    private readonly Dictionary<UIElement, object> _hiddenBySearch = [];
    private readonly List<UIElement> _searchDividers = [];
    private IReadOnlyList<SettingsSearchRow>? _searchRows;
    private SettingsSearchRow? _firstMatch;
    private object? _tabBeforeSearch;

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

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplySearch(SearchBox.Text);

    /// <summary>
    /// V140-316: Tab from the search box goes straight to the first matching setting's control
    /// instead of through the page header. Focus moves only on Tab, never while typing, so the
    /// next typed key can't land in a checkbox. With no match Tab does what it always did.
    /// </summary>
    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyboardDevice.Modifiers != ModifierKeys.None || _firstMatch is null)
            return;

        if (_firstMatch.Elements.Select(FirstTabStop).FirstOrDefault(stop => stop is not null) is { } target && target.Focus())
            e.Handled = true;
    }

    // The first control Tab can reach inside the element, in the order it is laid out.
    private static UIElement? FirstTabStop(DependencyObject node)
    {
        if (node is UIElement { IsVisible: false })
            return null;
        if (node is UIElement { Focusable: true, IsEnabled: true } element && KeyboardNavigation.GetIsTabStop(element))
            return element;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            if (FirstTabStop(VisualTreeHelper.GetChild(node, index)) is { } stop)
                return stop;
        }

        return null;
    }

    /// <summary>
    /// Shows only the settings whose label or description holds every typed word, on every page,
    /// hides the pages with none, and turns to the first match. An empty search puts every page
    /// and setting back and returns to the page that was open before. Returns the match count.
    /// </summary>
    internal int ApplySearch(string? query)
    {
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        _searchRows ??= BuildSearchRows();
        RestoreHiddenBySearch();
        _firstMatch = null;
        if (words.Length == 0)
        {
            if (_tabBeforeSearch is not null)
                SettingsTabs.SelectedItem = _tabBeforeSearch;
            _tabBeforeSearch = null;
            SearchResultText.Text = "";
            SearchResultText.Visibility = Visibility.Collapsed;
            return 0;
        }

        _tabBeforeSearch ??= SettingsTabs.SelectedItem;
        var matches = _searchRows
            .Where(row => words.All(word => SearchMatches(row.Text, word)))
            .ToList();
        foreach (var row in _searchRows.Except(matches))
        {
            foreach (var element in row.Elements)
                HideForSearch(element);
        }

        foreach (var divider in _searchDividers)
            HideForSearch(divider);
        foreach (var card in _searchRows.Select(row => row.Card).Distinct().Where(card => matches.All(match => match.Card != card)))
            HideForSearch(card);
        foreach (var tab in SettingsTabs.Items.OfType<TabItem>().Where(tab => matches.All(match => match.Tab != tab)))
            HideForSearch(tab);

        SearchResultText.Text = matches.Count == 0
            ? Strings.Format(nameof(Strings.SettingsSearchNoMatchFormat), string.Join(' ', words))
            : Strings.FormatPlural("SettingsSearchMatchCountFormat", matches.Count);
        SearchResultText.Visibility = Visibility.Visible;
        if (matches.Count > 0)
        {
            var first = _firstMatch = matches[0];
            SettingsTabs.SelectedItem = first.Tab;
            if (first.Elements[0] is FrameworkElement element)
                Dispatcher.InvokeAsync(() => element.BringIntoView(), DispatcherPriority.Loaded);
        }

        return matches.Count;
    }

    /// <summary>
    /// One setting per stretch of a card between its dividers; a card without dividers is one
    /// setting. Its text is the page name and every label, description and caption written in the
    /// window, never a bound value such as a folder path.
    /// </summary>
    private List<SettingsSearchRow> BuildSearchRows()
    {
        var cardStyle = FindResource("SettingsCard");
        var dividerStyle = FindResource("SettingsDivider");
        var rows = new List<SettingsSearchRow>();
        foreach (var tab in SettingsTabs.Items.OfType<TabItem>())
        {
            var page = tab.Header as string ?? "";
            foreach (var card in Cards(tab))
            {
                var children = card.Child is Panel panel ? panel.Children.OfType<UIElement>().ToList() : [];
                if (!children.Any(IsDivider))
                {
                    rows.Add(new SettingsSearchRow(tab, card, [card], SearchText(page, [card])));
                    continue;
                }

                var stretch = new List<UIElement>();
                foreach (var child in children)
                {
                    if (!IsDivider(child))
                    {
                        stretch.Add(child);
                        continue;
                    }

                    _searchDividers.Add(child);
                    EndStretch();
                }

                EndStretch();

                void EndStretch()
                {
                    if (stretch.Count > 0)
                        rows.Add(new SettingsSearchRow(tab, card, stretch.ToList(), SearchText(page, stretch)));
                    stretch.Clear();
                }
            }
        }

        return rows;

        bool IsDivider(UIElement element) => element is Border border && ReferenceEquals(border.Style, dividerStyle);

        IEnumerable<Border> Cards(DependencyObject parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            {
                if (child is Border border && ReferenceEquals(border.Style, cardStyle))
                    yield return border;
                else
                    foreach (var nested in Cards(child))
                        yield return nested;
            }
        }
    }

    private static string SearchText(string page, IEnumerable<UIElement> elements)
    {
        var parts = new List<string> { page };
        foreach (var element in elements)
            Collect(element);
        return string.Join('\n', parts);

        void Collect(DependencyObject node)
        {
            if (node is TextBlock text && !BindingOperations.IsDataBound(text, TextBlock.TextProperty) && !string.IsNullOrWhiteSpace(text.Text))
                parts.Add(text.Text);
            else if (node is ContentControl { Content: string caption } control && !BindingOperations.IsDataBound(control, ContentControl.ContentProperty))
                parts.Add(caption);

            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                Collect(child);
        }
    }

    /// <summary>Hides an element for the search without losing a binding on its visibility.</summary>
    private void HideForSearch(UIElement element)
    {
        if (_hiddenBySearch.ContainsKey(element))
            return;

        var local = element.ReadLocalValue(VisibilityProperty);
        _hiddenBySearch[element] = local;
        if (local == DependencyProperty.UnsetValue || local is Visibility)
            element.Visibility = Visibility.Collapsed;
        else
            element.SetCurrentValue(VisibilityProperty, Visibility.Collapsed);
    }

    /// <summary>
    /// Whether a setting's text holds a search word, compared the way the language the labels are
    /// in compares (V140-359): under a Turkish regional format with English labels "image" still
    /// finds "Image", and in French "resolution" finds the accented label.
    /// </summary>
    internal static bool SearchMatches(string text, string word)
        => CultureInfo.CurrentUICulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private void RestoreHiddenBySearch()
    {
        foreach (var (element, local) in _hiddenBySearch)
        {
            if (local is Visibility visibility)
                element.Visibility = visibility;
            else if (local is BindingExpressionBase binding)
                binding.UpdateTarget();
            else if (local == DependencyProperty.UnsetValue)
                element.ClearValue(VisibilityProperty);
            else
                element.InvalidateProperty(VisibilityProperty);
        }

        _hiddenBySearch.Clear();
    }

    private sealed record SettingsSearchRow(TabItem Tab, Border Card, IReadOnlyList<UIElement> Elements, string Text);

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
