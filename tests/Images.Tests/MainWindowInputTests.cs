using System.Reflection;
using System.Threading;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Controls;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("LocalizationCulture")]
public sealed class MainWindowInputTests : IClassFixture<SettingsRestoreFixture>
{
    [Fact]
    public void IsTextEntryElement_DetectsEditableControls()
    {
        WindowThread.Run(() =>
        {
            Assert.True(MainWindow.IsTextEntryElement(new TextBox()));
            Assert.True(MainWindow.IsTextEntryElement(new PasswordBox()));
            Assert.True(MainWindow.IsTextEntryElement(new RichTextBox()));
            Assert.True(MainWindow.IsTextEntryElement(new ComboBox { IsEditable = true }));
            Assert.False(MainWindow.IsTextEntryElement(new ComboBox { IsEditable = false }));
            Assert.False(MainWindow.IsTextEntryElement(new Button()));
            Assert.False(MainWindow.IsTextEntryElement(null));
        });
    }

    [Fact]
    public void ResetCanvasPointerStateAfterCaptureLoss_ClearsTransientState()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                SetField(window, "_retouchPainting", true);
                SetField(window, "_redEyeCorrectionPainting", true);
                SetField(window, "_exposureBrushPainting", true);
                SetField(window, "_canvasSelectionStart", new PixelCoordinate(1, 1));
                SetField(window, "_cropSelectionStart", new PixelCoordinate(1, 1));
                SetField(window, "_inspectorSelectionStart", new PixelCoordinate(1, 1));

                window.ResetCanvasPointerStateAfterCaptureLoss();

