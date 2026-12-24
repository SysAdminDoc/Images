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

        RunOnStaWithTheme(() =>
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

    [Fact]
    public void RevealResult_UsesExplorerRevealAction()
    {
        using var temp = TestDirectory.Create();
        var imagePath = temp.WriteFile("photo.jpg", "not image bytes");
        string? revealedPath = null;

        RunOnStaWithTheme(() =>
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

        RunOnStaWithTheme(() =>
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

        RunOnStaWithTheme(() =>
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

    private static void RunOnStaWithTheme(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var createdApplication = Application.Current is null;
            var application = Application.Current ?? new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            try
            {
                application.Resources.MergedDictionaries.Clear();
                application.Resources.MergedDictionaries.Add(
                    (ResourceDictionary)Application.LoadComponent(
                        new Uri("/Images;component/Themes/DarkTheme.xaml", UriKind.Relative)));

                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (createdApplication)
                    application.Shutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw failure;
    }
}
