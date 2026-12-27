using System.IO;
using System.Windows;
using System.Windows.Controls;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class SettingsWindowSearchTests
{
    [Fact]
    public void Search_ShowsOnlyMatchingSettingsOnEveryPage_TurnsToTheFirst_AndClearingRestoresThePages()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));

        WindowThread.Run(() =>
        {
            var window = new SettingsWindow { DataContext = new SettingsViewModel(settings) };
            try
            {
                var pages = (TabControl)window.FindName("SettingsTabs");
                var search = (TextBox)window.FindName("SearchBox");
                var result = (TextBlock)window.FindName("SearchResultText");
                var tabs = pages.Items.OfType<TabItem>().ToList();
                var general = tabs.Single(tab => (string)tab.Header == Strings.SettingsSectionGeneral);
                var advanced = tabs.Single(tab => (string)tab.Header == Strings.SettingsSectionAdvanced);
                var accessibility = tabs.Single(tab => (string)tab.Header == Strings.SettingsSectionAccessibility);
                pages.SelectedItem = accessibility;

                // A description on another page finds its setting there.
                search.Text = Strings.SettingsArchiveSpreadDescription;

                Assert.Same(advanced, pages.SelectedItem);
                Assert.True(Shown(window, Strings.SettingsArchiveSpreadTitle));
                Assert.False(Shown(window, Strings.SettingsArchiveRtlTitle));
                Assert.All(tabs.Where(tab => tab != advanced), tab => Assert.Equal(Visibility.Collapsed, tab.Visibility));
                Assert.Equal(Visibility.Visible, result.Visibility);

                // So does a label, whatever its case.
                search.Text = Strings.SettingsRestoreSessionTitle.ToUpperInvariant();

                Assert.Same(general, pages.SelectedItem);
                Assert.True(Shown(window, Strings.SettingsRestoreSessionTitle));
                Assert.False(Shown(window, Strings.SettingsRememberWindowTitle));
                Assert.Equal(Visibility.Collapsed, advanced.Visibility);

                search.Text = "zqxj nothing like this";
                Assert.Equal(Strings.Format(nameof(Strings.SettingsSearchNoMatchFormat), "zqxj nothing like this"), result.Text);

                search.Text = "";

                Assert.Same(accessibility, pages.SelectedItem);
                Assert.All(tabs, tab => Assert.Equal(Visibility.Visible, tab.Visibility));
                Assert.True(Shown(window, Strings.SettingsRememberWindowTitle));
                Assert.True(Shown(window, Strings.SettingsArchiveRtlTitle));
                Assert.Equal(Visibility.Collapsed, result.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>Whether the label is on a page that is shown, with nothing between them hidden.</summary>
    private static bool Shown(Window window, string label)
    {
        var text = LogicalDescendants(window).OfType<TextBlock>().First(block => block.Text == label);
        for (DependencyObject? node = text; node is not null && node != window; node = LogicalTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        }

        return true;
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in LogicalDescendants(child))
                yield return nested;
        }
    }
}