                Assert.False(GetField<bool>(window, "_retouchPainting"));
                Assert.False(GetField<bool>(window, "_redEyeCorrectionPainting"));
                Assert.False(GetField<bool>(window, "_exposureBrushPainting"));
                Assert.Null(GetField<PixelCoordinate?>(window, "_canvasSelectionStart"));
                Assert.Null(GetField<PixelCoordinate?>(window, "_cropSelectionStart"));
                Assert.Null(GetField<PixelCoordinate?>(window, "_inspectorSelectionStart"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-385: hiding the title bar swaps in a WindowChrome with no caption, fullscreen takes it off
    // and puts it back, the picture moves the window only when nothing else wants the drag, and the
    // choice is saved.
    [Fact]
    public void HideTitleBar_DropsTheCaption_StepsAsideForFullscreen_AndIsSaved()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var toggleFullscreen = typeof(MainWindow).GetMethod("ToggleFullscreen", BindingFlags.Instance | BindingFlags.NonPublic)!;

                window.SetTitleBarHidden(true);
                var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window);
                Assert.NotNull(chrome);
                Assert.Equal(0, chrome.CaptionHeight);
                Assert.True(chrome.ResizeBorderThickness.Left > 0);
                Assert.True(SettingsService.Instance.GetBool(Keys.HideTitleBar, false));

                toggleFullscreen.Invoke(window, null);
                Assert.Null(System.Windows.Shell.WindowChrome.GetWindowChrome(window));
                toggleFullscreen.Invoke(window, null);
                Assert.NotNull(System.Windows.Shell.WindowChrome.GetWindowChrome(window));

                Assert.True(MainWindow.PictureDragMovesWindow(titleBarHidden: true, fullscreen: false, maximized: false, zoomed: false, clickCount: 1));
                Assert.False(MainWindow.PictureDragMovesWindow(titleBarHidden: true, fullscreen: false, maximized: false, zoomed: true, clickCount: 1));
                Assert.False(MainWindow.PictureDragMovesWindow(titleBarHidden: true, fullscreen: true, maximized: false, zoomed: false, clickCount: 1));
                Assert.False(MainWindow.PictureDragMovesWindow(titleBarHidden: true, fullscreen: false, maximized: true, zoomed: false, clickCount: 1));
                Assert.False(MainWindow.PictureDragMovesWindow(titleBarHidden: true, fullscreen: false, maximized: false, zoomed: false, clickCount: 2));
                Assert.False(MainWindow.PictureDragMovesWindow(titleBarHidden: false, fullscreen: false, maximized: false, zoomed: false, clickCount: 1));

                window.SetTitleBarHidden(false);
                Assert.Null(System.Windows.Shell.WindowChrome.GetWindowChrome(window));
                Assert.False(SettingsService.Instance.GetBool(Keys.HideTitleBar, true));
            }
            finally
            {
                window.Close();
            }
        });
    }

    // A ToolTip is typed object, and Binding.StringFormat only applies to string targets, so a
    // tooltip bound that way shows the bare shortcut. Open and Paste must name their action.
    [Fact]
    public void EmptyStateButtons_ToolTipsNameTheActionAndItsShortcut()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var shortcuts = Assert.IsType<MainViewModel>(window.DataContext).ShortcutTexts;
                var buttons = FindLogicalDescendants<Button>(window).ToList();
                Button Named(string key) => buttons.Single(button => AutomationProperties.GetName(button) == Strings.Get(key));

                Assert.Equal(
                    Strings.Format(nameof(Strings.MainOpenImageTooltipFormat), shortcuts["open"]),
                    Named("AutomationMainWindowOpenImage").ToolTip);
                Assert.Equal(
                    Strings.Format(nameof(Strings.MainPasteTooltipFormat), shortcuts["paste"]),
                    Named("AutomationMainWindowPasteFromClipboard").ToolTip);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // V140-244: the details panel isn't built with the window, and once built its controls are
    // found by name as before.
    [Fact]
    public void RightSidePanel_IsBuiltAfterTheWindow_AndKeepsItsNames()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                Assert.Null(window.FindName("InspectorOverview"));
                Assert.Null(window.FindName("SidePreviewItems"));

                window.EnsureRightSidePanel();

                var overview = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("InspectorOverview"));
                Assert.IsType<ListBox>(window.FindName("SidePreviewItems"));
                // It binds to the window's view model, so it's the live panel and not a loose copy.
                Assert.Same(window.DataContext, overview.DataContext);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void PremiumShell_UsesCompactImageFirstHierarchy()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            window.EnsureRightSidePanel();
            try
            {
                Assert.Equal(52, Assert.IsType<GroupBorder>(window.FindName("WorkflowRail")).Width);
                Assert.Equal(316, Assert.IsType<Border>(window.FindName("RightSidePanel")).Width);
                Assert.Equal(74, Assert.IsType<ListBox>(window.FindName("FilmstripItems")).MaxHeight);

                Assert.NotNull(window.FindName("ImageContextBar"));
                Assert.NotNull(window.FindName("ImageStageFrame"));
                Assert.NotNull(window.FindName("TransportDock"));
                Assert.NotNull(window.FindName("ImageNavigationGroup"));
                Assert.NotNull(window.FindName("ImageViewGroup"));
                Assert.NotNull(window.FindName("ImageUtilityGroup"));
                Assert.NotNull(window.FindName("InspectorOverview"));

                var fitButton = Assert.IsType<Button>(window.FindName("FitButton"));
                Assert.Equal("Fit", fitButton.Content);
                Assert.Equal(48, fitButton.Width);

                Assert.Equal(Visibility.Collapsed, Assert.IsType<Grid>(window.FindName("CurrentFileInfoRow")).Visibility);
                Assert.Equal(Visibility.Collapsed, Assert.IsType<Expander>(window.FindName("InspectorToolsExpander")).Visibility);
                Assert.False(Assert.IsType<Expander>(window.FindName("FileDetailsExpander")).IsExpanded);
                Assert.False(Assert.IsType<Expander>(window.FindName("MoreDetailsExpander")).IsExpanded);

                var gallery = Assert.IsType<GroupBorder>(window.FindName("GalleryWorkbench"));
                Assert.Equal(new Thickness(24, 20, 24, 20), gallery.Padding);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GenerationDetails_GiveEveryValueItsOwnCopyButton()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            window.EnsureRightSidePanel();
            try
            {
                GenerationFact[] facts =
                [
                    new("Prompt", new string('a', 5000)),
                    new("Seed", "7"),
                    new("Negative prompt", "rain", IsTruncated: true)
                ];
                var list = Assert.IsType<ItemsControl>(window.FindName("GenerationDetailsList"));
                list.ItemsSource = facts;
                list.ApplyTemplate();
                list.Measure(new Size(280, 5000));
                list.Arrange(new Rect(0, 0, 280, 5000));
                list.UpdateLayout();

                var buttons = FindVisualDescendants<Button>(list).ToList();
                Assert.Equal(facts, buttons.Select(button => button.CommandParameter));
                Assert.Equal(["Copy Prompt", "Copy Seed", "Copy Negative prompt"], buttons.Select(AutomationProperties.GetName));
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                Assert.All(buttons, button => Assert.Same(viewModel.CopyGenerationFactCommand, button.Command));

                var shown = FindVisualDescendants<TextBlock>(list).Where(text => text.Visibility == Visibility.Visible).Select(text => text.Text).ToList();
                Assert.Contains(facts[0].Preview, shown);
                Assert.Single(shown, Strings.MetadataGenerationTruncated);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("PhotoMetadataList")]
    [InlineData("HudMetadataList")]
    public void CoordinatesRow_HasCopyMapAndStripBesideIt_AndNoOtherRowDoes(string listName)
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            window.EnsureRightSidePanel();
            try
            {
                var coordinates = new MetadataFact(Strings.MetadataGps, "45.500000, -122.600000") { Location = PhotoLocation.TryCreate(45.5, -122.6) };
                MetadataFact[] facts = [new("Camera", "Test Body"), coordinates, new(Strings.MetadataPlace, "Portland")];
                var list = Assert.IsType<ItemsControl>(window.FindName(listName));
                list.ItemsSource = facts;
                // The HUD list hides itself while the window's own rows are empty.
                list.Visibility = Visibility.Visible;
                list.ApplyTemplate();
                list.Measure(new Size(560, 5000));
                list.Arrange(new Rect(0, 0, 560, 5000));
                list.UpdateLayout();

                var buttons = FindVisualDescendants<Button>(list).Where(IsShown).ToList();
                Assert.Equal([Strings.MetadataLocationCopy, Strings.MetadataLocationOpenMap, Strings.MetadataLocationStrip], buttons.Select(AutomationProperties.GetName));
                Assert.All(buttons, button => Assert.Same(coordinates, button.CommandParameter));
                var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
                Assert.Same(viewModel.CopyPhotoLocationCommand, buttons[0].Command);
                Assert.Same(viewModel.OpenPhotoLocationMapCommand, buttons[1].Command);
                Assert.Same(viewModel.StripLocationCommand, buttons[2].Command);
                Assert.Equal(Strings.MetadataLocationOpenMapHint, buttons[1].ToolTip);
                Assert.All(buttons, button => Assert.True(button.ActualHeight >= 24 && button.ActualWidth >= 24));
            }
            finally
            {
                window.Close();
            }
        });

        // Visible within the list, whatever the window around it shows.
        static bool IsShown(UIElement element)
        {
            for (DependencyObject? at = element; at is not null and not ItemsControl; at = VisualTreeHelper.GetParent(at))
            {
                if (at is UIElement { Visibility: not Visibility.Visible })
                    return false;
            }

            return true;
        }
    }

    [Fact]
    public void Gallery_RealizesOnlyViewportRows()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("GalleryItems"));
                list.ItemsSource = Enumerable.Range(0, 1000).ToArray();
                list.Width = 650;
                list.Height = 320;
                list.ApplyTemplate();
                list.Measure(new Size(650, 320));
                list.Arrange(new Rect(0, 0, 650, 320));
                list.UpdateLayout();

                var panel = FindVisualDescendant<VirtualizingWrapPanel>(list);
                Assert.NotNull(panel);
                Assert.InRange(panel.RealizedItemCount, 1, 50);
                Assert.True(panel.ExtentHeight > panel.ViewportHeight);

                panel.SetVerticalOffset(panel.ExtentHeight / 2);
                list.UpdateLayout();
                Assert.True(panel.VerticalOffset > 0);
                Assert.InRange(panel.RealizedItemCount, 1, 50);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("FilmstripItems")]
    [InlineData("SidePreviewItems")]
    [InlineData("GalleryItems")]
    public void PhotoTiles_SayTheirFileNameAndPositionAndWhichOneIsOpen(string listName)
    {
        WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            foreach (var name in new[] { "a.png", "b.png", "c.png" })
            {
                using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, 8, 8);
                image.Write(System.IO.Path.Combine(temp.Path, name));
            }

            var window = new MainWindow();
            window.EnsureRightSidePanel();
            try
            {
                var viewModel = Assert.IsType<Images.ViewModels.MainViewModel>(window.DataContext);
                viewModel.OpenFile(System.IO.Path.Combine(temp.Path, "b.png"));
                viewModel.IsGalleryOpen = true;
                var list = Assert.IsType<ListBox>(window.FindName(listName));
                AssertTiles(selected: "b.png, 2 of 3");

                // What a right-click on another tile does.
                if (listName != "GalleryItems")
                {
                    list.SelectedIndex = 0;
                    AssertTiles(selected: "b.png, 2 of 3");
                }

                viewModel.IsGalleryOpen = false;
                viewModel.OpenFile(System.IO.Path.Combine(temp.Path, "c.png"));
                viewModel.IsGalleryOpen = true;
                AssertTiles(selected: "c.png, 3 of 3");

                void AssertTiles(string selected)
                {
                    list.ApplyTemplate();
                    list.Measure(new Size(900, 320));
                    list.Arrange(new Rect(0, 0, 900, 320));
                    list.UpdateLayout();

                    var peer = UIElementAutomationPeer.CreatePeerForElement(list);
                    peer.ResetChildrenCache();
                    var tiles = peer.GetChildren().OfType<ListBoxItemAutomationPeer>().ToArray();
                    Assert.Equal(["a.png, 1 of 3", "b.png, 2 of 3", "c.png, 3 of 3"], tiles.Select(tile => tile.GetName()));
                    Assert.Equal(
                        [selected],
                        tiles.Where(tile => ((ISelectionItemProvider)tile.GetPattern(PatternInterface.SelectionItem)).IsSelected)
                            .Select(tile => tile.GetName()));

                    var parts = tiles.SelectMany(Descendants).ToArray();
                    Assert.Equal(
                        tiles.Select(tile => tile.GetName()),
                        parts.Where(part => part.GetAutomationControlType() == AutomationControlType.Button).Select(part => part.GetName()));
                    Assert.All(
                        parts.Where(part => part.GetAutomationControlType() == AutomationControlType.Image),
                        part => Assert.EndsWith(".png", part.GetName(), StringComparison.Ordinal));
                    Assert.DoesNotContain(parts, part => part.GetName().Contains("ViewModels", StringComparison.Ordinal));
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ArchivePages_SayTheirPageNumber()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("ContinuousArchiveReader"));
                using var page = new Images.ViewModels.ArchiveContinuousPageItem(1, 4, (_, _) => throw new InvalidOperationException());
                list.ItemsSource = new[] { page };
                list.ApplyTemplate();
                list.Measure(new Size(600, 600));
                list.Arrange(new Rect(0, 0, 600, 600));
                list.UpdateLayout();

                var tile = Assert.Single(UIElementAutomationPeer.CreatePeerForElement(list).GetChildren().OfType<ListBoxItemAutomationPeer>());
                Assert.Equal(page.PageLabel, tile.GetName());
            }
            finally
            {
                window.Close();
            }
        });
    }

    // Without a name of its own, a list item is announced as whatever its row object says it is.
    [Fact]
    public void ListRows_AreAnnouncedByTheirText()
    {
        WindowThread.Run(() =>
        {
            var list = new ListBox { ItemsSource = new[] { new SemanticSearchRootRow(@"D:\Photos", IsOnline: true, "Online") } };
            var host = new Border { Child = list };
            host.Measure(new Size(300, 300));
            host.Arrange(new Rect(0, 0, 300, 300));
            host.UpdateLayout();

            var row = Assert.Single(UIElementAutomationPeer.CreatePeerForElement(list).GetChildren().OfType<ListBoxItemAutomationPeer>());
            Assert.Equal(@"D:\Photos, Online", row.GetName());
        });
    }

    [Theory]
    [InlineData("Images.BatchProcessorWindow+BatchOperationOption")]
    [InlineData("Images.BatchProcessorWindow+BatchOperationRow")]
    [InlineData("Images.EditStackWindow+EditCopyRow")]
    [InlineData("Images.EditStackWindow+EditOperationRow")]
    [InlineData("Images.FaceReviewItemViewModel")]
    [InlineData("Images.ImportInboxWindow+ImportInboxRow")]
    [InlineData("Images.PipelineStepViewModel")]
    [InlineData("Images.SemanticSearchResultRow")]
    [InlineData("Images.SemanticSearchRootRow")]
    [InlineData("Images.Services.BatchPreviewItem")]
    [InlineData("Images.Services.BatchProcessorPreset")]
    [InlineData("Images.Services.DuplicateCleanupFinding")]
    [InlineData("Images.Services.ExportPreviewPreset")]
    [InlineData("Images.Services.FileHealthFinding")]
    [InlineData("Images.Services.KeywordSetDefinition")]
    [InlineData("Images.Services.LocalModelStatus")]
    [InlineData("Images.Services.RecoveryActionRecord")]
    [InlineData("Images.Services.ResizeDimensionModeOption")]
    [InlineData("Images.Services.ResizeFilterPreset")]
    [InlineData("Images.ViewModels.ArchiveContinuousPageItem")]
    [InlineData("Images.ViewModels.FolderPreviewItem")]
    [InlineData("Images.ViewModels.ShortcutSettingRow")]
    public void ListRowTypes_HaveTheirOwnText(string typeName)
    {
        var type = typeof(MainWindow).Assembly.GetType(typeName, throwOnError: true)!;
        var toString = type.GetMethod(nameof(ToString), Type.EmptyTypes)!;

        Assert.Equal(type, toString.DeclaringType);
        Assert.False(toString.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false), "Only the record default.");
    }

    [Fact]
    public void GalleryWheel_EightSmallStepsScrollLikeOneNotch()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("GalleryItems"));
                list.ItemsSource = Enumerable.Range(0, 1000).ToArray();
                list.Width = 650;
                list.Height = 320;
                list.ApplyTemplate();
                list.Measure(new Size(650, 320));
                list.Arrange(new Rect(0, 0, 650, 320));
                list.UpdateLayout();
                var panel = FindVisualDescendant<VirtualizingWrapPanel>(list);
                Assert.NotNull(panel);

                for (var i = 0; i < 8; i++)
                    Wheel(panel, -15);
                var afterSmallSteps = panel.VerticalOffset;

                panel.SetVerticalOffset(0);
                Wheel(panel, -120);

                Assert.Equal(panel.ItemHeight * 3, panel.VerticalOffset, precision: 6);
                Assert.Equal(panel.VerticalOffset, afterSmallSteps, precision: 6);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void Wheel(UIElement element, int delta)
        => element.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent
        });

    [Fact]
    public void GalleryPanel_KeepsEveryTileThroughScrollingAndListChanges()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var items = new System.Collections.ObjectModel.ObservableCollection<string>(
                    Enumerable.Range(0, 200).Select(index => $"item {index}"));
                var list = Assert.IsType<ListBox>(window.FindName("GalleryItems"));
                list.ItemsSource = items;
                list.ApplyTemplate();
                Layout();
                var panel = FindVisualDescendant<VirtualizingWrapPanel>(list);
                Assert.NotNull(panel);
                AssertTiles("first layout");

                panel.SetVerticalOffset(panel.ExtentHeight);
                Layout();
                AssertTiles("after scrolling to the end");

                panel.SetVerticalOffset(0);
                Layout();
                AssertTiles("after scrolling back");

                items.RemoveAt(1);
                Layout();
                AssertTiles("after a removal");

                items.Move(4, 0);
                Layout();
                AssertTiles("after a move");

                items.Insert(0, "inserted");
                Layout();
                AssertTiles("after an insertion");

                items[2] = "replaced";
                Layout();
                AssertTiles("after a replacement");

                items.Clear();
                items.Add("only");
                Layout();
                AssertTiles("after a reset");

                void Layout()
                {
                    list.Measure(new Size(650, 320));
                    list.Arrange(new Rect(0, 0, 650, 320));
                    list.UpdateLayout();
                }

                void AssertTiles(string when)
                {
                    var tiles = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(panel))
                        .Select(index => Assert.IsType<ListBoxItem>(VisualTreeHelper.GetChild(panel, index)))
                        .ToArray();
                    var first = list.ItemContainerGenerator.IndexFromContainer(tiles[0]);
                    Assert.True(first >= 0, when);
                    Assert.True(first * panel.ItemHeight / Math.Floor(650 / panel.ItemWidth) <= panel.VerticalOffset + panel.ItemHeight, when);
                    var expected = items.Skip(first).Take(tiles.Length).ToArray();
                    Assert.True(
                        expected.SequenceEqual(tiles.Select(tile => tile.Content as string)),
                        $"{when}: expected {string.Join(", ", expected)}; showed {string.Join(", ", tiles.Select(tile => tile.Content))}");
                    var needed = Math.Min(items.Count - first, (int)(Math.Floor(650 / panel.ItemWidth) * Math.Ceiling(320 / panel.ItemHeight)));
                    Assert.True(tiles.Length >= needed, $"{when}: {tiles.Length} tiles for {needed} places");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GalleryTile_FitsItsRowAtEverySize()
    {
        WindowThread.Run(() =>
        {
            var window = new MainWindow();
            var viewModel = Assert.IsType<Images.ViewModels.MainViewModel>(window.DataContext);
            // The size is saved to the settings that every test in this process shares. Left at 320,
            // a later test's gallery wraps its tiles into rows it doesn't expect (V140-321).
            var sizeBefore = viewModel.GalleryTileSize;
            try
            {
                var list = Assert.IsType<ListBox>(window.FindName("GalleryItems"));
                list.ItemsSource = new[] { "one" };
                foreach (var size in new[] { 120d, 180d, 320d })
                {
                    viewModel.GalleryTileSize = size;
                    list.ApplyTemplate();
                    list.Measure(new Size(650, 600));
                    list.Arrange(new Rect(0, 0, 650, 600));
                    list.UpdateLayout();

                    var panel = FindVisualDescendant<VirtualizingWrapPanel>(list);
                    Assert.NotNull(panel);
                    var tile = FindVisualDescendant<Button>(panel);
                    Assert.NotNull(tile);
                    tile.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(
                        tile.DesiredSize.Height <= panel.ItemHeight,
                        $"size {size}: the tile needs {tile.DesiredSize.Height:F1} and its row has {panel.ItemHeight:F1}");
                }
            }
            finally
            {
                viewModel.GalleryTileSize = sizeBefore;
                window.Close();
            }
        });
    }

    [Fact]
    public void PrimaryWindows_ResolveVisibleCopyFromPseudoLocale()
    {
        WindowThread.Run(() =>
        {
            var previousCulture = Strings.Culture;
            var previousCurrentCulture = CultureInfo.CurrentCulture;
            var previousUiCulture = CultureInfo.CurrentUICulture;
            MainWindow? mainWindow = null;
            try
            {
                var pseudoCulture = CultureInfo.GetCultureInfo("qps-ploc");
                Strings.Culture = pseudoCulture;
                CultureInfo.CurrentCulture = pseudoCulture;
                CultureInfo.CurrentUICulture = pseudoCulture;

                mainWindow = new MainWindow();

                var viewport = Assert.IsType<Grid>(mainWindow.FindName("Viewport"));
                var openItem = Assert.IsType<MenuItem>(viewport.ContextMenu!.Items[0]);
                Assert.StartsWith("[!!", Assert.IsType<string>(openItem.Header), StringComparison.Ordinal);

                var mainTexts = FindLogicalDescendants<TextBlock>(mainWindow)
                    .Select(textBlock => textBlock.Text)
                    .ToArray();
                Assert.Contains(mainTexts, text =>
                    text.StartsWith("[!!", StringComparison.Ordinal) &&
                    text.Contains("Open an image to begin", StringComparison.Ordinal));

                var aboutHeading = Strings.Get("AboutCodecCapabilityHeading");
                Assert.StartsWith("[!!", aboutHeading, StringComparison.Ordinal);
                Assert.Contains("Codec capability", aboutHeading, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    mainTexts.Append(aboutHeading),
                    text => text.StartsWith('!') && text.EndsWith('!'));
            }
            finally
            {
                mainWindow?.Close();
                Strings.Culture = previousCulture;
                CultureInfo.CurrentCulture = previousCurrentCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        });
    }

    private static IEnumerable<T> FindLogicalDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dependencyObject) continue;
            if (dependencyObject is T match) yield return match;
            foreach (var nested in FindLogicalDescendants<T>(dependencyObject))
                yield return nested;
        }
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisualDescendants<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<AutomationPeer> Descendants(AutomationPeer peer)
        => (peer.GetChildren() ?? []).SelectMany(child => Descendants(child).Prepend(child));

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindVisualDescendant<T>(child) is { } nested) return nested;
        }

        return null;
    }

    private static void SetField(MainWindow window, string name, object? value)
        => GetFieldInfo(name).SetValue(window, value);

    private static T? GetField<T>(MainWindow window, string name)
        => (T?)GetFieldInfo(name).GetValue(window);

    private static FieldInfo GetFieldInfo(string name)
        => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
           ?? throw new InvalidOperationException($"Field not found: {name}");
}
