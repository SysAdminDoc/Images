using System.Threading;
using System.Windows;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class SemanticSearchWindowTests
{
    [Fact]
    public void TagGraphCategorySets_SaveSwapAndDeleteWithoutWritingAnImage()
    {
        using var temp = TestDirectory.Create();
        var sets = new KeywordSetService(System.IO.Path.Combine(temp.Path, "sets.json"));
        var graph = new TagGraphService(System.IO.Path.Combine(temp.Path, "graph.json"));

        WindowThread.Run(() =>
        {
            var window = new TagGraphWindow(graph, sets);
            try
            {
                Assert.True(window.SaveCategorySet("Editorial", "draft\nneeds-review"));
                window.TagInputBox.Clear();

                Assert.True(window.UseSelectedCategorySet());
                Assert.Contains("draft", window.TagInputBox.Text);
                Assert.Contains("needs-review", window.TagInputBox.Text);
                Assert.True(window.DeleteSelectedCategorySet());
                Assert.Empty(sets.Sets);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-285: deleting a category set offers Undo, which puts the set back where it was.
    [Fact]
    public void TagGraphCategorySet_DeleteOffersUndoThatPutsItBackInItsPlace()
    {
        using var temp = TestDirectory.Create();
        var sets = new KeywordSetService(System.IO.Path.Combine(temp.Path, "sets.json"));
        var graph = new TagGraphService(System.IO.Path.Combine(temp.Path, "graph.json"));

        WindowThread.Run(() =>
        {
            var window = new TagGraphWindow(graph, sets);
            try
            {
                Assert.True(window.SaveCategorySet("Editorial", "draft"));
                Assert.True(window.SaveCategorySet("Travel", "beach"));
                window.CategorySetComboBox.SelectedItem = sets.Sets[0];

                Assert.True(window.DeleteSelectedCategorySet());
                Assert.Equal(["Travel"], sets.Sets.Select(set => set.Name));
                Assert.True(window.StatusUndo.IsAvailable);
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                Assert.Same(window.StatusUndo.UndoCommand, window.StatusUndoButton.Command);

                window.StatusUndo.UndoCommand.Execute(null);

                Assert.Equal(["Editorial", "Travel"], sets.Sets.Select(set => set.Name));
                Assert.False(window.StatusUndo.IsAvailable);
                Assert.Equal(Images.Localization.Strings.Format(nameof(Images.Localization.Strings.TagGraphCategorySetRestoredFormat), "Editorial"), window.StatusText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RevealResult_UsesExplorerRevealAction()
    {
        using var temp = TestDirectory.Create();
        var imagePath = temp.WriteFile("photo.jpg", "not image bytes");
        string? revealedPath = null;

        WindowThread.Run(() =>
        {
            var window = new SemanticSearchWindow(null, path => revealedPath = path);
            try
            {
                window.RevealResult(new SemanticSearchResultRow(
                    imagePath,
                    "photo.jpg",
                    temp.Path,
                    "100.0%",
                    "photo"));

                Assert.Equal(imagePath, revealedPath);
                Assert.Contains("Revealed", window.StatusText.Text, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RevealResult_MissingFileDoesNotOpenExplorer()
    {
        var missingPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.jpg");
        var called = false;

        WindowThread.Run(() =>
        {
            var window = new SemanticSearchWindow(null, _ => called = true);
            try
            {
                window.RevealResult(new SemanticSearchResultRow(
                    missingPath,
                    "missing.jpg",
                    System.IO.Path.GetDirectoryName(missingPath) ?? string.Empty,
                    "100.0%",
                    "missing"));

                Assert.False(called);
                Assert.Equal(Images.Localization.Strings.SemanticSearchResultNoLongerExists, window.StatusText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SearchLimit_PickedInSettingsIsSavedAndUsedByTheNextSearch()
    {
        using var temp = TestDirectory.Create();
        var settingsPath = System.IO.Path.Combine(temp.Path, "settings.db");
        var settings = new SettingsService(settingsPath);
        foreach (var name in new[] { "dog-one.png", "dog-two.png", "dog-three.png" })
        {
            using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 16, 8);
            image.Write(System.IO.Path.Combine(temp.Path, name));
        }

        using var service = new SemanticSearchService(
            System.IO.Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(System.IO.Path.Combine(temp.Path, "catalog.db")),
            new DeterministicSemanticEmbeddingProvider(),
            settings: new SettingsService(settingsPath));
        service.Rebuild([temp.Path]);

        WindowThread.Run(() =>
        {
            settings.SetInt(Keys.SemanticSearchMaxCandidates, 1);
            var settingsWindow = new SettingsWindow { DataContext = new ViewModels.SettingsViewModel(settings) };
            var window = new SemanticSearchWindow(service);
            try
            {
                Assert.Equal(1, SearchForDogs(window));

                var picker = LogicalDescendants(settingsWindow)
                    .OfType<System.Windows.Controls.ComboBox>()
                    .Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == Localization.Strings.SettingsSemanticSearchLimitTitle);
                Assert.Equal("1", ((ViewModels.ThemeOption)picker.SelectedItem).Key);
                picker.SelectedItem = picker.Items.Cast<ViewModels.ThemeOption>().Single(option => option.Key == "10000");

                Assert.Equal("10000", new SettingsService(settingsPath).GetString(Keys.SemanticSearchMaxCandidates));
                Assert.Equal(3, SearchForDogs(window));
            }
            finally
            {
                window.Close();
                settingsWindow.Close();
            }
        });
    }

    [Fact]
    public void SwitchingModels_SavesTheChoiceAndRebuildsTheIndexWithoutTheOldModelsRows()
    {
        using var temp = TestDirectory.Create();
        var settingsPath = System.IO.Path.Combine(temp.Path, "settings.db");
        var indexPath = System.IO.Path.Combine(temp.Path, "semantic-index.db");
        var catalogPath = System.IO.Path.Combine(temp.Path, "catalog.db");
        var photos = System.IO.Path.Combine(temp.Path, "photos");
        System.IO.Directory.CreateDirectory(photos);
        foreach (var name in new[] { "dog-one.png", "dog-two.png", "dog-three.png" })
        {
            using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 16, 8);
            image.Write(System.IO.Path.Combine(photos, name));
        }

        var settings = new SettingsService(settingsPath);
        SemanticSearchService Service(string modelId) => new(
            indexPath,
            new CatalogService(catalogPath),
            new RenamedProvider(modelId),
            settings: settings);

        using var first = Service("model-a");
        first.Catalog.RegisterRoot(photos);
        first.Rebuild([photos]);
        Assert.Equal(3, first.GetStatus().IndexedCount);

        WindowThread.Run(async () =>
        {
            var window = new SemanticSearchWindow(first, createService: () => Service("model-b"), settings: settings);
            try
            {
                await window.SwitchModelAsync(new SemanticModelOption(SemanticSearchService.SigLipModelChoice, "SigLIP 2 base"));
                Assert.Equal(3, SearchForDogs(window));
            }
            finally
            {
                window.Close();
            }
        });

        using var second = Service("model-b");
        var status = second.GetStatus();
        Assert.Equal(3, status.IndexedCount);
        Assert.Equal(0, status.OtherModelCount);
    }

    // The metadata provider under another model id, standing in for two real models.
    private sealed class RenamedProvider(string modelId) : ISemanticEmbeddingProvider
    {
        private readonly DeterministicSemanticEmbeddingProvider _inner = new();
        public string ProviderId => _inner.ProviderId;
        public string ModelId => modelId;
        public int Dimensions => _inner.Dimensions;
        public string StatusText => modelId;
        public IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input) => _inner.EmbedImage(input);
        public IReadOnlyList<float> EmbedText(string query) => _inner.EmbedText(query);
        public string DescribeAsset(CatalogAssetRecord asset) => _inner.DescribeAsset(asset);
    }

    [Fact]
    public void AnEmptySearch_SaysWhetherTheIndexIsMissingOrNothingMatched()
    {
        using var temp = TestDirectory.Create();
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 16, 8);
        image.Write(System.IO.Path.Combine(temp.Path, "dog-one.png"));

        using var service = new SemanticSearchService(
            System.IO.Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(System.IO.Path.Combine(temp.Path, "catalog.db")),
            new DeterministicSemanticEmbeddingProvider(),
            settings: new SettingsService(System.IO.Path.Combine(temp.Path, "settings.db")));

        WindowThread.Run(() =>
        {
            var window = new SemanticSearchWindow(service);
            try
            {
                // No index yet: the card asks for one, and a search can't change that.
                Assert.Equal(Localization.Strings.SemanticSearchEmptyTitle, window.EmptyStateTitle.Text);
                Assert.Equal(0, SearchForDogs(window));
                Assert.Equal(Localization.Strings.SemanticSearchEmptyTitle, window.EmptyStateTitle.Text);
                Assert.Equal(Localization.Strings.SemanticSearchEmptyState, window.EmptyStateHint.Text);

                service.Rebuild([temp.Path]);

                // An index and a search that finds nothing: the card quotes the words.
                window.FolderFilterTextBox.Text = "no-such-folder";
                Assert.Equal(0, SearchForDogs(window));
                Assert.Equal(Localization.Strings.Format(nameof(Localization.Strings.SemanticSearchNoPhotosMatchFormat), "dog"), window.EmptyStateTitle.Text);
                Assert.Equal(Localization.Strings.SemanticSearchNoPhotosMatchHint, window.EmptyStateHint.Text);
                Assert.Equal(System.Windows.Visibility.Visible, window.EmptyState.Visibility);

                window.FolderFilterTextBox.Text = "";
                Assert.Equal(1, SearchForDogs(window));
                Assert.Equal(System.Windows.Visibility.Collapsed, window.EmptyState.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static int SearchForDogs(SemanticSearchWindow window)
    {
        window.QueryTextBox.Text = "dog";
        window.SearchButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        return window.ResultsList.Items.Count;
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
        => LogicalTreeHelper.GetChildren(parent)
            .OfType<DependencyObject>()
            .SelectMany(child => LogicalDescendants(child).Prepend(child));
}
