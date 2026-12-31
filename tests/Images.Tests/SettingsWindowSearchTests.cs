using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class SettingsWindowSearchTests
{
    [Fact]
    public void SearchMatches_FollowsTheLabelsLanguage_NotTheRegionalFormat()
    {
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Assert.True(SettingsWindow.SearchMatches("Image quality", "image"));
            Assert.False(SettingsWindow.SearchMatches("Image quality", "video"));

            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.True(SettingsWindow.SearchMatches("R\u00e9solution maximale", "resolution"));
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui);
        }
    }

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

    // V140-316: one Tab from the search box reaches the first matching setting's control; with no
    // match Tab leaves the box for the same place it always did.
    [Fact]
    public void Tab_FromTheSearchBox_LandsOnTheFirstMatchingSetting()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));

        WindowThread.Run(() =>
        {
            var window = new SettingsWindow { DataContext = new SettingsViewModel(settings) };
            try
            {
                var search = (TextBox)window.FindName("SearchBox");

                // The keyboard needs a window handle. A message-only one is enough and never shows
                // anything, so the layout moves there instead of opening the window.
                var content = (FrameworkElement)window.Content;
                window.Content = null;
                content.DataContext = window.DataContext;
                content.Width = 720;
                content.Height = 640;
                using var source = new HwndSource(new HwndSourceParameters("keyboard") { ParentWindow = new IntPtr(-3), WindowStyle = 0 })
                {
                    RootVisual = content
                };
                Idle(source);

                Assert.True(search.Focus());
                search.Text = Strings.SettingsRestoreSessionTitle;
                Idle(source);
                Assert.True(search.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                var withoutThis = Keyboard.FocusedElement;

                Assert.True(search.Focus());
                Press(source, Key.Tab);

                var reached = Assert.IsType<CheckBox>(Keyboard.FocusedElement);
                Assert.Equal(Strings.SettingsRestoreSessionTitle, AutomationProperties.GetName(reached));
                Assert.NotSame(withoutThis, reached);

                Assert.True(search.Focus());
                search.Text = "zqxj nothing like this";
                Idle(source);
                Assert.True(search.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                var usual = Keyboard.FocusedElement;

                Assert.True(search.Focus());
                Press(source, Key.Tab);

                Assert.Same(usual, Keyboard.FocusedElement);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Idle(HwndSource source) => source.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void Press(HwndSource source, Key key)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
        InputManager.Current.ProcessInput(e);
        Idle(source);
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
