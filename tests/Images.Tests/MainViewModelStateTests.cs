using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Services;
using Images.ViewModels;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class MainViewModelStateTests
{
    [Fact]
    public void GainMapOverlay_ShowsForAnUltraHdrJpegOnly_AndClearsOnNavigation()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var hdr = Path.Combine(temp.Path, "a-ultra.jpg");
            File.WriteAllBytes(hdr, UltraHdrFixture.Build().Bytes);
            var plain = WritePng(temp.Path, "b-plain.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));

            viewModel.OpenFile(hdr);
            PumpUntil(() => viewModel.CanShowGainMap, timeoutSeconds: 15);
            viewModel.ToggleGainMapOverlayCommand.Execute(null);
            PumpUntil(() => viewModel.IsGainMapOverlayVisible, timeoutSeconds: 15);
            Assert.Equal(8, viewModel.GainMapOverlay!.PixelWidth);

            viewModel.ToggleGainMapOverlayCommand.Execute(null);
            Assert.False(viewModel.IsGainMapOverlayVisible);
            viewModel.ToggleGainMapOverlayCommand.Execute(null);
            PumpUntil(() => viewModel.IsGainMapOverlayVisible, timeoutSeconds: 15);

            viewModel.OpenFile(plain);
            PumpUntil(() => !viewModel.IsMetadataLoading, timeoutSeconds: 15);
            Assert.False(viewModel.IsGainMapOverlayVisible);
            Assert.False(viewModel.CanShowGainMap);
            Assert.False(viewModel.ToggleGainMapOverlayCommand.CanExecute(null));
        });
    }

    [Fact]
    public void OpenFile_PopulatesFolderPreviewAndSortState()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image10 = WritePng(temp.Path, "image10.png");
            var image2 = WritePng(temp.Path, "image2.png");
            var image1 = WritePng(temp.Path, "image1.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image10);

            Assert.Equal(image10, viewModel.CurrentPath);
            Assert.Equal("3 / 3", viewModel.PositionText);
            Assert.True(viewModel.ShowFilmstrip);
            Assert.Equal(DirectorySortMode.NaturalName, viewModel.CurrentSortMode);
            Assert.Equal("Sort: Name", viewModel.FolderSortLabel);
            Assert.Equal([image1, image2, image10], viewModel.FolderPreviewItems.Select(i => i.Path));
            Assert.True(viewModel.FolderPreviewItems.Single(i => i.Path == image10).IsCurrent);

            viewModel.SetFolderSortCommand.Execute(DirectorySortMode.NameDescending);

            Assert.Equal(DirectorySortMode.NameDescending, viewModel.CurrentSortMode);
            Assert.Equal("Sort: Z to A", viewModel.FolderSortLabel);
            Assert.Equal("1 / 3", viewModel.PositionText);
            Assert.Equal([image10, image2, image1], viewModel.FolderPreviewItems.Select(i => i.Path));
            Assert.True(viewModel.FolderPreviewItems[0].IsCurrent);
        });
    }

    [Fact]
    public void HasImage_UsesCachedAvailabilityUntilNavigatorRefresh()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var navigator = new DirectoryNavigator();
            navigator.OpenExplicitList([first, second]);
            using var viewModel = CreateViewModelWithFastPreview(temp, navigator: navigator);

            viewModel.OpenFile(first);

            Assert.True(viewModel.HasImage);

            File.Delete(first);

            Assert.True(viewModel.HasImage);

            navigator.OpenExplicitList([second]);

            Assert.Equal(second, viewModel.CurrentPath);
            Assert.True(viewModel.HasImage);
        });
    }

    [Fact]
    public void StartListenMode_PortInUse_ToastsInsteadOfCrashing()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            blocker.Server.ExclusiveAddressUse = true;
            blocker.Start();
            try
            {
                var port = ((System.Net.IPEndPoint)blocker.LocalEndpoint).Port;
                using var vm = new MainViewModel(CreateSettings(temp));

                vm.StartListenMode(port);

                Assert.False(vm.IsListening);
                Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), vm.ToastMessage);
            }
            finally
            {
                blocker.Stop();
            }
        });
    }

    [Fact]
    public void SetFolderSort_PersistsAndRestoresOnNewInstance()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "pic.png");
            var settings = CreateSettings(temp);

            using (var vm1 = new MainViewModel(settings))
            {
                vm1.OpenFile(image);
                vm1.SetFolderSortCommand.Execute(DirectorySortMode.ExplorerLike);
                Assert.Equal(DirectorySortMode.ExplorerLike, vm1.CurrentSortMode);
            }

            // A fresh ViewModel backed by the same DB should restore the persisted sort mode.
            using var vm2 = new MainViewModel(settings);
            Assert.Equal(DirectorySortMode.ExplorerLike, vm2.CurrentSortMode);
        });
    }

    [Fact]
    public void CommandPalette_UsesPersistedShortcutOverrides()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var settings = CreateSettings(temp);
            settings.SetHotkey(CommandIds.BatchProcessor, "B", "Control, Alt");

            using var viewModel = new MainViewModel(settings);
            viewModel.CommandPaletteFilterText = "batch";

            var item = Assert.Single(viewModel.FilteredCommandPaletteItems, i => i.CommandId == CommandIds.BatchProcessor);
            Assert.Equal("Ctrl+Alt+B", viewModel.ShortcutTexts[CommandIds.BatchProcessor]);
            Assert.Equal("Ctrl+Alt+B", item.Shortcut);
        });
    }

    [Fact]
    public void CommandPalette_ExposesExplorerLikeSortFallback()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.CommandPaletteFilterText = "explorer";

            Assert.Contains(
                viewModel.FilteredCommandPaletteItems,
                item => item.Name == "Sort by Explorer-like name order");
        });
    }

    [Fact]
    public void CommandPalette_DefaultOrderStartsWithCommonViewerCommands()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(first);
            viewModel.RefreshCommandPalette();

            var leadingIds = viewModel.FilteredCommandPaletteItems
                .Where(item => !string.IsNullOrEmpty(item.CommandId))
                .Take(7)
                .Select(item => item.CommandId)
                .ToArray();

            Assert.Equal(
                [
                    CommandIds.Open,
                    CommandIds.BrowseFolder,
                    CommandIds.Next,
                    CommandIds.Previous,
                    CommandIds.First,
                    CommandIds.Last,
                    CommandIds.Refresh
                ],
                leadingIds);
        });
    }

    [Fact]
    public void CommandPalette_GroupsAdvancedToolsAndMatchesSynonyms()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.CommandPaletteFilterText = "bulk export";

            var item = Assert.Single(
                viewModel.FilteredCommandPaletteItems,
                item => item.CommandId == CommandIds.BatchProcessor);
            Assert.Equal("Advanced tools", item.Category);
        });
    }

    [Fact]
    public void CommandPalette_ReviewQueryReturnsOnlyFaceRegionWorkbench()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.CommandPaletteFilterText = "review";

            var item = Assert.Single(viewModel.FilteredCommandPaletteItems);
            Assert.Equal(Images.Localization.Strings.Get("FaceReviewHeading"), item.Name);
            Assert.Equal("Advanced tools", item.Category);
        });
    }

    [Fact]
    public void ToggleFilmstrip_PersistsPreferenceAndSwitchesPreviewSurface()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            var settings = CreateSettings(temp);
            using var viewModel = new MainViewModel(settings);

            viewModel.OpenFile(first);
            Assert.True(viewModel.ShowFilmstrip);
            Assert.False(viewModel.ShowSideFolderPreview);

            viewModel.ToggleFilmstripCommand.Execute(null);

            Assert.False(settings.GetBool(Keys.FilmstripVisible, true));
            Assert.False(viewModel.ShowFilmstrip);
            Assert.True(viewModel.ShowSideFolderPreview);
            Assert.Equal("Filmstrip hidden", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void GalleryCommand_OpensWithCurrentSelectionAndOpenSelectedLoadsItem()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var third = WritePng(temp.Path, "c.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(second);

            Assert.True(viewModel.CanToggleGallery);
            Assert.False(viewModel.IsGalleryOpen);
            Assert.Contains("3 items", viewModel.GalleryStatusText);

            viewModel.ToggleGalleryCommand.Execute(null);

            Assert.True(viewModel.IsGalleryOpen);
            Assert.True(viewModel.ShowGallery);
            Assert.Equal(second, viewModel.SelectedGalleryItem?.Path);
            Assert.Equal("Gallery open", viewModel.ToastMessage);

            viewModel.SelectedGalleryItem = viewModel.FolderPreviewItems.Single(item => item.Path == third);
            viewModel.OpenSelectedGalleryItemCommand.Execute(null);
            // Opening from the gallery decodes in the background since V140-208.
            PumpUntil(() => viewModel.CurrentPath == third, timeoutSeconds: 15);

            Assert.Equal(third, viewModel.CurrentPath);
            Assert.False(viewModel.IsGalleryOpen);
            Assert.Equal("3 / 3", viewModel.PositionText);
        });
    }

    [Fact]
    public void GalleryCommand_ReanchorsSelectionWhenSortChanges()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image10 = WritePng(temp.Path, "image10.png");
            WritePng(temp.Path, "image2.png");
            WritePng(temp.Path, "image1.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image10);
            viewModel.ToggleGalleryCommand.Execute(null);

            viewModel.SetFolderSortCommand.Execute(DirectorySortMode.NameDescending);

            Assert.True(viewModel.IsGalleryOpen);
            Assert.True(viewModel.ShowGallery);
            Assert.Equal(DirectorySortMode.NameDescending, viewModel.CurrentSortMode);
            Assert.Equal(image10, viewModel.SelectedGalleryItem?.Path);
            Assert.Equal("3 items · Sort: Z to A", viewModel.GalleryStatusText);
        });
    }

    // V140-268: a gallery tile shows the marks in its photo's sidecar once it is on screen, a mark
    // set in the viewer reaches the tile at once, and turning marks off takes them all away.
    [Fact]
    public void GalleryMarks_ShowSidecarMarksAndViewerChanges_AndTheSettingTakesThemOff()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            PhotoFlagSidecar.Update(second, flags => flags with { Rating = 4, Label = "Green" });
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.PhotoFlagWriter = new PhotoFlagService(() => null);

            viewModel.OpenFile(first);
            viewModel.ToggleGalleryCommand.Execute(null);
            var marked = viewModel.GalleryItems.Single(item => item.Path == second);
            viewModel.EnsurePreviewThumbnailCommand.Execute(marked);
            PumpUntil(() => marked.HasMarks, timeoutSeconds: 10);

            Assert.True(viewModel.ShowGalleryMarks);
            Assert.Equal(4, marked.Marks.Rating);
            Assert.Equal("Green", marked.ColorLabel);

            viewModel.SetRatingCommand.Execute(2);

            Assert.Equal("\u2605\u2605", viewModel.GalleryItems.Single(item => item.Path == first).RatingStars);

            viewModel.ShowGalleryMarks = false;

            Assert.All(viewModel.GalleryItems, item => Assert.False(item.HasMarks));
        });
    }

    [Fact]
    public void GalleryStacks_FoldABurstIntoOneTile_ExpandPickACoverWithUndo_AndTurnOff()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "a.png");
            var b = WritePng(temp.Path, "b.png");
            var c = WritePng(temp.Path, "c.png");
            var d = WritePng(temp.Path, "d.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            var uiThread = Environment.CurrentManagedThreadId;
            var builtOn = uiThread;
            viewModel.GalleryStackBuilder = (_, _) =>
            {
                builtOn = Environment.CurrentManagedThreadId;
                var burst = new[] { a, b, c }.Select(StackRecord).ToArray();
                return [new NearDuplicateStack("burst", burst[0], burst, 0, TimeSpan.Zero, null)];
            };
            string[] Tiles() => viewModel.GalleryItems.Select(item => item.Path).ToArray();

            viewModel.OpenFile(d);
            viewModel.ToggleGalleryCommand.Execute(null);
            PumpUntil(() => viewModel.GalleryItems.Count == 2, timeoutSeconds: 10);

            Assert.NotEqual(uiThread, builtOn);
            Assert.Equal([a, d], Tiles());
            var stackTile = viewModel.GalleryItems[0];
            Assert.Equal(3, stackTile.StackCount);
            Assert.True(stackTile.ShowStackBadge);
            Assert.Equal("3", stackTile.StackBadgeText);
            Assert.Contains("Stack of 3 photos", stackTile.GalleryItemStatus, StringComparison.Ordinal);
            Assert.False(viewModel.GalleryItems[1].ShowStackBadge);
            Assert.False(viewModel.ToggleGalleryStackCommand.CanExecute(viewModel.GalleryItems[1]));

            viewModel.ToggleGalleryStackCommand.Execute(stackTile);

            Assert.Equal([a, b, c, d], Tiles());
            var member = viewModel.GalleryItems.Single(item => item.Path == b);
            Assert.True(member.ShowStackBadge);
            Assert.True(viewModel.UseAsStackCoverCommand.CanExecute(member));
            Assert.False(viewModel.UseAsStackCoverCommand.CanExecute(stackTile));

            viewModel.UseAsStackCoverCommand.Execute(member);
            viewModel.ToggleGalleryStackCommand.Execute(member);

            Assert.Equal([b, d], Tiles());
            Assert.Same(member, viewModel.SelectedGalleryItem);

            viewModel.ToastUndoCommand.Execute(null);

            Assert.Equal([a, d], Tiles());

            viewModel.StackGalleryBursts = false;

            Assert.Equal([a, b, c, d], Tiles());
            Assert.All(viewModel.GalleryItems, item => Assert.False(item.ShowStackBadge));
        });

        static CatalogAssetRecord StackRecord(string path) => new(
            path, path, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, "PNG", "PNG", null, [], null, null,
            DateTimeOffset.UnixEpoch);
    }

    // V140-343: renaming a photo outside the burst keeps the burst folded while its stacks are
    // worked out again, and a re-sort of the same photos works nothing out again.
    [Fact]
    public void GalleryStacks_StayFoldedThroughARename_AndAResortStartsNoBuild()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "a.png");
            var b = WritePng(temp.Path, "b.png");
            var c = WritePng(temp.Path, "c.png");
            var d = WritePng(temp.Path, "d.png");
            var renamed = Path.Combine(temp.Path, "z.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            using var hold = new ManualResetEventSlim(true);
            var builds = 0;
            viewModel.GalleryStackBuilder = (_, token) =>
            {
                Interlocked.Increment(ref builds);
                hold.Wait(token);
                var burst = new[] { a, b, c }.Select(StackRecord).ToArray();
                return [new NearDuplicateStack("burst", burst[0], burst, 0, TimeSpan.Zero, null)];
            };

            viewModel.OpenFile(d);
            viewModel.ToggleGalleryCommand.Execute(null);
            PumpUntil(() => viewModel.GalleryItems.Count == 2, timeoutSeconds: 10);

            hold.Reset();
            viewModel.EditableStem = "z";
            viewModel.FlushPendingRename();
            PumpUntil(() => viewModel.GalleryItems.Any(item => item.Path == renamed) && Volatile.Read(ref builds) >= 2, timeoutSeconds: 10);
            var counts = new List<int>();
            for (var i = 0; i < 20; i++)
            {
                PumpFor(TimeSpan.FromMilliseconds(20));
                counts.Add(viewModel.GalleryItems.Count);
            }

            Assert.All(counts, count => Assert.Equal(2, count));
            Assert.Equal(3, viewModel.GalleryItems[0].StackCount);
            hold.Set();
            PumpFor(TimeSpan.FromMilliseconds(300));
            var built = Volatile.Read(ref builds);

            viewModel.SetFolderSortCommand.Execute(DirectorySortMode.NameDescending);
            PumpFor(TimeSpan.FromMilliseconds(300));

            Assert.Equal(built, Volatile.Read(ref builds));
            Assert.Equal([renamed, a], viewModel.GalleryItems.Select(item => item.Path).ToArray());
        });

        static CatalogAssetRecord StackRecord(string path) => new(
            path, path, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, "PNG", "PNG", null, [], null, null,
            DateTimeOffset.UnixEpoch);
    }

    // V140-314: the photo picked to stand for a stack still does after a restart, even though
    // another photo joined the stack and gave it a new id. Once the chosen photo leaves the stack,
    // the stack shows its default cover again.
    [Fact]
    public void GalleryStacks_KeepAChosenCoverAfterARestart_UntilThePhotoLeavesTheStack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "a.png");
            var b = WritePng(temp.Path, "b.png");
            var c = WritePng(temp.Path, "c.png");
            var d = WritePng(temp.Path, "d.png");
            var e = WritePng(temp.Path, "e.png");

            using (var first = OpenWithStack(3, a, b, c))
            {
                Assert.Equal([a, d, e], Tiles(first));
                first.ToggleGalleryStackCommand.Execute(first.GalleryItems[0]);
                first.UseAsStackCoverCommand.Execute(first.GalleryItems.Single(item => item.Path == b));
            }

            using (var restarted = OpenWithStack(2, a, b, c, d))
                Assert.Equal([b, e], Tiles(restarted));

            using (var chosenLeft = OpenWithStack(3, a, c, d))
                Assert.Equal([a, b, e], Tiles(chosenLeft));

            MainViewModel OpenWithStack(int tiles, params string[] burst)
            {
                var viewModel = CreateViewModelWithFastPreview(temp);
                viewModel.GalleryStackBuilder = (_, _) =>
                {
                    var records = burst.Select(StackRecord).ToArray();
                    var id = string.Join("+", burst.Select(Path.GetFileName));
                    return [new NearDuplicateStack(id, records[0], records, 0, TimeSpan.Zero, null)];
                };
                viewModel.OpenFile(e);
                viewModel.ToggleGalleryCommand.Execute(null);
                PumpUntil(() => viewModel.GalleryItems.Count == tiles, timeoutSeconds: 10);
                return viewModel;
            }

            static string[] Tiles(MainViewModel viewModel) => viewModel.GalleryItems.Select(item => item.Path).ToArray();
        });

        static CatalogAssetRecord StackRecord(string path) => new(
            path, path, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, "PNG", "PNG", null, [], null, null,
            DateTimeOffset.UnixEpoch);
    }

    // V140-317: the privacy reset in Settings takes the chosen stack covers out. When Settings
    // closes, the open gallery shows the default cover, and the reset's Undo brings the chosen one back.
    [Fact]
    public void GalleryStacks_PrivacyResetShowsTheDefaultCoverInTheOpenGallery_AndUndoBringsTheChosenOneBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "a.png");
            var b = WritePng(temp.Path, "b.png");
            var c = WritePng(temp.Path, "c.png");
            var d = WritePng(temp.Path, "d.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.GalleryStackBuilder = (_, _) =>
            {
                var burst = new[] { a, b, c }.Select(StackRecord).ToArray();
                return [new NearDuplicateStack("burst", burst[0], burst, 0, TimeSpan.Zero, null)];
            };
            string[] Tiles() => viewModel.GalleryItems.Select(item => item.Path).ToArray();

            viewModel.OpenFile(d);
            viewModel.ToggleGalleryCommand.Execute(null);
            PumpUntil(() => viewModel.GalleryItems.Count == 2, timeoutSeconds: 10);
            viewModel.ToggleGalleryStackCommand.Execute(viewModel.GalleryItems[0]);
            var chosen = viewModel.GalleryItems.Single(item => item.Path == b);
            viewModel.UseAsStackCoverCommand.Execute(chosen);
            viewModel.ToggleGalleryStackCommand.Execute(chosen);
            Assert.Equal([b, d], Tiles());

            var appData = Directory.CreateDirectory(Path.Combine(temp.Path, "app-data")).FullName;
            var settings = new SettingsViewModel(CreateSettings(temp), new LocalDataStoreRegistry(() => appData));
            settings.ClearDerivedDataCommand.Execute(null);
            viewModel.RefreshSettingsFromStore();

            Assert.Equal([a, d], Tiles());
            Assert.True(viewModel.GalleryItems[0].IsStackCover);

            settings.StatusUndo.UndoCommand.Execute(null);
            viewModel.RefreshSettingsFromStore();

            Assert.Equal([b, d], Tiles());
            Assert.True(viewModel.GalleryItems[0].IsStackCover);
        });

        static CatalogAssetRecord StackRecord(string path) => new(
            path, path, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, "PNG", "PNG", null, [], null, null,
            DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void PseudoLocale_GalleryStatusFilmstripLabelsAndSortToastAreTranslated()
    {
        RunOnSta(() =>
        {
            var previousCulture = Images.Localization.Strings.Culture;
            try
            {
                Images.Localization.Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("qps-ploc");
                using var temp = TestDirectory.Create();
                var image10 = WritePng(temp.Path, "image10.png");
                WritePng(temp.Path, "image2.png");
                WritePng(temp.Path, "image1.png");
                using var viewModel = CreateViewModelWithFastPreview(temp);

                viewModel.OpenFile(image10);
                viewModel.ToggleGalleryCommand.Execute(null);
                viewModel.SetFolderSortCommand.Execute(DirectorySortMode.NameDescending);

                AssertPseudo(viewModel.ToastMessage);
                AssertPseudo(viewModel.GalleryStatusText);
                AssertPseudo(viewModel.PositionText);
                AssertPseudo(viewModel.FolderSortTooltip);
                Assert.NotEmpty(viewModel.FolderPreviewItems);
                Assert.All(viewModel.FolderPreviewItems, item => AssertPseudo(item.PositionText));
            }
            finally
            {
                Images.Localization.Strings.Culture = previousCulture;
            }
        });

        static void AssertPseudo(string? value)
        {
            Assert.NotNull(value);
            Assert.StartsWith("[!!", value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GalleryCommand_RefreshesCurrentItemWithoutResettingCollection()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var third = WritePng(temp.Path, "c.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(second);
            viewModel.ToggleGalleryCommand.Execute(null);

            var resets = 0;
            viewModel.GalleryItems.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                    resets++;
            };

            viewModel.NextCommand.Execute(null);

            PumpUntil(() =>
                !viewModel.IsOperationBusy &&
                string.Equals(viewModel.CurrentPath, third, StringComparison.OrdinalIgnoreCase));

            Assert.Equal(0, resets);
            Assert.Equal([first, second, third], viewModel.GalleryItems.Select(item => item.Path));
            Assert.Contains(viewModel.GalleryItems, item => item.Path == third && item.IsCurrent);
        });
    }

    [Fact]
    public void CurrentDrawing_IsOnlyThereWhileThePictureShowsItAsItIs()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WritePng(temp.Path, "a.png");
            var drawing = temp.WriteFile(
                "b.svg",
                """<svg xmlns="http://www.w3.org/2000/svg" width="40" height="30"><rect width="40" height="30" fill="#f00"/></svg>""");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            var changed = new List<string>();
            viewModel.PropertyChanged += RecordChangedProperty(changed);

            Assert.Null(viewModel.CurrentDrawing);
            viewModel.OpenFile(drawing);
            var current = viewModel.CurrentDrawing;
            Assert.NotNull(current);
            Assert.Contains(nameof(viewModel.CurrentDrawing), changed);

            viewModel.ChannelMode = ChannelMode.Red;
            Assert.Null(viewModel.CurrentDrawing);
            viewModel.ChannelMode = ChannelMode.Normal;
            Assert.Same(current, viewModel.CurrentDrawing);

            viewModel.OpenFile(photo);
            Assert.Null(viewModel.CurrentDrawing);
        });
    }

    [Fact]
    public void OpeningADocument_RendersItAndThatPageBecomesItsThumbnail()
    {
        if (!CodecRuntime.Status.GhostscriptAvailable)
            Assert.Skip("Ghostscript isn't staged in this checkout; run scripts\\Prepare-GhostscriptBundle.ps1.");

        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WritePng(temp.Path, "a.png");
            var document = temp.WriteFile(
                "b.eps",
                "%!PS-Adobe-3.0 EPSF-3.0\n%%BoundingBox: 0 0 90 60\n1 0 0 setrgbcolor 0 0 90 60 rectfill showpage\n%%EOF\n");
            var decoded = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path =>
            {
                decoded.Enqueue(path);
                return MagickSafeReader.Read(path);
            });
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: new FolderPreviewController(
                    Dispatcher.CurrentDispatcher,
                    isDisposed: () => false,
                    cache.GetOrCreateImageSource,
                    cache.StoreRendered),
                photoMetadata: null,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: null);

            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.FolderPreviewItems is [{ HasThumbnail: true }, { IsHeld: true }], timeoutSeconds: 60);

            viewModel.OpenFile(document);
            PumpUntil(
                () => viewModel.HasDisplayImage && viewModel.CurrentPath == document && viewModel.FolderPreviewItems[1].HasThumbnail,
                timeoutSeconds: 60);

            Assert.Contains("Ghostscript", viewModel.DecoderUsed, StringComparison.Ordinal);
            var thumbnail = Assert.IsAssignableFrom<BitmapSource>(viewModel.FolderPreviewItems[1].Thumbnail);
            Assert.Equal(1.5, thumbnail.PixelWidth / (double)thumbnail.PixelHeight, 1);
            Assert.Equal([photo], decoded);
        });
    }

    [Fact]
    public void GalleryFilter_NarrowsItemsAndShowsEmptyFilterState()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image10 = WritePng(temp.Path, "image10.png");
            var image2 = WritePng(temp.Path, "image2.png");
            WritePng(temp.Path, "cover.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image10);
            viewModel.ToggleGalleryCommand.Execute(null);

            viewModel.GalleryFilterText = "format:png image2";

            PumpUntil(() => !viewModel.IsGallerySmartFilterIndexing && viewModel.GalleryItems.Count == 1);

            Assert.True(viewModel.HasGalleryFilter);
            Assert.False(viewModel.ShowGalleryFilterEmpty);
            Assert.Equal([image2], viewModel.GalleryItems.Select(item => item.Path));
            Assert.Equal(image2, viewModel.SelectedGalleryItem?.Path);
            Assert.Contains("format:png", viewModel.GalleryFilterSummaryText);
            Assert.Equal("1 of 3 items · Sort: Name · format:png", viewModel.GalleryStatusText);

            viewModel.ClearGalleryFilterCommand.Execute(null);

            Assert.False(viewModel.HasGalleryFilter);
            Assert.Equal(3, viewModel.GalleryItems.Count);
            Assert.Equal("", viewModel.GalleryFilterSummaryText);

            viewModel.ApplyGallerySmartFilterCommand.Execute("format:png");

            PumpUntil(() => !viewModel.IsGallerySmartFilterIndexing);

            Assert.Equal("format:png", viewModel.GalleryFilterText);
            Assert.True(viewModel.HasGalleryFilter);
            Assert.Equal(3, viewModel.GalleryItems.Count);

            viewModel.ApplyGallerySmartFilterCommand.Execute("format:png");

            Assert.Equal("", viewModel.GalleryFilterText);

            viewModel.GalleryFilterText = "missing";

            PumpUntil(() => !viewModel.IsGallerySmartFilterIndexing && viewModel.GalleryItems.Count == 0);

            Assert.Empty(viewModel.GalleryItems);
            Assert.Null(viewModel.SelectedGalleryItem);
            Assert.True(viewModel.ShowGalleryFilterEmpty);
            Assert.Equal("0 of 3 items · Sort: Name", viewModel.GalleryStatusText);
        });
    }

    [Fact]
    public void AnimatedImageWorkbench_LoadsTimelineAndFrameCommands()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = WriteTwoFrameGif(temp.Path, "animated.gif");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(path);

            Assert.True(viewModel.IsAnimated);
            Assert.True(viewModel.IsAnimationPlaying);
            Assert.Equal(2, viewModel.AnimationFrames.Count);
            Assert.Equal(0, viewModel.CurrentAnimationFrameIndex);
            Assert.Equal("Frame 1 of 2", viewModel.SelectedAnimationFrameText);
            Assert.True(viewModel.AnimationFrames[0].IsSelected);

            viewModel.ToggleAnimationPlaybackCommand.Execute(null);
            viewModel.NextAnimationFrameCommand.Execute(null);

            Assert.False(viewModel.IsAnimationPlaying);
            Assert.Equal(1, viewModel.CurrentAnimationFrameIndex);
            Assert.Equal(1.0, viewModel.AnimationScrubberValue);
            Assert.True(viewModel.AnimationFrames[1].IsSelected);
            Assert.Equal("Frame 2 of 2", viewModel.SelectedAnimationFrameText);

            viewModel.PreviousAnimationFrameCommand.Execute(null);
            viewModel.AnimationPlaybackSpeed = 99;

            Assert.Equal(0, viewModel.CurrentAnimationFrameIndex);
            Assert.Equal(4.0, viewModel.AnimationPlaybackSpeed);
            Assert.Equal("4x", viewModel.AnimationPlaybackSpeedText);
        });
    }

    [Fact]
    public void OverlayMode_RequiresImageAndKeepsClickThroughExitSafe()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = WritePng(temp.Path, "trace.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            Assert.False(viewModel.CanUseOverlayMode);
            Assert.False(viewModel.ToggleOverlayModeCommand.CanExecute(null));

            viewModel.OpenFile(path);

            Assert.True(viewModel.CanUseOverlayMode);
            Assert.True(viewModel.ToggleOverlayModeCommand.CanExecute(null));

            viewModel.ToggleOverlayModeCommand.Execute(null);

            Assert.True(viewModel.IsPinnedOverlayMode);
            Assert.True(viewModel.ShowOverlayBanner);
            Assert.Equal("Overlay on", viewModel.OverlayModeText);
            Assert.Equal("Turn off", viewModel.OverlayToggleText);
            Assert.Equal("68%", viewModel.OverlayOpacityText);
            Assert.Contains("Exit overlay", viewModel.OverlayStatusText);

            viewModel.OverlayOpacity = 2;
            Assert.Equal(1.0, viewModel.OverlayOpacity);
            Assert.Equal("100%", viewModel.OverlayOpacityText);

            viewModel.IsOverlayClickThrough = true;
            Assert.True(viewModel.IsOverlayClickThrough);

            viewModel.SetOverlayExitHotKeyAvailable(false);

            Assert.False(viewModel.OverlayExitHotKeyAvailable);
            Assert.False(viewModel.IsOverlayClickThrough);
            Assert.Contains("hotkey", viewModel.OverlayStatusText);
            Assert.Contains("taskbar", viewModel.OverlayExitText);

            viewModel.IsOverlayClickThrough = true;
            Assert.False(viewModel.IsOverlayClickThrough);

            viewModel.SetOverlayExitHotKeyAvailable(true);
            viewModel.IsOverlayClickThrough = true;

            Assert.True(viewModel.IsOverlayClickThrough);
            Assert.Contains(OverlayWindowService.ExitHotKeyText, viewModel.OverlayStatusText);

            viewModel.ExitOverlayModeCommand.Execute(null);

            Assert.False(viewModel.IsPinnedOverlayMode);
            Assert.False(viewModel.IsOverlayClickThrough);
            Assert.False(viewModel.ShowOverlayBanner);
        });
    }

    [Fact]
    public void CompareMode_StartsWithNextAndSupportsOverlayOpacityAndSwap()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(first);

            Assert.True(viewModel.CanUseCompareMode);
            Assert.True(viewModel.CanStartCompareWithNext);
            Assert.True(viewModel.StartCompareCommand.CanExecute(null));

            viewModel.StartCompareCommand.Execute(null);

            Assert.True(viewModel.IsCompareMode);
            Assert.True(viewModel.ShowCompareMode);
            Assert.NotNull(viewModel.CompareImage);
            Assert.Equal(second, viewModel.ComparePath);
            Assert.Equal("2-up", viewModel.CompareLayoutText);
            Assert.False(viewModel.IsCropMode);
            Assert.Contains("a.png vs b.png", viewModel.CompareStatusText);

            viewModel.ToggleCompareOverlayCommand.Execute(null);
            viewModel.CompareOverlayOpacity = 2;
            viewModel.DecreaseCompareOpacityCommand.Execute(null);

            Assert.True(viewModel.IsCompareOverlayMode);
            Assert.Equal(0.95, viewModel.CompareOverlayOpacity, precision: 2);
            Assert.Equal("95%", viewModel.CompareOverlayOpacityText);

            viewModel.SwapCompareCommand.Execute(null);

            Assert.Equal(second, viewModel.CurrentPath);
            Assert.Equal(first, viewModel.ComparePath);
            Assert.True(viewModel.IsCompareMode);
            Assert.True(viewModel.IsCompareOverlayMode);
            Assert.Equal("b.png", viewModel.ComparePrimaryFileName);
            Assert.Equal("a.png", viewModel.CompareSecondaryFileName);

            viewModel.ExitCompareCommand.Execute(null);

            Assert.False(viewModel.IsCompareMode);
            Assert.False(viewModel.ShowCompareMode);
            Assert.Null(viewModel.CompareImage);
            Assert.Null(viewModel.ComparePath);
        });
    }

    [Fact]
    public void CompareSwapCommand_UsesCachedComparePathAvailability()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var navigator = new DirectoryNavigator();
            navigator.OpenExplicitList([first, second]);
            using var viewModel = CreateViewModelWithFastPreview(temp, navigator: navigator);

            viewModel.OpenFile(first);
            viewModel.StartCompareCommand.Execute(null);

            Assert.Equal(second, viewModel.ComparePath);
            Assert.True(viewModel.CanSwapComparePair);

            File.Delete(second);

            Assert.True(viewModel.CanSwapComparePair);

            navigator.OpenExplicitList([first]);

            Assert.False(viewModel.CanSwapComparePair);
        });
    }

    [Fact]
    public void CompareMode_StartCompareWithPairOpensPrimaryAndSecondary()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "keep.png");
            var second = WritePng(temp.Path, "extra.png");
            var third = WritePng(temp.Path, "other.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(third);
            viewModel.StartCompareWithPair(first, second);

            Assert.True(viewModel.IsCompareMode);
            Assert.Equal(first, viewModel.CurrentPath);
            Assert.Equal(second, viewModel.ComparePath);
            Assert.NotNull(viewModel.CompareImage);
            Assert.True(viewModel.SwapCompareCommand.CanExecute(null));
        });
    }

    [Fact]
    public void PasteFromClipboardCommand_SavesImageAndOpensIt()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var source = new FakeClipboardDataSource { Image = CreateBitmap() };
            var clipboardImport = new ClipboardImportService(
                source,
                () => temp.Path,
                () => new DateTimeOffset(2026, 5, 5, 12, 34, 56, 789, TimeSpan.Zero),
                () => Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
            using var viewModel = CreateViewModel(temp, clipboardImport);

            viewModel.PasteFromClipboardCommand.Execute(null);
            PumpUntil(() => !viewModel.IsImageLoading, timeoutSeconds: 15);

            var expected = Path.Combine(temp.Path, "clipboard-20260505-123456789-00112233445566778899aabbccddeeff.png");
            Assert.Equal(expected, viewModel.CurrentPath);
            Assert.True(File.Exists(expected));
            Assert.True(viewModel.HasDisplayImage);
            Assert.False(viewModel.HasSecondaryStatus);
            Assert.Equal("Pasted from clipboard", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void PasteFromClipboardCommand_WhenFileListUnsupported_ShowsPersistentStatus()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var textFile = Path.Combine(temp.Path, "notes.txt");
            File.WriteAllText(textFile, "not an image");
            var source = new FakeClipboardDataSource { Files = [textFile] };
            var clipboardImport = new ClipboardImportService(
                source,
                () => temp.Path,
                () => DateTimeOffset.UtcNow,
                () => Guid.NewGuid());
            using var viewModel = CreateViewModel(temp, clipboardImport);

            viewModel.PasteFromClipboardCommand.Execute(null);

            Assert.True(viewModel.HasSecondaryStatus);
            Assert.Equal("Clipboard file not supported", viewModel.SecondaryStatusTitle);
            Assert.Contains("none are formats Images can open", viewModel.SecondaryStatusDetail);
            Assert.Equal(MainViewModel.SecondaryStatusToneKind.Warning, viewModel.SecondaryStatusTone);
            Assert.Equal("Clipboard file list does not contain a supported image", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void PasteFromClipboardCommand_WhenFileListHasArchiveBook_OpensIt()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteTwoPageSevenZip(temp.Path, "book.cb7");
            var source = new FakeClipboardDataSource { Files = [archive] };
            var clipboardImport = new ClipboardImportService(
                source,
                () => temp.Path,
                () => DateTimeOffset.UtcNow,
                () => Guid.NewGuid());
            using var viewModel = CreateViewModel(temp, clipboardImport);

            viewModel.PasteFromClipboardCommand.Execute(null);
            PumpUntil(() => !viewModel.IsImageLoading, timeoutSeconds: 15);

            Assert.Equal(archive, viewModel.CurrentPath);
            Assert.True(viewModel.IsArchiveBook);
            Assert.True(viewModel.HasDisplayImage);
            Assert.False(viewModel.HasSecondaryStatus);
            Assert.Null(viewModel.ToastMessage);
        });
    }

    [Fact]
    public void ARawWhoseSensorDataIsCutOff_ShowsTheCamerasLargestPreview_NotAnErrorCard()
    {
        var sample = RawSamples.PathOrSkip("canon24");
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            // The M50's full-size JPEG preview ends at byte 2,056,633 and its sensor data starts at
            // 2,714,639 and runs 12 MB, so this copy keeps the preview and loses the photo.
            var cut = Path.Combine(temp.Path, "cut.cr3");
            File.WriteAllBytes(cut, File.ReadAllBytes(sample).AsSpan(0, 3_000_000).ToArray());
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(cut);

            Assert.Equal(cut, viewModel.CurrentPath);
            Assert.False(viewModel.HasLoadError);
            Assert.True(viewModel.HasDisplayImage);
            Assert.Equal(Images.Localization.Strings.MainDecoderCameraPreview, viewModel.DecoderUsed);
            // Larger than the 1620-pixel preview and the 160-pixel thumbnail the file also holds.
            var shown = Assert.IsAssignableFrom<BitmapSource>(viewModel.CurrentImage);
            Assert.True(Math.Max(shown.PixelWidth, shown.PixelHeight) >= ViewDecoder.RawPreviewViewerEdge);
        });
    }

    [Fact]
    public void ANameTypedOverARawsEmbeddedPreview_RenamesTheRaw_AndKeepsItsExtension()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var raw = Path.Combine(temp.Path, "b.cr3");
            var preview = RawEmbeddedPreviewTests.Jpeg(64, 48);
            File.WriteAllBytes(raw, RawEmbeddedPreviewTests.BuildCr3(preview, preview, preview));
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && !viewModel.IsImageLoading, timeoutSeconds: 15);

            // The preview shows at once; the full decode waits until the test is done.
            var fullDecode = new TaskCompletionSource();
            viewModel.DecodeStartingForTests = (path, _) =>
                path.EndsWith(".cr3", StringComparison.OrdinalIgnoreCase) ? fullDecode.Task : Task.CompletedTask;
            viewModel.BeginOpenFile(raw);
            PumpUntil(() => viewModel.CurrentPath == raw, timeoutSeconds: 15);

            viewModel.EditableStem = "x";
            viewModel.FlushPendingRename();

            Assert.True(File.Exists(Path.Combine(temp.Path, "x.cr3")));
            Assert.False(File.Exists(Path.Combine(temp.Path, "x.png")));
            Assert.True(File.Exists(first));
            fullDecode.SetResult();
        });
    }

    [Fact]
    public void AFilmstripClick_ReturnsBeforeTheDecode_AndShowsTheLoadingState()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WriteJpeg(temp.Path, "b.jpg", 2400, 1600);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(first);

            viewModel.OpenPreviewItemCommand.Execute(viewModel.FolderPreviewItems.Single(i => i.Path == second));

            // Back on the UI thread before the photo is read: the old picture is down and the
            // loading state is up.
            Assert.True(viewModel.IsImageLoading);
            PumpUntil(() => !viewModel.IsImageLoading, timeoutSeconds: 15);
            Assert.Equal(second, viewModel.CurrentPath);
            Assert.Equal(2400, viewModel.PixelWidth);
            Assert.False(viewModel.HasLoadError);
        });
    }

    [Fact]
    public void OpenFile_WhenManagedArchiveIsCorrupt_ShowsDecodeRecovery()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = Path.Combine(temp.Path, "book.7z");
            File.WriteAllBytes(archive, [0x37, 0x7A, 0xBC, 0xAF]);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(archive);

            Assert.Equal(archive, viewModel.CurrentPath);
            Assert.False(viewModel.HasDisplayImage);
            Assert.True(viewModel.HasLoadError);
            Assert.Equal("This image couldn't be displayed", viewModel.LoadErrorTitle);
            Assert.Contains("could not be decoded", viewModel.LoadErrorMessage);
            Assert.Contains("It may be encrypted or damaged", viewModel.LoadErrorHelpText);
            Assert.Contains("Extract it and open the pictures instead", viewModel.LoadErrorHelpText);
            Assert.Equal("Could not decode this file", viewModel.ToastMessage);
        });
    }

    // V140-285: removing an Open with program offers Undo on the toast, which puts it back in its place.
    [Fact]
    public void RemoveOpenWithProgram_ToastUndoPutsTheProgramBackInItsPlace()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var settings = CreateSettings(temp);
            ExternalProgramService.Add(settings, Path.Combine(Environment.SystemDirectory, "cmd.exe"));
            ExternalProgramService.Add(settings, Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            using var viewModel = new MainViewModel(settings);
            var before = viewModel.OpenWithPrograms.Select(program => program.Path).ToArray();

            viewModel.RemoveOpenWithProgramCommand.Execute(viewModel.OpenWithPrograms[0]);
            Assert.Single(viewModel.OpenWithPrograms);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);

            Assert.Equal(before, viewModel.OpenWithPrograms.Select(program => program.Path));
        });
    }

    // V140-300: a decoder that refuses to start leaves the picture unopened, and the card says why.
    [Fact]
    public void OpenFile_WhenTheDecoderRefusesToStart_ShowsTheRefusalAndNoPicture()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var picture = Path.Combine(temp.Path, "a.tga");
            using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 16, 16))
                image.Write(picture, ImageMagick.MagickFormat.Tga);
            using var isolation = DecodeHostPool.RequireIsolationForTests();
            using var refusing = DecodeHostTests.EndingHostPool();
            using var chosen = ViewDecoder.UsePool(refusing);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(picture);
            PumpUntil(() => !viewModel.IsImageLoading, timeoutSeconds: 30);

            Assert.False(viewModel.HasDisplayImage);
            Assert.True(viewModel.HasLoadError);
            Assert.Equal(Images.Localization.Strings.MainLoadErrorDecoderRefusedTitle, viewModel.LoadErrorTitle);
            Assert.Equal(Images.Localization.Strings.MainLoadErrorDecoderRefusedMessage, viewModel.LoadErrorMessage);
            Assert.Equal(Images.Localization.Strings.MainToastDecoderRefused, viewModel.ToastMessage);
        });
    }

    // V140-292: the Ghostscript card is picked by the error's type, so a translated message still shows it.
    [Fact]
    public void LoadError_ForAMissingGhostscript_ShowsTheGhostscriptCardInATranslatedUi()
    {
        RunOnSta(() =>
        {
            var previousCulture = Images.Localization.Strings.Culture;
            try
            {
                Images.Localization.Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("qps-ploc");
                using var temp = TestDirectory.Create();
                using var viewModel = new MainViewModel(CreateSettings(temp));
                var error = new GhostscriptRequiredException(".PDF");

                viewModel.SetLoadError(error);

                Assert.StartsWith("[!", error.Message, StringComparison.Ordinal);
                Assert.Equal(Images.Localization.Strings.MainLoadErrorGhostscriptTitle, viewModel.LoadErrorTitle);
                Assert.True(viewModel.LoadErrorShowsCodecDetails);
            }
            finally
            {
                Images.Localization.Strings.Culture = previousCulture;
            }
        });
    }

    [Fact]
    public void OpenRecentFolderCommand_WhenFolderMissing_ShowsRecoveryStatusAndRefreshesList()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var staleFolder = Path.Combine(temp.Path, "stale");
            Directory.CreateDirectory(staleFolder);
            var settings = CreateSettings(temp);
            settings.TouchRecentFolder(staleFolder);
            using var viewModel = new MainViewModel(settings);
            Assert.Contains(staleFolder, viewModel.RecentFolders.Select(entry => entry.Folder));
            Directory.Delete(staleFolder);

            // The folder is looked for on a worker thread now, so the answer arrives a moment later.
            viewModel.OpenRecentFolderCommand.Execute(staleFolder);
            PumpUntil(() => viewModel.HasSecondaryStatus);

            Assert.True(viewModel.HasSecondaryStatus);
            Assert.Equal("Recent folder removed", viewModel.SecondaryStatusTitle);
            Assert.Contains("folder no longer exists", viewModel.SecondaryStatusDetail);
            Assert.Equal(MainViewModel.SecondaryStatusToneKind.Warning, viewModel.SecondaryStatusTone);
            Assert.DoesNotContain(staleFolder, viewModel.RecentFolders.Select(entry => entry.Folder));
            Assert.Equal("Folder no longer exists", viewModel.ToastMessage);
        });
    }

    // V140-213: asking a share that is switched off whether a folder exists can take many seconds.
    // The list has to show without waiting for the answer, and the folder keeps its place, marked.
    [Fact]
    public void RecentFolders_NeverWaitOnAFolderThatDoesNotAnswer_AndKeepItMarked()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
            var first = WritePng(photos, "a.png");
            var share = Directory.CreateDirectory(Path.Combine(temp.Path, "share")).FullName;
            var settings = CreateSettings(temp);
            settings.TouchRecentFolder(share);
            using var answer = new ManualResetEventSlim();
            bool Exists(string folder)
            {
                if (!string.Equals(folder, share, StringComparison.OrdinalIgnoreCase))
                    return Directory.Exists(folder);
                answer.Wait(TimeSpan.FromSeconds(30));
                return false;
            }

            using var viewModel = new MainViewModel(settings, null, null, null, null, null, null, null, null, folderExists: Exists);
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.HasImage, timeoutSeconds: 15);

            // The share still hasn't answered. The picture is open and the folder is listed.
            Assert.False(answer.IsSet);
            Assert.True(viewModel.HasImage);
            Assert.Contains(viewModel.RecentFolders, entry => IsFolder(entry, share) && entry.IsAvailable);

            answer.Set();
            PumpUntil(() => viewModel.RecentFolders.Any(entry => IsFolder(entry, share) && !entry.IsAvailable), timeoutSeconds: 15);

            var marked = Assert.Single(viewModel.RecentFolders, entry => IsFolder(entry, share));
            Assert.False(marked.IsAvailable);
            Assert.Contains("not available right now", marked.Description);
        });

        static bool IsFolder(RecentFolderEntry entry, string folder)
            => string.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenRecentFolderCommand_WhenFolderHasNoImages_ShowsEmptyFolderStatus()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var emptyFolder = Path.Combine(temp.Path, "empty");
            Directory.CreateDirectory(emptyFolder);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenRecentFolderCommand.Execute(emptyFolder);
            PumpUntil(() => viewModel.HasSecondaryStatus);

            Assert.True(viewModel.HasSecondaryStatus);
            Assert.Equal("No supported images in this folder", viewModel.SecondaryStatusTitle);
            Assert.Contains("Choose another folder or paste an image", viewModel.SecondaryStatusDetail);
            Assert.Equal(MainViewModel.SecondaryStatusToneKind.Info, viewModel.SecondaryStatusTone);
            Assert.Equal("No images in empty", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void CopyToFolderCommand_UsesPickerCopiesSidecarAndTracksRecentDestination()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var destination = Path.Combine(temp.Path, "destination");
            Directory.CreateDirectory(destination);
            var image = WritePng(temp.Path, "a.png");
            File.WriteAllText(image + ".xmp", "edit-stack");
            using var viewModel = CreateViewModelWithFastPreview(temp, pickFolder: _ => destination);

            viewModel.OpenFile(image);
            viewModel.CopyToFolderCommand.Execute(null);

            var copied = Path.Combine(destination, "a.png");
            PumpUntil(() => !viewModel.IsOperationBusy && File.Exists(copied));

            Assert.True(File.Exists(image));
            Assert.True(File.Exists(copied));
            Assert.Equal("edit-stack", File.ReadAllText(copied + ".xmp"));
            Assert.Equal([destination], viewModel.RecentTransferFolders);
            Assert.Equal("Copied to destination\\a.png", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void MoveToFolderCommand_WithRecentDestinationMovesCurrentImageAndReloadsTarget()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var destination = Path.Combine(temp.Path, "destination");
            Directory.CreateDirectory(destination);
            var image = WritePng(temp.Path, "a.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);
            viewModel.MoveToFolderCommand.Execute(destination);

            var moved = Path.Combine(destination, "a.png");
            PumpUntil(() => !viewModel.IsOperationBusy && string.Equals(viewModel.CurrentPath, moved, StringComparison.OrdinalIgnoreCase));

            Assert.False(File.Exists(image));
            Assert.True(File.Exists(moved));
            Assert.Equal(moved, viewModel.CurrentPath);
            Assert.Equal([destination], viewModel.RecentTransferFolders);
            Assert.Equal("Moved to destination\\a.png", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void SetAsWallpaperCommand_UsesRequestedLayout()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "a.png");
            WallpaperLayout? capturedLayout = null;
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                setWallpaper: (path, layout, shown) =>
                {
                    Assert.Equal(image, path);
                    Assert.Null(shown);
                    capturedLayout = layout;
                    return Path.Combine(temp.Path, "wallpaper", "current.png");
                });

            viewModel.OpenFile(image);
            viewModel.SetAsWallpaperCommand.Execute("Tile");

            // The copy runs off the UI thread now (V140-223).
            PumpUntil(() => viewModel.ToastMessage == "Set as tile wallpaper: current.png");
            Assert.Equal(WallpaperLayout.Tile, capturedLayout);
        });
    }

    [Fact]
    public void OperationFailureMessages_DoNotExposeExceptionDetails()
    {
        RunOnSta(() =>
        {
            const string sensitiveDetail = "HRESULT 0x80070005 at C:\\private\\photo.png";
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "a.png");
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                setWallpaper: (_, _, _) => throw new InvalidOperationException(sensitiveDetail),
                createEmailDraft: (_, _) => throw new IOException(sensitiveDetail));

            viewModel.OpenFile(image);
            viewModel.SetAsWallpaperCommand.Execute("Fill");

            PumpUntil(() => viewModel.ToastMessage == "Wallpaper could not be changed");
            Assert.DoesNotContain(sensitiveDetail, viewModel.ToastMessage, StringComparison.Ordinal);

            viewModel.SendToEmailCommand.Execute(null);

            Assert.Equal("Email draft failed", viewModel.ToastMessage);
            Assert.Equal("Email draft failed", viewModel.SecondaryStatusTitle);
            Assert.Equal("Open Diagnostics for technical details.", viewModel.SecondaryStatusDetail);
            Assert.DoesNotContain(sensitiveDetail, viewModel.SecondaryStatusDetail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void CopyImageCommands_UseClipboardSeams()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "a.png");
            BitmapSource? copiedImage = null;
            BitmapSource? copiedImageWithPath = null;
            string? copiedPath = null;
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                copyImageToClipboard: bitmap => copiedImage = bitmap,
                copyImageAndPathToClipboard: (bitmap, path) =>
                {
                    copiedImageWithPath = bitmap;
                    copiedPath = path;
                });

            viewModel.OpenFile(image);
            viewModel.CopyImageCommand.Execute(null);
            viewModel.CopyImageAndPathCommand.Execute(null);

            Assert.NotNull(copiedImage);
            Assert.NotNull(copiedImageWithPath);
            Assert.Equal(image, copiedPath);
            Assert.Equal("Copied image and path", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void PrintDefaultCommand_UsesCurrentImageWithoutDialog()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "a.png");
            BitmapSource? printedImage = null;
            string? documentTitle = null;
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                printDefault: (bitmap, title) =>
                {
                    printedImage = bitmap;
                    documentTitle = title;
                });

            viewModel.OpenFile(image);
            viewModel.PrintDefaultCommand.Execute(null);

            Assert.NotNull(printedImage);
            Assert.Equal("a.png", documentTitle);
            Assert.Equal("Sent to default printer", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void SendToEmailCommand_CreatesDraftAndOpensIt()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "a.png");
            var draft = Path.Combine(temp.Path, "draft.eml");
            var requests = new List<(string Path, bool KeepLocation)>();
            string? openedTarget = null;
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                createEmailDraft: (path, keepLocation) =>
                {
                    requests.Add((path, keepLocation));
                    return new EmailDraftResult(draft, "a.png", LocationLeftOut: !keepLocation);
                },
                openShellTarget: path => openedTarget = path);

            viewModel.OpenFile(image);
            viewModel.SendToEmailCommand.Execute(null);

            Assert.Equal((image, false), Assert.Single(requests));
            Assert.Equal(draft, openedTarget);
            Assert.Equal("Email draft opened without the location", viewModel.ToastMessage);
            Assert.Equal("Make with location", viewModel.ToastActionText);

            // The one action remakes the draft with the original attached.
            viewModel.ToastActionCommand.Execute(null);

            Assert.Equal(2, requests.Count);
            Assert.Equal((image, true), requests[1]);
            Assert.Equal("Email draft opened", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void CoordinatesRow_OpensOpenStreetMapOnlyWhenClicked_AndImagesRecordsNoRequest()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteGpsJpeg(temp.Path, "venice.jpg");
            var opened = new List<string>();
            using var viewModel = CreateViewModelWithFastPreview(temp, openShellTarget: opened.Add);

            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);
            var row = Assert.Single(viewModel.PhotoMetadataRows, row => row.HasLocation);
            Assert.Equal(Images.Localization.Strings.MetadataGps, row.Label);
            Assert.Empty(opened);
            Assert.True(viewModel.CopyPhotoLocationCommand.CanExecute(row));
            Assert.All(viewModel.PhotoMetadataRows.Where(other => !other.HasLocation), other =>
            {
                Assert.False(viewModel.OpenPhotoLocationMapCommand.CanExecute(other));
                Assert.False(viewModel.CopyPhotoLocationCommand.CanExecute(other));
            });

            viewModel.OpenPhotoLocationMapCommand.Execute(row);

            Assert.Equal(["https://www.openstreetmap.org/?mlat=27.099722&mlon=-82.454167#map=15/27.099722/-82.454167"], opened);
            Assert.DoesNotContain(NetworkEgressService.Entries.ToList(), entry => entry.Url.Contains("openstreetmap", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void StripLocation_BesideTheCoordinates_RemovesThemAndTheRowGoesAway()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteGpsJpeg(temp.Path, "venice.jpg");
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);
            var row = viewModel.PhotoMetadataRows.Single(row => row.HasLocation);
            Assert.True(viewModel.StripLocationCommand.CanExecute(row));

            viewModel.StripLocationCommand.Execute(row);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            Assert.DoesNotContain(ImageMetadataService.Read(photo).Rows, fact => fact.Label == Images.Localization.Strings.MetadataGps);

            // The picture reloads, and with it the rows.
            PumpUntil(() => !viewModel.IsMetadataLoading && !viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
            Assert.DoesNotContain(viewModel.PhotoMetadataRows, fact => fact.Label == Images.Localization.Strings.MetadataPlace);
        });
    }

    [Fact]
    public void StripLocation_UndoOnTheToast_PutsTheCoordinatesBackByteForByte_AndTheRowReturns()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteGpsJpeg(temp.Path, "venice.jpg");
            var original = File.ReadAllBytes(photo);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);

            viewModel.StripLocationCommand.Execute(viewModel.PhotoMetadataRows.Single(row => row.HasLocation));
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            PumpUntil(() => !viewModel.IsMetadataLoading && !viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
            Assert.NotEqual(original, File.ReadAllBytes(photo));
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastGpsPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(photo));
            PumpUntil(() => !viewModel.IsMetadataLoading && viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
        });
    }

    [Fact]
    public void StripLocation_OfAPngWhoseLocationIsOnlyInItsSidecar_EmptiesTheSidecar_AndUndoBringsItBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WritePng(temp.Path, "venice.png");
            JpegMetadataRewriteTests.Writer(temp.Path).Write(
                photo,
                new Dictionary<MetadataField, string> { [MetadataField.Location] = "27.099722, -82.454167" },
                "Details",
                "setup");
            var sidecar = SidecarCompanionFiles.SidecarPathFor(photo);
            var picture = File.ReadAllBytes(photo);
            var original = File.ReadAllBytes(sidecar);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(photo);

            // The row and its map link, read from the sidecar.
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);
            var row = viewModel.PhotoMetadataRows.Single(row => row.HasLocation);
            Assert.True(viewModel.OpenPhotoLocationMapCommand.CanExecute(row));

            viewModel.StripLocationCommand.Execute(row);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            Assert.False(MetadataWriteService.Read(photo).ContainsKey(MetadataField.Location));
            Assert.Equal(picture, File.ReadAllBytes(photo));
            PumpUntil(() => !viewModel.IsMetadataLoading && !viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
            Assert.Equal(Images.Localization.Strings.MainToastGpsRemovedFromSidecar, viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastGpsPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(sidecar));
            PumpUntil(() => !viewModel.IsMetadataLoading && viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
        });
    }

    [Fact]
    public void StripLocation_OfAJpegWhoseLocationIsOnlyInItsXmp_ShowsTheRow_RemovesIt_AndUndoBringsItBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteXmpLocationJpeg(temp.Path, "venice.jpg");
            var original = File.ReadAllBytes(photo);
            var shown = ImageMetadataService.Read(photo).Rows.Single(fact => fact.Location is not null).Location!;
            Assert.Equal(27.099722, shown.Latitude, 4);
            Assert.Equal(-82.454167, shown.Longitude, 4);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);

            viewModel.StripLocationCommand.Execute(viewModel.PhotoMetadataRows.Single(row => row.HasLocation));
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            Assert.False(MetadataWriteService.Read(photo).ContainsKey(MetadataField.Location));
            PumpUntil(() => !viewModel.IsMetadataLoading && !viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastGpsPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(photo));
            PumpUntil(() => !viewModel.IsMetadataLoading && viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
        });
    }

    [Fact]
    public void StripLocation_OfAJpegWhoseLocationIsOnlyInItsSidecar_EmptiesTheSidecar_AndUndoBringsItBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteJpeg(temp.Path, "venice.jpg", 16, 16);
            var sidecar = photo + ".xmp";
            File.WriteAllBytes(sidecar, JpegMetadataSamples.Xmp(VeniceXmpLocation));
            var picture = File.ReadAllBytes(photo);
            var original = File.ReadAllBytes(sidecar);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(photo);
            PumpUntil(() => viewModel.PhotoMetadataRows.Any(row => row.HasLocation), timeoutSeconds: 10);

            viewModel.StripLocationCommand.Execute(viewModel.PhotoMetadataRows.Single(row => row.HasLocation));
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            Assert.False(MetadataWriteService.Read(photo).ContainsKey(MetadataField.Location));
            Assert.Equal(picture, File.ReadAllBytes(photo));
            PumpUntil(() => !viewModel.IsMetadataLoading && !viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
            Assert.Equal(Images.Localization.Strings.MainToastGpsRemovedFromSidecar, viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastGpsPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(sidecar));
            PumpUntil(() => !viewModel.IsMetadataLoading && viewModel.PhotoMetadataRows.Any(fact => fact.HasLocation), timeoutSeconds: 30);
        });
    }

    [Fact]
    public void DeleteCommand_EvenWithTheOldConfirmSettingOn_SendsAtOnceAndAdvances()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.ConfirmRecycleBinDelete, true);
            var deleted = new List<string>();
            var deleteService = new RecycleBinDeleteService(
                sendToRecycleBin: path =>
                {
                    deleted.Add(path);
                    return null;
                });
            using var viewModel = new MainViewModel(
                settings,
                recycleBinDelete: deleteService);

            viewModel.OpenFile(first);
            viewModel.DeleteCommand.Execute(null);

            Assert.Equal([first], deleted);
            Assert.Equal(second, viewModel.CurrentPath);
            Assert.Equal("1 / 1", viewModel.PositionText);
            Assert.Equal("Sent to Recycle Bin: a.png", viewModel.ToastMessage);
            // Where the shell put it is unknown, so only the Windows Recycle Bin can put it back.
            Assert.False(viewModel.HasToastUndo);
        });
    }

    [Fact]
    public void DeleteCommand_UndoBringsTheFileBackFromTheRecycleBin()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            var bytes = File.ReadAllBytes(first);
            var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
            var recycled = Path.Combine(bin, "$RTEST01.png");
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                recycleBinDelete: new RecycleBinDeleteService(
                    sendToRecycleBin: path =>
                    {
                        File.Move(path, recycled);
                        return recycled;
                    }));

            viewModel.OpenFile(first);
            viewModel.DeleteCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            Assert.False(File.Exists(first));
            Assert.Equal("Sent to Recycle Bin: a.png", viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == "Restored a.png", timeoutSeconds: 15);

            Assert.Equal(bytes, File.ReadAllBytes(first));
            Assert.False(File.Exists(recycled));
            Assert.Equal(first, viewModel.CurrentPath);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteCommand_WithoutARecycleBin_NamesQuarantineAndUndoBringsTheFileBack(bool folderHasAnotherImage)
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var bytes = File.ReadAllBytes(first);
            if (folderHasAnotherImage)
                WritePng(temp.Path, "b.png");
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                recycleBinDelete: new RecycleBinDeleteService(
                    sendToRecycleBin: path => throw new NoRecycleBinException(path)));

            viewModel.OpenFile(first);
            viewModel.DeleteCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            Assert.False(File.Exists(first));
            Assert.Equal("No Recycle Bin here, so a.png went to quarantine", viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == "Restored a.png", timeoutSeconds: 15);

            Assert.Equal(bytes, File.ReadAllBytes(first));
            Assert.Equal(first, viewModel.CurrentPath);
            Assert.False(viewModel.HasToastUndo);
        });
    }

    [Fact]
    public void DeleteCommand_WhenQuarantineFails_SaysTheFileIsStillThere()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                recycleBinDelete: new RecycleBinDeleteService(
                    sendToRecycleBin: path => throw new NoRecycleBinException(path),
                    quarantine: new DuplicateCleanupService(() => null)));

            viewModel.OpenFile(first);
            viewModel.DeleteCommand.Execute(null);

            Assert.True(File.Exists(first));
            Assert.Equal(first, viewModel.CurrentPath);
            Assert.Equal(
                "Could not delete a.png. There is no Recycle Bin here and quarantine failed, so the file is still in place.",
                viewModel.ToastMessage);
            Assert.False(viewModel.HasToastUndo);
        });
    }

    [Fact]
    public void AnOutsideDeleteDuringAnOperation_WaitsAndThenShowsTheNextPicture()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 2", timeoutSeconds: 15);

            // An export or batch is running when another program deletes the open photo.
            viewModel.BeginOperationForTests();
            File.Delete(first);
            PumpUntil(() => viewModel.PositionText == "1 / 1", timeoutSeconds: 15);

            // The name must not move to b.png while a.png's picture is still on screen.
            Assert.Equal(first, viewModel.CurrentPath);
            Assert.False(viewModel.HasImage);

            viewModel.EndOperationForTests();
            PumpUntil(
                () => !viewModel.IsOperationBusy && string.Equals(viewModel.CurrentPath, second, StringComparison.OrdinalIgnoreCase),
                timeoutSeconds: 15);

            Assert.Equal(second, viewModel.CurrentPath);
            Assert.True(viewModel.HasImage);
            Assert.NotNull(viewModel.CurrentImage);
        });
    }

    [Fact]
    public void DeleteCommand_WhenNavigationChangesDuringTheSend_RemovesOriginalPath()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            var settings = CreateSettings(temp);
            MainViewModel? viewModel = null;
            var deleteService = new RecycleBinDeleteService(
                sendToRecycleBin: path =>
                {
                    Assert.Equal(first, path);
                    Assert.True(viewModel!.IsOperationBusy);
                    viewModel.OpenFile(second);
                    File.Delete(path);
                    return null;
                });
            viewModel = new MainViewModel(
                settings,
                recycleBinDelete: deleteService);
            using (viewModel)
            {
                viewModel.OpenFile(first);

                viewModel.DeleteCommand.Execute(null);

                // The mid-send OpenFile(second) navigates asynchronously; wait for it to
                // settle before asserting (matches the MoveToFolder/rename tests). Without this the
                // assertions race the navigation under CPU contention from parallel test decodes.
                PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

                Assert.False(File.Exists(first));
                Assert.True(File.Exists(second));
                Assert.Equal(second, viewModel.CurrentPath);
                Assert.Equal("1 / 1", viewModel.PositionText);
                Assert.Equal("Sent to Recycle Bin: a.png", viewModel.ToastMessage);
            }
        });
    }

    // V140-97: a copy used to take only the file on screen.
    [Fact]
    public void RawJpegPair_CopiesBothFilesAndTheirSidecarUnderANameFreeForBoth()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "destination")).FullName;
            var (jpeg, _) = WriteRawJpegPair(source, "IMG_1");
            File.WriteAllText(Path.Combine(source, "IMG_1.xmp"), "raw-sidecar");
            File.WriteAllText(Path.Combine(destination, "IMG_1.cr2"), "already there");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.PairRawAndJpeg, true);
            using var viewModel = new MainViewModel(settings, null, null, null, null, null, null, null, null, pickFolder: _ => destination);

            viewModel.OpenFile(jpeg);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);
            Assert.True(viewModel.IsRawJpegPair);
            viewModel.CopyToFolderCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && File.Exists(Path.Combine(destination, "IMG_1 (2).jpg")), timeoutSeconds: 15);

            Assert.Equal(
                ["IMG_1 (2).cr2", "IMG_1 (2).jpg", "IMG_1 (2).xmp", "IMG_1.cr2"],
                Directory.GetFiles(destination).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
            Assert.Equal("raw-sidecar", File.ReadAllText(Path.Combine(destination, "IMG_1 (2).xmp")));
            Assert.Equal("already there", File.ReadAllText(Path.Combine(destination, "IMG_1.cr2")));
            Assert.Equal(3, Directory.GetFiles(source).Length);
            Assert.Equal("Copied to destination\\IMG_1 (2).jpg and IMG_1 (2).cr2", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void RawJpegPair_IsOffByDefault_SoBothFilesAreListed()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var (jpeg, _) = WriteRawJpegPair(temp.Path, "IMG_1");
            using var viewModel = new MainViewModel(CreateSettings(temp));

            viewModel.OpenFile(jpeg);

            Assert.False(viewModel.IsRawJpegPair);
            Assert.False(viewModel.SwitchRawJpegPairCommand.CanExecute(null));
            Assert.Equal("2 / 2", viewModel.PositionText);
        });
    }

    [Fact]
    public void RawJpegPair_ShowsTheBadge_SwitchesInPlace_DeletesBothFilesWithTheirSidecarInOneSend_AndOneUndoPutsAllBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var (jpeg, raw) = WriteRawJpegPair(temp.Path, "IMG_1");
            var sidecar = Path.Combine(temp.Path, "IMG_1.xmp");
            File.WriteAllText(sidecar, "raw-sidecar");
            var other = WritePng(temp.Path, "z.png");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.PairRawAndJpeg, true);
            var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
            var sends = new List<IReadOnlyList<string>>();
            using var viewModel = new MainViewModel(
                settings,
                recycleBinDelete: new RecycleBinDeleteService(sendAllToRecycleBin: paths =>
                {
                    sends.Add([.. paths]);
                    return paths.Select(path =>
                    {
                        var recycled = Path.Combine(bin, "$R" + Path.GetFileName(path));
                        File.Move(path, recycled);
                        File.WriteAllText(Path.Combine(bin, "$I" + Path.GetFileName(path)), "shell index");
                        return (string?)recycled;
                    }).ToArray();
                }));

            viewModel.OpenFile(jpeg);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            Assert.True(viewModel.IsRawJpegPair);
            Assert.Equal(raw, viewModel.RawJpegPairCompanionPath);
            Assert.Equal("Show RAW", viewModel.RawJpegPairSwitchText);
            Assert.Equal("1 / 2", viewModel.PositionText);
            Assert.Equal([true, false], viewModel.FolderPreviewItems.Select(item => item.IsRawJpegPair));

            viewModel.SwitchRawJpegPairCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.CurrentPath == raw, timeoutSeconds: 15);

            Assert.Equal(jpeg, viewModel.RawJpegPairCompanionPath);
            Assert.Equal("Show JPEG", viewModel.RawJpegPairSwitchText);
            Assert.Equal("1 / 2", viewModel.PositionText);

            viewModel.DeleteCommand.Execute(null);

            Assert.Equal([raw, jpeg, sidecar], Assert.Single(sends));
            Assert.Equal(other, viewModel.CurrentPath);
            Assert.Equal("Sent to Recycle Bin: IMG_1.cr2 and IMG_1.jpg", viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == raw && !viewModel.IsOperationBusy, timeoutSeconds: 15);

            Assert.Equal("Restored IMG_1.cr2 and IMG_1.jpg", viewModel.ToastMessage);

            Assert.True(File.Exists(raw));
            Assert.True(File.Exists(jpeg));
            Assert.Equal("raw-sidecar", File.ReadAllText(sidecar));
            Assert.Empty(Directory.EnumerateFiles(bin));
            Assert.Equal(raw, viewModel.CurrentPath);
            Assert.Equal(jpeg, viewModel.RawJpegPairCompanionPath);
        });
    }

    // V140-283: a RAW beside a HEIF pairs like a RAW beside a JPEG, and says RAW+HEIF.
    [Fact]
    public void RawHeifPair_ShowsARawHeifBadge_RenamesBothFiles_SwitchesInPlace_AndDeletesBoth()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var hif = Path.Combine(temp.Path, "IMG_1.HIF");
            File.WriteAllText(hif, "heif");
            File.WriteAllText(Path.Combine(temp.Path, "IMG_1.CR3"), "raw");
            WritePng(temp.Path, "z.png");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.PairRawAndJpeg, true);
            var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
            var sends = new List<IReadOnlyList<string>>();
            using var viewModel = new MainViewModel(
                settings,
                recycleBinDelete: new RecycleBinDeleteService(sendAllToRecycleBin: paths =>
                {
                    sends.Add([.. paths]);
                    return paths.Select(path =>
                    {
                        var recycled = Path.Combine(bin, "$R" + Path.GetFileName(path));
                        File.Move(path, recycled);
                        return (string?)recycled;
                    }).ToArray();
                }));

            viewModel.OpenFile(hif);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            Assert.True(viewModel.IsRawJpegPair);
            Assert.Equal("RAW+HEIF", viewModel.RawJpegPairBadgeText);
            Assert.Equal("Show RAW", viewModel.RawJpegPairSwitchText);
            Assert.Equal("1 / 2", viewModel.PositionText);
            var tile = viewModel.FolderPreviewItems[0];
            Assert.True(tile.IsRawJpegPair);
            Assert.Equal("RAW+HEIF", tile.PairBadgeText);
            Assert.Equal("IMG_1.HIF, RAW+HEIF, 1 of 2", tile.AccessibleName);

            viewModel.EditableStem = "Beach";
            viewModel.FlushPendingRename();

            var renamedHif = Path.Combine(temp.Path, "Beach.HIF");
            var renamedRaw = Path.Combine(temp.Path, "Beach.CR3");
            Assert.Equal(renamedHif, viewModel.CurrentPath);
            Assert.True(File.Exists(renamedRaw));
            Assert.Equal(renamedRaw, viewModel.RawJpegPairCompanionPath);

            viewModel.SwitchRawJpegPairCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.CurrentPath == renamedRaw, timeoutSeconds: 15);

            Assert.Equal("Show HEIF", viewModel.RawJpegPairSwitchText);
            Assert.Equal("RAW+HEIF", viewModel.RawJpegPairBadgeText);

            viewModel.DeleteCommand.Execute(null);

            Assert.Equal([renamedRaw, renamedHif], Assert.Single(sends));
            Assert.False(File.Exists(renamedRaw));
            Assert.False(File.Exists(renamedHif));
        });
    }

    [Fact]
    public void RawJpegPair_RenamingIt_RenamesBothFiles_AndOneUndoRevertsBoth()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var (jpeg, raw) = WriteRawJpegPair(temp.Path, "IMG_1");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.PairRawAndJpeg, true);
            using var viewModel = new MainViewModel(settings);
            viewModel.OpenFile(jpeg);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            viewModel.EditableStem = "Beach";
            viewModel.FlushPendingRename();

            var renamedRaw = Path.Combine(temp.Path, "Beach.cr2");
            Assert.Equal(Path.Combine(temp.Path, "Beach.jpg"), viewModel.CurrentPath);
            Assert.True(File.Exists(renamedRaw));
            Assert.False(File.Exists(raw));
            Assert.Equal(renamedRaw, viewModel.RawJpegPairCompanionPath);
            Assert.Equal("Renamed → Beach.jpg and Beach.cr2", viewModel.ToastMessage);

            viewModel.UndoRenameCommand.Execute(Assert.Single(viewModel.RecentRenames));

            Assert.Equal(jpeg, viewModel.CurrentPath);
            Assert.True(File.Exists(raw));
            Assert.Equal(raw, viewModel.RawJpegPairCompanionPath);
            Assert.Empty(viewModel.RecentRenames);
            Assert.Equal("Reverted to IMG_1.jpg and IMG_1.cr2", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void RawJpegPair_MovingIt_MovesBothFiles_AndTheToastUndoPutsBothBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "destination")).FullName;
            var (jpeg, raw) = WriteRawJpegPair(temp.Path, "IMG_1");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.PairRawAndJpeg, true);
            using var viewModel = new MainViewModel(settings);
            viewModel.OpenFile(jpeg);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 15);

            viewModel.MoveToFolderCommand.Execute(destination);
            var moved = Path.Combine(destination, "IMG_1.jpg");
            PumpUntil(
                () => !viewModel.IsOperationBusy && string.Equals(viewModel.CurrentPath, moved, StringComparison.OrdinalIgnoreCase),
                timeoutSeconds: 15);

            Assert.False(File.Exists(jpeg));
            Assert.False(File.Exists(raw));
            Assert.True(File.Exists(Path.Combine(destination, "IMG_1.cr2")));
            Assert.True(viewModel.IsRawJpegPair);
            Assert.Equal("Moved to destination\\IMG_1.jpg", viewModel.ToastMessage);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == "Moved IMG_1.jpg and IMG_1.cr2 back", timeoutSeconds: 15);

            Assert.True(File.Exists(jpeg));
            Assert.True(File.Exists(raw));
            Assert.Empty(Directory.GetFiles(destination));
            Assert.Equal(jpeg, viewModel.CurrentPath);
        });
    }

    [Fact]
    public void FlushPendingRename_WhenExtensionUnsupported_DoesNotMoveSource()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var source = WritePng(temp.Path, "photo.png");
            var unsupportedTarget = Path.Combine(temp.Path, "photo.txt");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(source);
            viewModel.IsExtensionUnlocked = true;
            viewModel.Extension = ".txt";
            viewModel.FlushPendingRename();

            Assert.Equal(source, viewModel.CurrentPath);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(unsupportedTarget));
            Assert.Equal(MainViewModel.RenameStatusKind.Error, viewModel.RenameStatus);
            Assert.Equal("Rename failed", viewModel.ToastMessage);
            Assert.Equal("Choose a supported Images extension", viewModel.RenamePreview);
        });
    }

    [Fact]
    public void Rename_CanBeUndoneFromItsToast()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var source = WritePng(temp.Path, "photo.png");
            var target = Path.Combine(temp.Path, "renamed.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(source);
            viewModel.EditableStem = "renamed";
            viewModel.FlushPendingRename();
            Assert.Equal(target, viewModel.CurrentPath);
            Assert.True(viewModel.HasToastUndo);

            viewModel.ToastUndoCommand.Execute(null);

            Assert.Equal(source, viewModel.CurrentPath);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(target));
            Assert.Equal("photo", viewModel.EditableStem);
        });
    }

    [Fact]
    public void EditableStemChange_CommitsRenameAfterDebounce()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var source = WritePng(temp.Path, "photo.png");
            var target = Path.Combine(temp.Path, "renamed.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(source);
            viewModel.EditableStem = "renamed";

            Assert.Equal(MainViewModel.RenameStatusKind.Pending, viewModel.RenameStatus);
            Assert.Equal("→ renamed.png", viewModel.RenamePreview);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(target));

            PumpUntil(() => string.Equals(viewModel.CurrentPath, target, StringComparison.OrdinalIgnoreCase));

            Assert.False(File.Exists(source));
            Assert.True(File.Exists(target));
            Assert.Equal(MainViewModel.RenameStatusKind.Saved, viewModel.RenameStatus);
            Assert.Equal("", viewModel.RenamePreview);
            Assert.Equal("renamed.png", viewModel.CurrentFileName);
        });
    }

    [Fact]
    public void ImageCommands_AreDisabledUntilImageIsLoaded()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            Assert.False(viewModel.DeleteCommand.CanExecute(null));
            Assert.False(viewModel.ReloadCommand.CanExecute(null));
            Assert.False(viewModel.RefreshCommand.CanExecute(null));
            Assert.False(viewModel.ExtractTextCommand.CanExecute(null));
            Assert.False(viewModel.SaveAsCopyCommand.CanExecute(null));
            Assert.False(viewModel.ToggleMetadataHudCommand.CanExecute(null));

            viewModel.OpenFile(image);

            Assert.True(viewModel.HasImage);
            Assert.True(viewModel.HasDisplayImage);
            Assert.True(viewModel.DeleteCommand.CanExecute(null));
            Assert.True(viewModel.ReloadCommand.CanExecute(null));
            Assert.True(viewModel.RefreshCommand.CanExecute(null));
            Assert.True(viewModel.ExtractTextCommand.CanExecute(null));
            Assert.True(viewModel.SaveAsCopyCommand.CanExecute(null));
            Assert.True(viewModel.ToggleMetadataHudCommand.CanExecute(null));

            File.Delete(image);

            Assert.True(viewModel.HasImage);
            viewModel.RefreshCommand.Execute(null);

            Assert.False(viewModel.HasImage);
            Assert.False(viewModel.RefreshCommand.CanExecute(null));
            Assert.False(viewModel.ReloadCommand.CanExecute(null));
        });
    }

    [Fact]
    public void SelectionMode_CapturesCopyablePixelsAndCancelsCleanly()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            Assert.False(viewModel.ToggleSelectionModeCommand.CanExecute(null));

            viewModel.OpenFile(image);

            Assert.True(viewModel.ToggleSelectionModeCommand.CanExecute(null));
            Assert.True(viewModel.IsCropMode);

            viewModel.ToggleSelectionModeCommand.Execute(null);

            Assert.True(viewModel.IsSelectionMode);
            Assert.False(viewModel.IsCropMode);
            Assert.True(viewModel.IsCanvasSelectionMode);
            Assert.Contains("Selection mode is ready", viewModel.SelectionStatusText);

            viewModel.UpdateCanvasSelection(new PixelCoordinate(0, 0), new PixelCoordinate(1, 1));

            Assert.True(viewModel.HasCanvasSelection);
            Assert.True(viewModel.CanCopySelection);
            Assert.True(viewModel.CopySelectionCommand.CanExecute(null));
            Assert.Equal(new PixelSelection(0, 0, 2, 2), viewModel.CanvasSelection);
            Assert.Equal("2 x 2 px at 0, 0", viewModel.CanvasSelectionText);

            viewModel.CancelSelectionCommand.Execute(null);

            Assert.False(viewModel.IsSelectionMode);
            Assert.False(viewModel.HasCanvasSelection);
            Assert.False(viewModel.CanCopySelection);
            Assert.Equal("No selection", viewModel.CanvasSelectionText);
        });
    }

    [Fact]
    public void CropMode_StartsAutomaticallyAndOverwritesSourceFile()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            Assert.False(viewModel.ToggleCropModeCommand.CanExecute(null));

            viewModel.OpenFile(image);

            Assert.True(viewModel.ToggleCropModeCommand.CanExecute(null));
            Assert.True(viewModel.IsCropMode);
            Assert.True(viewModel.IsCanvasSelectionMode);
            Assert.Equal("Free", viewModel.CropAspectText);
            Assert.Contains("Freehand crop is ready", viewModel.CropStatusText);

            viewModel.UpdateCropSelection(new PixelSelection(0, 0, 1, 2));

            Assert.True(viewModel.HasCropSelection);
            Assert.Equal("1 x 2 px at 0, 0", viewModel.CropSelectionText);
            Assert.True(viewModel.ApplyCropCommand.CanExecute(null));

            viewModel.ApplyCropCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);

            Assert.False(viewModel.IsCropMode);
            Assert.False(viewModel.HasCropSelection);
            Assert.Null(viewModel.CropSelection);
            Assert.Equal("Crop applied to file", viewModel.ToastMessage);
            Assert.Equal(1, viewModel.PixelWidth);
            Assert.Equal(2, viewModel.PixelHeight);
            var displayed = Assert.IsAssignableFrom<BitmapSource>(viewModel.CurrentImage);
            Assert.Equal(1, displayed.PixelWidth);
            Assert.Equal(2, displayed.PixelHeight);
            Assert.DoesNotContain("edit preview", viewModel.DecoderUsed);
            Assert.Equal((1, 2), ReadImageSize(image));

            var snapshot = new NonDestructiveEditService().LoadSnapshot(image);
            Assert.Empty(snapshot.Operations);
        });
    }

    [Fact]
    public void Straighten_SnapsNearLevel_ResetsToZero_AndApplyWritesTheStraightenedFrame()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteJpeg(temp.Path, "horizon.jpg", 400, 300);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(image);
            Assert.True(viewModel.IsCropMode);

            viewModel.StraightenDegrees = 0.15;
            Assert.Equal(0, viewModel.StraightenDegrees);
            viewModel.StraightenDegrees = 2.5;
            Assert.Equal(2.5, viewModel.CropStraightenPreview);
            Assert.True(viewModel.IsStraightenGridVisible);
            viewModel.ResetStraightenCommand.Execute(null);
            Assert.Equal(0, viewModel.StraightenDegrees);
            Assert.False(viewModel.ApplyCropCommand.CanExecute(null));

            // Straightened with no crop drawn, Apply keeps the whole straightened frame.
            viewModel.StraightenDegrees = 2.5;
            Assert.True(viewModel.ApplyCropCommand.CanExecute(null));
            viewModel.ApplyCropCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);

            Assert.Equal(StraightenGeometry.KeptSize(400, 300, 2.5), ReadImageSize(image));
            Assert.False(viewModel.IsCropMode);
            Assert.Equal(0, viewModel.StraightenDegrees);
        });
    }

    // V140-263: next and previous used to be dropped while a picture decoded, so presses during a
    // slow RAW or PSD load were lost. Each press now moves on and cancels the decode it replaces.
    [Fact]
    public void NextTwiceDuringASlowDecode_LandsTwoPicturesLater_AndCancelsTheReplacedDecode()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            WritePng(temp.Path, "c.png");
            var fourth = WritePng(temp.Path, "d.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 4", timeoutSeconds: 15);

            // b.png's decode never finishes by itself.
            var slow = new TaskCompletionSource();
            var slowDecode = CancellationToken.None;
            viewModel.DecodeStartingForTests = (path, superseded) =>
            {
                if (!path.EndsWith("b.png", StringComparison.OrdinalIgnoreCase))
                    return Task.CompletedTask;
                slowDecode = superseded;
                return slow.Task;
            };

            viewModel.NextCommand.Execute(null);
            PumpUntil(() => slowDecode.CanBeCanceled, timeoutSeconds: 15);
            Assert.True(viewModel.IsOperationBusy);
            Assert.True(viewModel.NextCommand.CanExecute(null));

            viewModel.NextCommand.Execute(null);
            viewModel.NextCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.CurrentPath == fourth, timeoutSeconds: 15);

            Assert.True(slowDecode.IsCancellationRequested);
            Assert.Equal("4 / 4", viewModel.PositionText);
            Assert.NotNull(viewModel.CurrentImage);
            slow.SetResult();
        });
    }

    [Fact]
    public void NextPressedAgainBeforeAnEncryptedArchiveFails_AsksForNoPassword()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var page = WritePng(Directory.CreateDirectory(Path.Combine(temp.Path, "pages")).FullName, "page.png");
            var archive = Path.Combine(temp.Path, "b.cbz");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                zip.CreateEntryFromFile(page, "page.png", CompressionLevel.NoCompression);
            MarkEveryZipEntryEncrypted(archive);
            var third = WritePng(temp.Path, "c.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            var prompts = 0;
            viewModel.RequestArchivePassword = _ =>
            {
                prompts++;
                return "secret";
            };
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 3", timeoutSeconds: 15);

            // Next is pressed again once the archive's decode has started and before it fails.
            var archiveDecodeStarted = false;
            viewModel.DecodeStartingForTests = (path, _) =>
            {
                if (path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase) && !archiveDecodeStarted)
                {
                    archiveDecodeStarted = true;
                    Dispatcher.CurrentDispatcher.BeginInvoke(() => viewModel.NextCommand.Execute(null));
                }
                return Task.CompletedTask;
            };
            viewModel.NextCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == third && !viewModel.IsImageLoading, timeoutSeconds: 15);
            // The archive's own failure lands a moment later.
            PumpFor(TimeSpan.FromSeconds(1));

            Assert.True(archiveDecodeStarted);
            Assert.Equal(0, prompts);
        });
    }

    // Sets the "encrypted" bit in every local and central header, so a reader asks for a password.
    private static void MarkEveryZipEntryEncrypted(string path)
    {
        var bytes = File.ReadAllBytes(path);
        for (var at = 0; at + 4 <= bytes.Length; at++)
        {
            var signature = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
            if (signature == 0x04034B50)
                bytes[at + 6] |= 1;
            else if (signature == 0x02014B50)
                bytes[at + 8] |= 1;
        }

        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public void ARunningWriteOrBatch_StillBlocksNextAndPrevious()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 2", timeoutSeconds: 15);

            viewModel.BeginOperationForTests();
            try
            {
                Assert.False(viewModel.NextCommand.CanExecute(null));
                Assert.False(viewModel.PrevCommand.CanExecute(null));
                viewModel.NextCommand.Execute(null);

                Assert.Equal("1 / 2", viewModel.PositionText);
                Assert.Equal(first, viewModel.CurrentPath);
            }
            finally
            {
                viewModel.EndOperationForTests();
            }
        });
    }

    // V140-305: page turns were dropped while a page decoded. Each turn now moves on and cancels
    // the decode it replaces, as next and previous do since V140-263.
    [Fact]
    public void NextPageTwiceDuringASlowPageDecode_LandsTwoPagesLater_AndCancelsTheReplacedDecode()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var book = WriteCbz(temp.Path, "book.cbz", "page1.png", "page2.png", "page3.png", "page4.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(book);
            Assert.Equal("Page 1 / 4", viewModel.PagePositionText);

            // Page 2's decode never finishes by itself; the decodes after it run as usual.
            var slow = new TaskCompletionSource();
            var slowStarted = false;
            var slowDecode = CancellationToken.None;
            viewModel.DecodeStartingForTests = (_, superseded) =>
            {
                if (slowStarted)
                    return Task.CompletedTask;
                slowStarted = true;
                slowDecode = superseded;
                return slow.Task;
            };

            viewModel.NextPageCommand.Execute(null);
            PumpUntil(() => slowStarted, timeoutSeconds: 15);
            Assert.True(viewModel.IsOperationBusy);
            Assert.True(viewModel.NextPageCommand.CanExecute(null));
            Assert.True(viewModel.RightBookPageTurnCommand.CanExecute(null));

            viewModel.NextPageCommand.Execute(null);
            viewModel.NextPageCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PageIndex == 3, timeoutSeconds: 15);

            Assert.True(slowDecode.IsCancellationRequested);
            Assert.Equal("Page 4 / 4", viewModel.PagePositionText);
            Assert.NotNull(viewModel.CurrentImage);
            slow.SetResult();
        });
    }

    [Fact]
    public void ARunningWriteOrBatch_StillBlocksPageTurns()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var book = WriteCbz(temp.Path, "book.cbz", "page1.png", "page2.png", "page3.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(book);
            Assert.Equal("Page 1 / 3", viewModel.PagePositionText);

            viewModel.BeginOperationForTests();
            try
            {
                Assert.False(viewModel.NextPageCommand.CanExecute(null));
                Assert.False(viewModel.LastPageCommand.CanExecute(null));
                Assert.False(viewModel.RightBookPageTurnCommand.CanExecute(null));
                viewModel.NextPageCommand.Execute(null);
                viewModel.LastPageCommand.Execute(null);

                Assert.Equal("Page 1 / 3", viewModel.PagePositionText);
            }
            finally
            {
                viewModel.EndOperationForTests();
            }
        });
    }

    // V140-306: a slideshow step moved the navigator and then skipped the load when the app was
    // busy, so the picture on screen no longer matched the position. During a slow decode the step
    // now replaces that load, as next does.
    [Fact]
    public void ASlideshowStepDuringASlowDecode_ShowsThePictureItMovedTo()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            var third = WritePng(temp.Path, "c.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 3", timeoutSeconds: 15);

            // b.png's decode never finishes by itself.
            var slow = new TaskCompletionSource();
            var slowDecode = CancellationToken.None;
            viewModel.DecodeStartingForTests = (path, superseded) =>
            {
                if (!path.EndsWith("b.png", StringComparison.OrdinalIgnoreCase))
                    return Task.CompletedTask;
                slowDecode = superseded;
                return slow.Task;
            };

            viewModel.NextCommand.Execute(null);
            PumpUntil(() => slowDecode.CanBeCanceled, timeoutSeconds: 15);

            var step = viewModel.StepSlideshowForTests(SlideshowStep.Next);
            PumpUntil(() => step.IsCompleted && !viewModel.IsOperationBusy && viewModel.CurrentPath == third, timeoutSeconds: 15);

            Assert.True(step.Result);
            Assert.True(slowDecode.IsCancellationRequested);
            Assert.Equal("3 / 3", viewModel.PositionText);
            Assert.NotNull(viewModel.CurrentImage);
            slow.SetResult();
        });
    }

    [Fact]
    public void ASlideshowStepDuringAWrite_LeavesThePositionAlone()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            using var viewModel = new MainViewModel(CreateSettings(temp));
            viewModel.OpenFile(first);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.PositionText == "1 / 2", timeoutSeconds: 15);

            viewModel.BeginOperationForTests();
            try
            {
                var step = viewModel.StepSlideshowForTests(SlideshowStep.Next);

                Assert.True(step.IsCompleted);
                Assert.True(step.Result);
                Assert.Equal("1 / 2", viewModel.PositionText);
                Assert.Equal(first, viewModel.CurrentPath);
            }
            finally
            {
                viewModel.EndOperationForTests();
            }
        });
    }

    [Fact]
    public void CropMode_StartsAutomaticallyAfterBusyWrappedNavigation()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(first);
            Assert.True(viewModel.IsCropMode);
            viewModel.ToggleCropModeCommand.Execute(null);
            Assert.False(viewModel.IsCropMode);

            viewModel.NextCommand.Execute(null);

            Assert.True(viewModel.IsOperationBusy);
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(second, viewModel.CurrentPath);
            Assert.True(viewModel.IsCropMode);
            Assert.Equal("Free", viewModel.CropAspectText);
            Assert.Contains("Freehand crop is ready", viewModel.CropStatusText);
        });
    }

    [Fact]
    public void OpenFile_WhenTheSavedEditsAskTooMuch_ShowsThePictureUneditedAndSaysWhy()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            var editStack = new NonDestructiveEditService();
            Assert.True(editStack.AppendOperation(
                image,
                "resize",
                new Dictionary<string, string> { ["width"] = "100000", ["height"] = "100000", ["ignoreAspectRatio"] = "true" },
                "Crafted resize").Success);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.Equal(image, viewModel.CurrentPath);
            Assert.NotNull(viewModel.CurrentImage);
            Assert.DoesNotContain("edit preview", viewModel.DecoderUsed);
            Assert.Equal(ReadImageSize(image), (viewModel.PixelWidth, viewModel.PixelHeight));
            Assert.Contains(100000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), viewModel.ToastMessage, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void CropMode_BakesExistingCropPreviewIntoSourceAndClearsEditStack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            var editStack = new NonDestructiveEditService();
            var seedResult = editStack.AppendOperation(
                image,
                "crop",
                CropSelectionService.ToEditParameters(new PixelSelection(0, 0, 1, 2)),
                "Seed crop");
            Assert.True(seedResult.Success);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.Equal(1, viewModel.PixelWidth);
            Assert.Equal(2, viewModel.PixelHeight);
            Assert.Contains("edit preview", viewModel.DecoderUsed);

            viewModel.UpdateCropSelection(new PixelSelection(0, 0, 1, 1));
            viewModel.ApplyCropCommand.Execute(null);
            // Crop-bake completes asynchronously (Magick decode + atomic file write); wait for the
            // terminal state instead of a single dispatcher pump, with a generous deadline so a busy
            // machine cannot starve the I/O-bound continuation into a false timeout.
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);

            Assert.Equal("Crop applied to file", viewModel.ToastMessage);
            Assert.Equal(1, viewModel.PixelWidth);
            Assert.Equal(1, viewModel.PixelHeight);
            Assert.DoesNotContain("edit preview", viewModel.DecoderUsed);
            Assert.Equal((1, 1), ReadImageSize(image));
            Assert.Empty(editStack.LoadSnapshot(image).Operations);
        });
    }

    [Fact]
    public void CropMode_DoesNotStartForLayeredDesignFormats()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "design.psd");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.True(viewModel.HasDisplayImage);
            Assert.False(viewModel.CurrentFormatSupportsCrop);
            Assert.False(viewModel.ToggleCropModeCommand.CanExecute(null));
            Assert.False(viewModel.ApplyCropCommand.CanExecute(null));
            Assert.False(viewModel.IsCropMode);
            Assert.Contains("flat raster image files", viewModel.CropStatusText);
        });
    }

    [Fact]
    public void ApplyRotation_ToAJpegThatNeedsTrimming_ReencodesAtOnceAndUndoPutsTheOriginalBack()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteJpeg(temp.Path, "photo.jpg", 40, 20);
            var original = File.ReadAllBytes(image);
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                jpegTranRuntime: FakeJpegTran(temp),
                jpegTranProcessRunner: (_, _, _) => throw new InvalidOperationException("Re-encoding should not run jpegtran."));

            RotateAndApply(viewModel, image);

            Assert.Equal(Images.Localization.Strings.MainToastRotationReencoded, viewModel.ToastMessage);
            Assert.Equal((20, 40), ReadImageSize(image));
            Assert.True(viewModel.HasToastUndo);
            Assert.True(viewModel.HasToastAction);
            Assert.Equal(Images.Localization.Strings.MainToastTrimInstead, viewModel.ToastActionText);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastOriginalPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(image));
            Assert.False(viewModel.HasToastAction);
        });
    }

    [Fact]
    public void ApplyRotation_TrimInstead_WritesItLosslesslyRemembersTheChoiceAndCanBeUndone()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteJpeg(temp.Path, "photo.jpg", 40, 20);
            var original = File.ReadAllBytes(image);
            var jpegTranRuns = 0;
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                jpegTranRuntime: FakeJpegTran(temp),
                jpegTranProcessRunner: (_, arguments, _) =>
                {
                    jpegTranRuns++;
                    Assert.Contains("-trim", arguments);
                    // The 40 x 20 picture keeps 40 x 16 whole blocks (8 or 16 pixel ones), turned to 16 x 40.
                    WriteJpegFile(arguments[arguments.ToList().IndexOf("-outfile") + 1], 16, 40);
                    return new JpegTranProcessResult(0, "", "");
                });

            RotateAndApply(viewModel, image);
            viewModel.ToastActionCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.ToastMessage is not null, timeoutSeconds: 30);
            Assert.Equal(Images.Localization.Strings.MainToastRotationTrimmed, viewModel.ToastMessage);

            Assert.Equal(1, jpegTranRuns);
            Assert.Equal((16, 40), ReadImageSize(image));
            Assert.True(CreateSettings(temp).GetBool(Keys.LosslessJpegTrimPreferred, false));
            Assert.Equal(Images.Localization.Strings.MainToastReencodeInstead, viewModel.ToastActionText);

            viewModel.ToastUndoCommand.Execute(null);
            PumpUntil(() => viewModel.ToastMessage == Images.Localization.Strings.MainToastOriginalPutBack, timeoutSeconds: 15);

            Assert.Equal(original, File.ReadAllBytes(image));
        });
    }

    [Fact]
    public void ApplyRotation_WhenTheOtherWayFails_LeavesTheOriginalInPlace()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteJpeg(temp.Path, "photo.jpg", 40, 20);
            var original = File.ReadAllBytes(image);
            using var viewModel = CreateViewModelWithFastPreview(
                temp,
                jpegTranRuntime: FakeJpegTran(temp),
                jpegTranProcessRunner: (_, _, _) => new JpegTranProcessResult(1, "", "broken"));

            RotateAndApply(viewModel, image);
            viewModel.ToastActionCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.ToastMessage is not null, timeoutSeconds: 30);
            Assert.Equal(Images.Localization.Strings.MainToastOtherWayFailed, viewModel.ToastMessage);

            Assert.Equal(original, File.ReadAllBytes(image));
            Assert.False(CreateSettings(temp).GetBool(Keys.LosslessJpegTrimPreferred, false));
        });
    }

    private static void RotateAndApply(MainViewModel viewModel, string image)
    {
        viewModel.OpenFile(image);
        PumpUntil(() => !viewModel.IsOperationBusy && viewModel.CurrentImage is not null, timeoutSeconds: 15);
        viewModel.RotateCwCommand.Execute(null);
        Assert.True(viewModel.CanApplyRotationToFile);
        viewModel.ApplyRotationToFileCommand.Execute(null);
        PumpUntil(() => !viewModel.IsOperationBusy && viewModel.HasToastAction, timeoutSeconds: 30);
    }

    private static JpegTranRuntimeStatus FakeJpegTran(TestDirectory temp)
        => new(true, Path.Combine(temp.Path, "jpegtran.exe"), "test", "test", null, "test jpegtran");

    [Fact]
    public void AnimatedGif_CanBeTurnedAndCleanedWithoutLosingFrames()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = MultiFrameSamples.Write(temp.Path, "a.gif");
            var timeline = MultiFrameSamples.ReadTimeline(path);
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(path);
            Assert.True(viewModel.CanUseCrop);
            Assert.Null(viewModel.InPlaceEditBlockedText);

            viewModel.StripLocationCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);
            Assert.False(MultiFrameSamples.HasLocation(path));
            Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));

            viewModel.RotateCwCommand.Execute(null);
            Assert.True(viewModel.CanApplyRotationToFile);
            viewModel.ApplyRotationToFileCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);

            Assert.Equal(timeline, MultiFrameSamples.ReadTimeline(path));
            Assert.Equal((40, 60), (viewModel.PixelWidth, viewModel.PixelHeight));
        });
    }

    [Fact]
    public void MultiPageTiff_CanBeTurnedButNotCropped()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = MultiFrameSamples.Write(temp.Path, "scan.tif");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(path);

            Assert.False(viewModel.CanUseCrop);
            Assert.False(viewModel.IsCropMode);
            Assert.Equal(Images.Localization.Strings.InPlaceEditPages, viewModel.CropStatusText);
            Assert.Equal(Images.Localization.Strings.InPlaceEditPages, viewModel.CropModeHelpText);
            Assert.True(viewModel.StripLocationCommand.CanExecute(null));
            viewModel.RotateCwCommand.Execute(null);
            Assert.True(viewModel.CanApplyRotationToFile);

            // Renaming doesn't load the file again, so the rule has to carry over.
            viewModel.EditableStem = "renamed";
            viewModel.FlushPendingRename();
            Assert.EndsWith("renamed.tif", viewModel.CurrentPath);
            Assert.False(viewModel.CanUseCrop);

            viewModel.OpenFile(WritePng(temp.Path, "photo.png"));
            Assert.True(viewModel.CanUseCrop);
            Assert.Null(viewModel.CropBlockedText);
        });
    }

    [Fact]
    public void ApplyRotationToFile_CanBeCanceledBeforeTheSwap()
    {
        // V140-21: the save runs on a worker thread, and the status chip's Cancel stops it before the file changes.
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = WritePng(temp.Path, "photo.png");
            var before = File.ReadAllBytes(path);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(path);
            viewModel.RotateCwCommand.Execute(null);

            viewModel.ApplyRotationToFileCommand.Execute(null);
            Assert.True(viewModel.CanCancelWriteback);
            viewModel.CancelWritebackCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy, timeoutSeconds: 30);

            Assert.False(viewModel.CanCancelWriteback);
            Assert.Equal(Images.Localization.Strings.MainToastRotationCanceled, viewModel.ToastMessage);
            Assert.Equal(before, File.ReadAllBytes(path));
        });
    }

    [Fact]
    public void FileThatAnEditWouldFlatten_OffersNoEditsInPlace()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = MultiFrameSamples.WriteAnimatedPng(temp.Path, "moving.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(path);
            viewModel.RotateCwCommand.Execute(null);

            Assert.True(viewModel.HasDisplayImage);
            Assert.Equal(Images.Localization.Strings.InPlaceEditFrames, viewModel.InPlaceEditBlockedText);
            Assert.False(viewModel.CanUseCrop);
            Assert.False(viewModel.CanApplyRotationToFile);
            Assert.False(viewModel.StripLocationCommand.CanExecute(null));
            Assert.False(viewModel.StripAllMetadataCommand.CanExecute(null));
            Assert.True(viewModel.SaveAsCopyCommand.CanExecute(null));
        });
    }

    [Fact]
    public void CropMode_IsMutuallyExclusiveWithInspector()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.True(viewModel.IsCropMode);
            Assert.False(viewModel.IsInspectorMode);

            viewModel.ToggleInspectorCommand.Execute(null);

            Assert.False(viewModel.IsCropMode);
            Assert.True(viewModel.IsInspectorMode);
            Assert.True(viewModel.IsCanvasSelectionMode);
        });
    }

    [Fact]
    public void CropAspectPreset_UpdatesConstrainedDragSelectionStatus()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);
            viewModel.SetCropAspectPresetCommand.Execute("square");

            Assert.Equal("1:1", viewModel.CropAspectText);

            viewModel.UpdateCropSelection(new PixelCoordinate(0, 0), new PixelCoordinate(1, 1));

            Assert.Equal(new PixelSelection(0, 0, 2, 2), viewModel.CropSelection);
            Assert.Equal("2 x 2 px at 0, 0", viewModel.CropSelectionText);
            Assert.Contains("Aspect: 1:1", viewModel.CropStatusText);
        });
    }

    [Fact]
    public void CropSelectionAndMeasure_WorkWithoutDraggingAndIgnoreAStrayClick()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = Path.Combine(temp.Path, "wide.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(40, 30, 96, 96, PixelFormats.Bgra32, null, new byte[40 * 30 * 4], 40 * 4)));
            using (var stream = File.Create(image))
                encoder.Save(stream);
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(image);

            // A click that never reaches another pixel leaves no crop for Enter to save.
            viewModel.IsCropMode = true;
            viewModel.PressCrop(new PixelCoordinate(5, 5));
            viewModel.ReleaseCrop(new PixelCoordinate(5, 5));
            Assert.Null(viewModel.CropSelection);
            Assert.False(viewModel.CanApplyCrop);

            viewModel.CropFieldWidth = "20";
            viewModel.CropFieldLeft = "4";
            Assert.Equal(new PixelSelection(4, 0, 20, 30), viewModel.CropSelection);
            viewModel.PressCrop(new PixelCoordinate(1, 1));
            viewModel.ReleaseCrop(new PixelCoordinate(1, 1));
            Assert.Equal(new PixelSelection(4, 0, 20, 30), viewModel.CropSelection);
            Assert.True(viewModel.CanApplyCrop);
            Assert.Equal("20", viewModel.CropFieldWidth);

            viewModel.PressCrop(new PixelCoordinate(1, 1));
            viewModel.DragCrop(new PixelCoordinate(10, 8));
            viewModel.ReleaseCrop(new PixelCoordinate(10, 8));
            Assert.Equal(new PixelSelection(1, 1, 10, 8), viewModel.CropSelection);

            viewModel.SetCropAspectPresetCommand.Execute("square");
            viewModel.CropWholePictureCommand.Execute(null);
            Assert.Equal(new PixelSelection(5, 0, 30, 30), viewModel.CropSelection);

            viewModel.SelectionFieldHeight = "10";
            Assert.True(viewModel.IsSelectionMode);
            Assert.Equal(new PixelSelection(0, 0, 40, 10), viewModel.CanvasSelection);

            viewModel.MeasureByClicksCommand.Execute(null);
            Assert.True(viewModel.IsInspectorMode);
            Assert.True(viewModel.AddMeasurePoint(new PixelCoordinate(2, 3)));
            Assert.True(viewModel.AddMeasurePoint(new PixelCoordinate(11, 7)));
            Assert.Equal("10 x 5 px at 2, 3", viewModel.InspectorSelectionText);
            Assert.False(viewModel.AddMeasurePoint(new PixelCoordinate(0, 0)));
        });
    }

    [Fact]
    public void CustomCropAspect_RequiresPositiveNumbersBeforeSelection()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);
            viewModel.SetCropAspectPresetCommand.Execute("custom");
            viewModel.CustomCropAspectWidth = "0";

            Assert.True(viewModel.ShowCustomCropAspect);
            Assert.Equal("Custom ratio needed", viewModel.CropAspectText);

            viewModel.UpdateCropSelection(new PixelCoordinate(0, 0), new PixelCoordinate(1, 1));

            Assert.Null(viewModel.CropSelection);
            Assert.Equal("Enter a positive custom aspect ratio before dragging.", viewModel.CropStatusText);
        });
    }

    [Fact]
    public void Retouch_CancelActiveStrokeStopsStaleUpdatesWithoutClearingWork()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);
            viewModel.ToggleRetouchModeCommand.Execute(null);

            Assert.True(viewModel.IsRetouchMode);

            viewModel.BeginRetouchStroke(new PixelCoordinate(0, 0), pickSource: true);
            viewModel.BeginRetouchStroke(new PixelCoordinate(1, 1), pickSource: false);

            Assert.True(viewModel.HasRetouchSource);
            Assert.Single(viewModel.RetouchStrokes);

            viewModel.CancelActiveRetouchStroke();
            viewModel.UpdateRetouchStroke(new PixelCoordinate(1, 0));
            viewModel.EndRetouchStroke(new PixelCoordinate(0, 1));

            Assert.True(viewModel.HasRetouchSource);
            Assert.Single(viewModel.RetouchStrokes);
        });
    }

    [Fact]
    public void ReloadCommand_ShowsOperationStatusAndDisablesMutatingCommands()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WritePng(temp.Path, "photo.png");
            var viewModel = CreateViewModelWithFastPreview(temp);
            var changed = new List<string>();

            viewModel.OpenFile(image);
            viewModel.PropertyChanged += RecordChangedProperty(changed);

            viewModel.ReloadCommand.Execute(null);

            Assert.True(viewModel.IsOperationBusy);
            Assert.True(viewModel.ShowOperationStatus);
            Assert.Equal("Reloading image", viewModel.OperationStatusTitle);
            Assert.Equal("Refreshing decoder output and metadata.", viewModel.OperationStatusDetail);
            Assert.False(viewModel.ReloadCommand.CanExecute(null));
            Assert.False(viewModel.SaveAsCopyCommand.CanExecute(null));
            Assert.False(viewModel.DeleteCommand.CanExecute(null));
            Assert.False(viewModel.RefreshCommand.CanExecute(null));

            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.False(viewModel.ShowOperationStatus);
            Assert.Equal("", viewModel.OperationStatusTitle);
            Assert.Equal("", viewModel.OperationStatusDetail);
            Assert.Contains(nameof(MainViewModel.IsOperationBusy), changed);
            Assert.Contains(nameof(MainViewModel.ShowOperationStatus), changed);
        });
    }

    [Fact]
    public void MultiPageNavigation_ShowsOperationStatus_AndKeepsTheTurnBackLive()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteTwoPageTiff(temp.Path, "document.tif");
            var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.True(viewModel.HasMultiplePages);
            Assert.Equal("Page 1 / 2", viewModel.PagePositionText);

            viewModel.NextPageCommand.Execute(null);

            Assert.True(viewModel.IsOperationBusy);
            Assert.True(viewModel.ShowOperationStatus);
            Assert.Equal("Loading next page", viewModel.OperationStatusTitle);
            Assert.Equal("Page 2 of 2.", viewModel.OperationStatusDetail);
            // There is no page after 2 of 2; the turn back replaces the decode (V140-305).
            Assert.False(viewModel.NextPageCommand.CanExecute(null));
            Assert.True(viewModel.PrevPageCommand.CanExecute(null));

            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal("Page 2 / 2", viewModel.PagePositionText);
            Assert.True(viewModel.HasPreviousPage);
            Assert.False(viewModel.HasNextPage);
        });
    }

    [Fact]
    public void PageNumber_WhenSetFromScrubber_LoadsRequestedPage()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var image = WriteTwoPageTiff(temp.Path, "document.tif");
            var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(image);

            Assert.True(viewModel.HasMultiplePages);
            Assert.Equal(1, viewModel.PageNumber);

            viewModel.PageNumber = 2;

            Assert.True(viewModel.IsOperationBusy);
            Assert.Equal("Loading page", viewModel.OperationStatusTitle);
            Assert.Equal("Page 2 of 2.", viewModel.OperationStatusDetail);

            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(2, viewModel.PageNumber);
            Assert.Equal("Page 2 / 2", viewModel.PagePositionText);
        });
    }

    [Fact]
    public void OpenFile_WhenArchiveWasPartlyRead_ResumesLastPage()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteTwoPageCbz(temp.Path, "book.cbz");
            var settings = CreateSettings(temp);

            using (var viewModel = new MainViewModel(settings))
            {
                viewModel.OpenFile(archive);
                Assert.True(viewModel.IsArchiveBook);
                Assert.Equal("Reading book.cbz \u00B7 Page 1 / 2", viewModel.CurrentArchiveProgressText);
                Assert.Single(viewModel.RecentArchiveBooks);
                viewModel.PageNumber = 2;
                PumpUntil(() => !viewModel.IsOperationBusy);
                Assert.Equal(2, viewModel.PageNumber);
                Assert.Equal("Reading book.cbz \u00B7 Page 2 / 2", viewModel.CurrentArchiveProgressText);
                Assert.Equal("Page 2 / 2", Assert.Single(viewModel.RecentArchiveBooks).ProgressText);
            }

            using var resumed = new MainViewModel(settings);

            Assert.Equal(archive, Assert.Single(resumed.RecentArchiveBooks).Path);

            resumed.OpenFile(archive);

            Assert.Equal(2, resumed.PageNumber);
            Assert.Equal("Page 2 / 2", resumed.PagePositionText);
            Assert.Equal("Continued at page 2", resumed.ToastMessage);
        });
    }

    [Fact]
    public void ArchiveRightToLeft_SwapsPhysicalPageTurnZonesAndPersists()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteTwoPageCbz(temp.Path, "manga.cbz");
            var settings = CreateSettings(temp);
            using var viewModel = new MainViewModel(settings);

            viewModel.OpenFile(archive);

            Assert.True(viewModel.IsArchiveBook);
            Assert.False(viewModel.ArchiveRightToLeft);
            Assert.False(viewModel.LeftBookPageTurnCommand.CanExecute(null));
            Assert.True(viewModel.RightBookPageTurnCommand.CanExecute(null));
            Assert.Equal("Previous book page", viewModel.LeftBookPageTurnTooltip);
            Assert.Equal("Next book page", viewModel.RightBookPageTurnTooltip);

            viewModel.ArchiveRightToLeft = true;

            Assert.True(settings.GetBool(Keys.ArchiveRightToLeft, false));
            Assert.Equal("Right-to-left page turns", viewModel.ArchivePageTurnModeText);
            Assert.Equal("Next book page", viewModel.LeftBookPageTurnTooltip);
            Assert.Equal("Previous book page", viewModel.RightBookPageTurnTooltip);
            Assert.True(viewModel.LeftBookPageTurnCommand.CanExecute(null));
            Assert.False(viewModel.RightBookPageTurnCommand.CanExecute(null));

            viewModel.LeftBookPageTurnCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(2, viewModel.PageNumber);
            Assert.False(viewModel.LeftBookPageTurnCommand.CanExecute(null));
            Assert.True(viewModel.RightBookPageTurnCommand.CanExecute(null));

            viewModel.RightBookPageTurnCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(1, viewModel.PageNumber);
        });
    }

    [Fact]
    public void ArchiveOldScanFilter_CleansDisplayedPageAndCanBeRestored()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteTwoPageCbz(temp.Path, "old-scan.cbz");
            var settings = CreateSettings(temp);
            using var viewModel = new MainViewModel(settings);

            viewModel.OpenFile(archive);

            var original = ReadFirstPixel((BitmapSource)viewModel.CurrentImage!);
            Assert.NotEqual(original.R, original.G);
            Assert.NotEqual(original.G, original.B);

            viewModel.ArchiveOldScanFilterEnabled = true;

            Assert.True(settings.GetBool(Keys.ArchiveOldScanFilter, false));
            Assert.Equal("Clean old scans on", viewModel.ArchiveOldScanFilterText);
            Assert.Contains("not changed", viewModel.ArchiveOldScanFilterHint);
            Assert.Contains("clean scan filter", viewModel.DecoderUsed);
            var filtered = ReadFirstPixel((BitmapSource)viewModel.CurrentImage!);
            Assert.Equal(filtered.R, filtered.G);
            Assert.Equal(filtered.G, filtered.B);
            Assert.Equal(original.A, filtered.A);

            viewModel.ArchiveOldScanFilterEnabled = false;

            Assert.False(settings.GetBool(Keys.ArchiveOldScanFilter, true));
            Assert.DoesNotContain("clean scan filter", viewModel.DecoderUsed);
            var restored = ReadFirstPixel((BitmapSource)viewModel.CurrentImage!);
            Assert.Equal(original, restored);
        });
    }

    [Fact]
    public void ArchiveSpreadMode_PairsPagesAndAdvancesBySpread()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteCbz(
                temp.Path,
                "reader.cbz",
                "cover.png",
                "page1.png",
                "page2.png",
                "page3.png");
            var settings = CreateSettings(temp);
            using var viewModel = new MainViewModel(settings);

            viewModel.OpenFile(archive);
            viewModel.ArchiveSpreadModeEnabled = true;

            Assert.True(settings.GetBool(Keys.ArchiveSpreadMode, false));
            Assert.Equal("Two-page spreads on", viewModel.ArchiveSpreadModeText);
            Assert.Equal("Page 1 / 4", viewModel.PagePositionText);
            Assert.Equal(1, viewModel.PageSpan);
            Assert.True(viewModel.NextPageCommand.CanExecute(null));

            viewModel.NextPageCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(2, viewModel.PageNumber);
            Assert.Equal(2, viewModel.PageSpan);
            Assert.Equal("Pages 2-3 / 4", viewModel.PagePositionText);
            Assert.True(viewModel.NextPageCommand.CanExecute(null));
            Assert.Contains("archive spread, pages 2-3 of 4", viewModel.DecoderUsed);

            viewModel.NextPageCommand.Execute(null);
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.Equal(4, viewModel.PageNumber);
            Assert.Equal(1, viewModel.PageSpan);
            Assert.Equal("Page 4 / 4", viewModel.PagePositionText);
            Assert.False(viewModel.NextPageCommand.CanExecute(null));
            Assert.True(viewModel.PrevPageCommand.CanExecute(null));
        });
    }

    [Fact]
    public void ArchiveContinuousMode_LazilyBuildsPagesPersistsPositionAndYieldsToSpreadMode()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var archive = WriteCbz(temp.Path, "webtoon.cbz", "page1.png", "page2.png", "page3.png");
            var settings = CreateSettings(temp);
            settings.SetBool(Keys.ArchiveContinuousMode, true);
            settings.SetBool(Keys.ArchiveSpreadMode, true);

            using var viewModel = new MainViewModel(settings);
            viewModel.OpenFile(archive);

            Assert.True(viewModel.ArchiveContinuousModeEnabled);
            Assert.False(viewModel.ArchiveSpreadModeEnabled);
            Assert.False(settings.GetBool(Keys.ArchiveSpreadMode, true));
            Assert.True(viewModel.ShowArchiveContinuousReader);
            Assert.False(viewModel.ShowPrimaryImageCanvas);
            Assert.False(viewModel.ShowArchivePagedControls);
            Assert.Equal(3, viewModel.ContinuousArchivePages.Count);
            Assert.True(viewModel.ContinuousArchivePages[0].HasImage);
            Assert.False(viewModel.ContinuousArchivePages[1].HasImage);
            Assert.False(viewModel.ContinuousArchivePages[2].HasImage);

            viewModel.UpdateContinuousArchivePosition(2);

            Assert.Equal(3, viewModel.PageNumber);
            Assert.Equal(2, ArchiveReadPositionService.GetLastPageIndex(settings, archive));
            Assert.False(viewModel.IsOperationBusy);

            viewModel.ArchiveSpreadModeEnabled = true;
            PumpUntil(() => !viewModel.IsOperationBusy);

            Assert.True(viewModel.ArchiveSpreadModeEnabled);
            Assert.False(viewModel.ArchiveContinuousModeEnabled);
            Assert.Empty(viewModel.ContinuousArchivePages);
            Assert.True(viewModel.ShowPrimaryImageCanvas);
            Assert.True(viewModel.ShowArchivePagedControls);
            Assert.False(settings.GetBool(Keys.ArchiveContinuousMode, true));
        });
    }

    [Fact]
    public void ArchiveBoundary_RollsIntoTheNeighbouringBookInEveryReadingMode()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WriteCbz(temp.Path, "vol1.cbz", "page1.png", "page2.png", "page3.png");
            WritePng(temp.Path, "vol1-extra.png");
            var second = WriteCbz(temp.Path, "vol2.cbz", "page1.png", "page2.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(first);
            Assert.False(viewModel.PrevPageCommand.CanExecute(null));
            viewModel.LastPageCommand.Execute(null);
            PumpUntil(() => viewModel.PageIndex == 2 && !viewModel.IsOperationBusy);

            viewModel.NextPageCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == second && !viewModel.IsOperationBusy);
            Assert.Equal(0, viewModel.PageIndex);
            Assert.Equal(2, viewModel.PageCount);

            viewModel.PrevPageCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == first && !viewModel.IsOperationBusy);
            Assert.Equal(2, viewModel.PageIndex);
            Assert.Equal(3, viewModel.PageCount);

            // Right to left, the left page turn reads forward.
            viewModel.ArchiveRightToLeft = true;
            viewModel.LeftBookPageTurnCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == second && !viewModel.IsOperationBusy);
            Assert.Equal(0, viewModel.PageIndex);
            viewModel.ArchiveRightToLeft = false;

            viewModel.ArchiveContinuousModeEnabled = true;
            PumpUntil(() => !viewModel.IsOperationBusy);
            viewModel.UpdateContinuousArchivePosition(1);
            Assert.False(viewModel.NextPageCommand.CanExecute(null));
            viewModel.UpdateContinuousArchivePosition(0);
            viewModel.PrevPageCommand.Execute(null);
            PumpUntil(() => viewModel.CurrentPath == first && !viewModel.IsOperationBusy);
            Assert.Equal(2, viewModel.PageIndex);
            Assert.Equal(3, viewModel.ContinuousArchivePages.Count);
        });
    }

    [Fact]
    public void HeldNavigation_ScrubsOnThumbnailsAndDecodesWhereItStops()
    {
        Assert.Equal(0, MainViewModel.ScrubStepsFor(399));
        Assert.Equal(1, MainViewModel.ScrubStepsFor(400));
        Assert.Equal(2, MainViewModel.ScrubStepsFor(1500));
        Assert.Equal(4, MainViewModel.ScrubStepsFor(3000));

        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var files = Enumerable.Range(1, 5).Select(i => WritePng(temp.Path, $"p{i}.png")).ToArray();
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(files[0]);
            var decoder = viewModel.DecoderUsed;
            PumpUntil(() => viewModel.FolderPreviewItems.All(item => item.HasThumbnail));

            viewModel.ScrubBy(2);
            Assert.Equal(files[2], viewModel.CurrentPath);
            Assert.Equal("3 / 5", viewModel.PositionText);
            Assert.Equal(MainViewModel.ScrubFrameDecoder, viewModel.DecoderUsed);
            Assert.False(viewModel.IsImageLoading);

            viewModel.ScrubBy(10);
            Assert.Equal(files[4], viewModel.CurrentPath);

            _ = viewModel.EndScrubAsync();
            PumpUntil(() => !viewModel.IsOperationBusy && viewModel.DecoderUsed == decoder);
            Assert.Equal(files[4], viewModel.CurrentPath);
            Assert.Equal("5 / 5", viewModel.PositionText);
        });
    }

    [Fact]
    public void RefreshCommand_WhenCurrentFileWasRemovedExternally_LoadsNextAvailableImage()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            var second = WritePng(temp.Path, "b.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFile(first);
            File.Delete(first);

            viewModel.RefreshCommand.Execute(null);

            Assert.Equal(second, viewModel.CurrentPath);
            Assert.True(viewModel.HasImage);
            Assert.Equal("b.png", viewModel.CurrentFileName);
            Assert.Equal("1 / 1", viewModel.PositionText);
            Assert.Empty(viewModel.FolderPreviewItems);
            Assert.False(viewModel.ShowFilmstrip);
            Assert.Equal("Folder refreshed", viewModel.ToastMessage);
        });
    }

    [Fact]
    public void MetadataControllerState_RelaysThroughMainViewModel()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var path = WritePng(temp.Path, "photo.png");
            var changed = new List<string>();
            using var metadata = new PhotoMetadataController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                currentPath: () => path,
                readMetadata: _ => new PhotoMetadata([new MetadataFact("Camera", "RelayCam")]),
                timeout: TimeSpan.FromSeconds(1));
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: null,
                photoMetadata: metadata,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: null);

            viewModel.PropertyChanged += RecordChangedProperty(changed);

            metadata.Refresh(path);
            PumpUntil(() => !viewModel.IsMetadataLoading && viewModel.PhotoMetadataRows.Count == 1);

            var row = Assert.Single(viewModel.PhotoMetadataRows);
            Assert.Equal("Camera", row.Label);
            Assert.Equal("RelayCam", row.Value);
            Assert.Equal("", viewModel.MetadataStatusText);
            Assert.Contains(nameof(MainViewModel.IsMetadataLoading), changed);
            Assert.Contains(nameof(MainViewModel.MetadataStatusText), changed);
        });
    }

    [Fact]
    public void OcrWorkflowState_RelaysStatusPropertiesThroughMainViewModel()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var changed = new List<string>();
            using var ocr = new OcrWorkflowController(
                currentPath: () => @"C:\photos\text.png",
                hasImage: () => true,
                notify: _ => { },
                extractLinesAsync: (_, _) => Task.FromResult<IReadOnlyList<OcrTextLine>?>([]));
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: null,
                photoMetadata: null,
                ocrWorkflow: ocr,
                externalEditReload: null,
                updateCheck: null);

            viewModel.PropertyChanged += RecordChangedProperty(changed);

            viewModel.OcrOverlayLines = new ObservableCollection<OcrTextLine>
            {
                new()
                {
                    Text = "Invoice",
                    BoundingBox = new Windows.Foundation.Rect(4, 8, 80, 24)
                }
            };
            viewModel.IsOcrMode = true;

            Assert.True(viewModel.IsOcrMode);
            Assert.True(viewModel.ShowOcrStatusPanel);
            Assert.Equal("Text overlay active", viewModel.OcrStatusTitle);
            Assert.Equal("1 text region found", viewModel.OcrRegionCountText);
            Assert.Equal("1 text region found. Select a text box and press Ctrl+C to copy.", viewModel.OcrStatusDetail);
            Assert.Equal("Hide text overlay (E)", viewModel.OcrModeTooltip);
            Assert.Contains(nameof(MainViewModel.OcrOverlayLines), changed);
            Assert.Contains(nameof(MainViewModel.OcrRegionCountText), changed);
            Assert.Contains(nameof(MainViewModel.ShowOcrStatusPanel), changed);
            Assert.Contains(nameof(MainViewModel.OcrModeTooltip), changed);
        });
    }

    [Fact]
    public void UpdateCheckState_RelaysAvailableUpdateThroughMainViewModel()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var recorded = new List<UpdateCheckService.CheckResult>();
            var update = new UpdateCheckController(
                notify: _ => { },
                checkAsync: _ => Task.FromResult(new UpdateCheckService.CheckResult(
                    NewerAvailable: true,
                    LatestTag: "v9.9.9",
                    LatestHtmlUrl: "https://example.test/releases/v9.9.9",
                    Error: null,
                    ShouldUpdateLastChecked: true)),
                recordLastChecked: recorded.Add);
            var changed = new List<string>();
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: null,
                photoMetadata: null,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: update);

            viewModel.PropertyChanged += RecordChangedProperty(changed);

            viewModel.CheckForUpdatesAsync(userInitiated: true).GetAwaiter().GetResult();

            Assert.Equal("v9.9.9", viewModel.LatestUpdateTag);
            Assert.Equal("https://example.test/releases/v9.9.9", viewModel.LatestUpdateUrl);
            Assert.True(viewModel.HasUpdateAvailable);
            Assert.True(viewModel.OpenLatestUpdateCommand.CanExecute(null));
            Assert.Single(recorded);
            Assert.Contains(nameof(MainViewModel.LatestUpdateTag), changed);
            Assert.Contains(nameof(MainViewModel.HasUpdateAvailable), changed);
        });
    }

    [Fact]
    public void UpdateCheckState_RelaysBusyStatusThroughMainViewModel()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var gate = new TaskCompletionSource<UpdateCheckService.CheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var update = new UpdateCheckController(
                notify: _ => { },
                checkAsync: _ => gate.Task);
            var changed = new List<string>();
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: null,
                photoMetadata: null,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: update);

            viewModel.PropertyChanged += RecordChangedProperty(changed);

            var running = viewModel.CheckForUpdatesAsync(userInitiated: true);

            Assert.True(viewModel.IsCheckingForUpdates);
            Assert.Equal("Checking GitHub Releases...", viewModel.UpdateCheckStatusText);
            Assert.False(viewModel.CheckForUpdatesCommand.CanExecute(null));
            Assert.Contains(nameof(MainViewModel.IsCheckingForUpdates), changed);
            Assert.Contains(nameof(MainViewModel.UpdateCheckStatusText), changed);

            gate.SetResult(new UpdateCheckService.CheckResult(
                NewerAvailable: false,
                LatestTag: "v0.2.9",
                LatestHtmlUrl: null,
                Error: null,
                ShouldUpdateLastChecked: true));
            PumpUntil(() => running.IsCompleted);
            running.GetAwaiter().GetResult();

            Assert.False(viewModel.IsCheckingForUpdates);
            Assert.Equal("", viewModel.UpdateCheckStatusText);
            Assert.True(viewModel.CheckForUpdatesCommand.CanExecute(null));
        });
    }

    [Fact]
    public void UpdateCheckState_WhenOffline_ShowsSecondaryRecoveryStatus()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var update = new UpdateCheckController(
                notify: _ => { },
                checkAsync: _ => Task.FromResult(new UpdateCheckService.CheckResult(
                    NewerAvailable: false,
                    LatestTag: null,
                    LatestHtmlUrl: null,
                    Error: "network: offline",
                    ShouldUpdateLastChecked: false)));
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: null,
                photoMetadata: null,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: update);

            viewModel.CheckForUpdatesAsync(userInitiated: true).GetAwaiter().GetResult();

            Assert.True(viewModel.HasUpdateCheckIssue);
            Assert.Equal("Update check unavailable", viewModel.UpdateCheckIssueTitle);
            Assert.True(viewModel.HasSecondaryStatus);
            Assert.Equal("Update check unavailable", viewModel.SecondaryStatusTitle);
            Assert.Contains("No image files were uploaded", viewModel.SecondaryStatusDetail);
            Assert.Equal(MainViewModel.SecondaryStatusToneKind.Warning, viewModel.SecondaryStatusTone);
        });
    }

    [Fact]
    public void FolderPreviewState_WhenThumbnailLoadFails_ShowsSecondaryRecoveryStatus()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "a.png");
            WritePng(temp.Path, "b.png");
            var folderPreview = new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => throw new IOException("cache unavailable"));
            using var viewModel = new MainViewModel(
                CreateSettings(temp),
                clipboardImport: null,
                navigator: null,
                recycleBinDelete: null,
                folderPreview: folderPreview,
                photoMetadata: null,
                ocrWorkflow: null,
                externalEditReload: null,
                updateCheck: null);

            viewModel.OpenFile(first);
            PumpUntil(() => viewModel.ThumbnailFailureCount == 2);

            Assert.True(viewModel.HasThumbnailFailures);
            Assert.Equal(2, viewModel.ThumbnailFailureCount);
            Assert.True(viewModel.HasSecondaryStatus);
            Assert.Equal("Some thumbnails could not be shown", viewModel.SecondaryStatusTitle);
            Assert.Contains("Refresh the folder", viewModel.SecondaryStatusDetail);
            Assert.Equal(MainViewModel.SecondaryStatusToneKind.Warning, viewModel.SecondaryStatusTone);
        });
    }

    [Fact]
    public void UpdateHoverPixel_SetsAndClearsReadoutText()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            using var viewModel = CreateViewModel(temp);

            Assert.Null(viewModel.HoverPixelText);

            var sample = new PixelSample(
                new PixelCoordinate(12, 7), 255, 128, 0, 255,
                "#FF8000", "rgb(255, 128, 0)", "hsv(30, 100%, 100%)", "255");
            viewModel.UpdateHoverPixel(sample);

            Assert.NotNull(viewModel.HoverPixelText);
            Assert.Contains("x 12, y 7", viewModel.HoverPixelText!);
            Assert.Contains("#FF8000", viewModel.HoverPixelText!);

            viewModel.UpdateHoverPixel(null);
            Assert.Null(viewModel.HoverPixelText);
        });
    }

    private static MainViewModel CreateViewModel(TestDirectory temp, ClipboardImportService? clipboardImport = null)
        => new(CreateSettings(temp), clipboardImport);

    [Fact]
    public void ContactSheetCommand_TakesTheOpenPhotosAndLeavesArchivesOut()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "a.png");
            var b = WritePng(temp.Path, "b.png");
            temp.WriteFile("comic.cbz", "not a real archive");
            IReadOnlyList<string>? sent = null;
            using var viewModel = CreateViewModelWithFastPreview(temp, showContactSheet: photos => sent = photos);
            Assert.False(viewModel.OpenContactSheetCommand.CanExecute(null));

            viewModel.OpenFile(a);
            Assert.True(viewModel.OpenContactSheetCommand.CanExecute(null));
            viewModel.OpenContactSheetCommand.Execute(null);

            Assert.Equal([a, b], sent);
        });
    }

    [Fact]
    public void ContactSheetCommand_FollowsTheGalleryFilter()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var beach = WritePng(temp.Path, "beach.png");
            WritePng(temp.Path, "forest.png");
            IReadOnlyList<string>? sent = null;
            using var viewModel = CreateViewModelWithFastPreview(temp, showContactSheet: photos => sent = photos);
            viewModel.OpenFile(beach);
            viewModel.IsGalleryOpen = true;
            viewModel.GalleryFilterText = "beach";
            PumpUntil(() => viewModel.GalleryItems.Count == 1);

            viewModel.OpenContactSheetCommand.Execute(null);

            Assert.Equal([beach], sent);
        });
    }

    // V140-362: with a burst folded into one tile, a filter that matches every photo hands the contact
    // sheet the same photos as no filter, and the status counts photos, not tiles.
    [Fact]
    public void ContactSheetCommand_WithStacksFolded_TakesEveryPhotoTheFilterMatches()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var a = WritePng(temp.Path, "trip-a.png");
            var b = WritePng(temp.Path, "trip-b.png");
            var c = WritePng(temp.Path, "trip-c.png");
            var d = WritePng(temp.Path, "trip-d.png");
            IReadOnlyList<string>? sent = null;
            using var viewModel = CreateViewModelWithFastPreview(temp, showContactSheet: photos => sent = photos);
            viewModel.GalleryStackBuilder = (_, _) =>
            {
                var burst = new[] { a, b, c }.Select(StackRecord).ToArray();
                return [new NearDuplicateStack("burst", burst[0], burst, 0, TimeSpan.Zero, null)];
            };
            viewModel.OpenFile(d);
            viewModel.ToggleGalleryCommand.Execute(null);
            PumpUntil(() => viewModel.GalleryItems.Count == 2, timeoutSeconds: 10);
            viewModel.OpenContactSheetCommand.Execute(null);
            var unfiltered = sent;

            viewModel.GalleryFilterText = "trip";
            PumpUntil(() => !viewModel.IsGallerySmartFilterIndexing && viewModel.GalleryItems.Count == 2, timeoutSeconds: 10);
            viewModel.OpenContactSheetCommand.Execute(null);

            Assert.Equal([a, b, c, d], unfiltered);
            Assert.Equal(unfiltered, sent);
            Assert.StartsWith("4 of 4 items", viewModel.GalleryStatusText, StringComparison.Ordinal);
        });

        static CatalogAssetRecord StackRecord(string path) => new(
            path, path, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1, 1, "PNG", "PNG", null, [], null, null,
            DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public void SmartCollectionsCommand_PassesTheFolderAndOpensMatchesInTheGallery()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "first.png");
            WritePng(temp.Path, "second.png");
            var elsewhere = WritePng(Directory.CreateDirectory(Path.Combine(temp.Path, "trip")).FullName, "third.png");
            string? folder = null;
            Func<string, IReadOnlyList<string>, Task>? showPhotos = null;
            using var viewModel = CreateViewModelWithFastPreview(temp, showSmartCollections: (open, show) => (folder, showPhotos) = (open, show));

            Assert.True(viewModel.OpenSmartCollectionsCommand.CanExecute(null));
            viewModel.OpenSmartCollectionsCommand.Execute(null);
            Assert.Null(folder);

            viewModel.OpenFile(first);
            viewModel.GalleryFilterText = "second";
            viewModel.OpenSmartCollectionsCommand.Execute(null);
            Assert.Equal(temp.Path, folder);

            var shown = showPhotos!("Best of", [first, elsewhere]);
            PumpUntil(() => shown.IsCompleted, timeoutSeconds: 10);

            Assert.Null(shown.Exception);
            Assert.True(viewModel.IsGalleryOpen);
            Assert.Equal("", viewModel.GalleryFilterText);
            Assert.Equal([first, elsewhere], viewModel.GalleryItems.Select(item => item.Path));
            Assert.Equal("Best of: 2 photos", viewModel.ToastMessage);
        });
    }

    // V40-31: a place picked on the photo map opens in the gallery like a collection.
    [Fact]
    public void PhotoMapCommand_OpensTheMap_AndAPickedPlaceOpensInTheGallery()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var first = WritePng(temp.Path, "first.png");
            var second = WritePng(Directory.CreateDirectory(Path.Combine(temp.Path, "trip")).FullName, "second.png");
            Func<string, IReadOnlyList<string>, Task>? showPhotos = null;
            using var viewModel = CreateViewModelWithFastPreview(temp, showPhotoMap: show => showPhotos = show);

            Assert.True(viewModel.OpenPhotoMapCommand.CanExecute(null));
            viewModel.OpenPhotoMapCommand.Execute(null);
            var shown = showPhotos!("Paris, France", [first, second]);
            PumpUntil(() => shown.IsCompleted, timeoutSeconds: 10);

            Assert.Null(shown.Exception);
            Assert.True(viewModel.IsGalleryOpen);
            Assert.Equal([first, second], viewModel.GalleryItems.Select(item => item.Path));
            Assert.Equal("Paris, France: 2 photos", viewModel.ToastMessage);

            viewModel.CommandPaletteFilterText = Images.Localization.Strings.CommandPalette_PhotoMap;
            Assert.Contains(viewModel.FilteredCommandPaletteItems, item => item.Command == viewModel.OpenPhotoMapCommand);
        });
    }

    [Fact]
    public void ContactSheetAndSmartCollections_AreInTheCommandPalette()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            using var viewModel = CreateViewModelWithFastPreview(temp);
            viewModel.OpenFile(WritePng(temp.Path, "a.png"));

            viewModel.CommandPaletteFilterText = Images.Localization.Strings.CommandPalette_ContactSheet;
            Assert.Contains(viewModel.FilteredCommandPaletteItems, item => item.Command == viewModel.OpenContactSheetCommand);
            viewModel.CommandPaletteFilterText = Images.Localization.Strings.CommandPalette_SmartCollections;
            Assert.Contains(viewModel.FilteredCommandPaletteItems, item => item.Command == viewModel.OpenSmartCollectionsCommand);
        });
    }

    private static MainViewModel CreateViewModelWithFastPreview(
        TestDirectory temp,
        ClipboardImportService? clipboardImport = null,
        DirectoryNavigator? navigator = null,
        Func<string, string?>? pickFolder = null,
        Func<string, WallpaperLayout, BitmapSource?, string>? setWallpaper = null,
        Action<BitmapSource>? copyImageToClipboard = null,
        Action<BitmapSource, string>? copyImageAndPathToClipboard = null,
        Func<string, bool, EmailDraftResult>? createEmailDraft = null,
        Action<string>? openShellTarget = null,
        Action<BitmapSource, string>? printDefault = null,
        Action<IReadOnlyList<string>>? showContactSheet = null,
        Action<string?, Func<string, IReadOnlyList<string>, Task>>? showSmartCollections = null,
        JpegTranRuntimeStatus? jpegTranRuntime = null,
        JpegTranProcessRunner? jpegTranProcessRunner = null,
        Action<Func<string, IReadOnlyList<string>, Task>>? showPhotoMap = null)
        => new(
            CreateSettings(temp),
            clipboardImport,
            navigator: navigator,
            recycleBinDelete: null,
            folderPreview: new FolderPreviewController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                loadThumbnail: (_, _) => CreateBitmap()),
            photoMetadata: null,
            ocrWorkflow: null,
            externalEditReload: null,
            updateCheck: null,
            jpegTranRuntime: jpegTranRuntime,
            jpegTranProcessRunner: jpegTranProcessRunner,
            pickFolder: pickFolder,
            setWallpaper: setWallpaper,
            copyImageToClipboard: copyImageToClipboard,
            copyImageAndPathToClipboard: copyImageAndPathToClipboard,
            createEmailDraft: createEmailDraft,
            openShellTarget: openShellTarget,
            printDefault: printDefault,
            showContactSheet: showContactSheet,
            showSmartCollections: showSmartCollections,
            showPhotoMap: showPhotoMap);

    private static SettingsService CreateSettings(TestDirectory temp)
        => new(Path.Combine(temp.Path, "settings.db"));

    // 27° 5' 59" N, 82° 27' 15" W: Venice, Florida.
    private static string WriteGpsJpeg(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.SteelBlue, 16, 16) { Format = ImageMagick.MagickFormat.Jpeg };
        var exif = new ImageMagick.ExifProfile();
        exif.SetValue(ImageMagick.ExifTag.GPSLatitude, [new ImageMagick.Rational(27, 1), new ImageMagick.Rational(5, 1), new ImageMagick.Rational(59, 1)]);
        exif.SetValue(ImageMagick.ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ImageMagick.ExifTag.GPSLongitude, [new ImageMagick.Rational(82, 1), new ImageMagick.Rational(27, 1), new ImageMagick.Rational(15, 1)]);
        exif.SetValue(ImageMagick.ExifTag.GPSLongitudeRef, "W");
        image.SetProfile(exif);
        image.Write(path);
        return path;
    }

    // The same place written the way XMP keeps EXIF positions.
    private const string VeniceXmpLocation =
        "xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" exif:GPSLatitude=\"27,5.983333N\" exif:GPSLongitude=\"82,27.25W\"";

    // A JPEG with no EXIF location: its only coordinates are in its XMP packet, behind the JFIF segment.
    private static string WriteXmpLocationJpeg(string folder, string fileName)
    {
        var path = WriteJpeg(folder, fileName, 16, 16);
        var jpeg = File.ReadAllBytes(path);
        byte[] payload = [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. JpegMetadataSamples.Xmp(VeniceXmpLocation)];
        var at = jpeg[3] == 0xE0 ? 4 + (jpeg[4] << 8 | jpeg[5]) : 2;
        File.WriteAllBytes(path, [.. jpeg[..at], 0xFF, 0xE1, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload, .. jpeg[at..]]);
        return path;
    }

    private static string WritePng(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        var bitmap = CreateBitmap();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    // The pairing goes by name, so the RAW file holds no picture.
    private static (string Jpeg, string Raw) WriteRawJpegPair(string folder, string stem)
    {
        var jpeg = Path.Combine(folder, stem + ".jpg");
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        using (var stream = File.Create(jpeg))
            encoder.Save(stream);

        var raw = Path.Combine(folder, stem + ".cr2");
        File.WriteAllText(raw, "raw");
        return (jpeg, raw);
    }

    private static string WriteJpeg(string folder, string fileName, int width, int height)
    {
        var path = Path.Combine(folder, fileName);
        WriteJpegFile(path, width, height);
        return path;
    }

    private static void WriteJpegFile(string path, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i * 7);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static (int Width, int Height) ReadImageSize(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static string WriteTwoPageTiff(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        var encoder = new TiffBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    private static string WriteTwoFrameGif(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        var encoder = new GifBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateColoredBitmap(0xE8, 0x46, 0x46)));
        encoder.Frames.Add(BitmapFrame.Create(CreateColoredBitmap(0x46, 0x83, 0xE8)));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    private static string WriteTwoPageCbz(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WritePngArchiveEntry(archive, "page1.png");
        WritePngArchiveEntry(archive, "page2.png");
        return path;
    }

    private static string WriteTwoPageSevenZip(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        using var output = File.Create(path);
        using var writer = WriterFactory.OpenWriter(
            output,
            ArchiveType.SevenZip,
            new SevenZipWriterOptions(CompressionType.LZMA));
        WritePngArchiveEntry(writer, "page1.png");
        WritePngArchiveEntry(writer, "page2.png");
        return path;
    }

    private static string WriteCbz(string folder, string fileName, params string[] entryNames)
    {
        var path = Path.Combine(folder, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entryName in entryNames)
            WritePngArchiveEntry(archive, entryName);
        return path;
    }

    private static void WritePngArchiveEntry(ZipArchive archive, string name)
    {
        using var encoded = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        encoder.Save(encoded);
        encoded.Position = 0;

        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        encoded.CopyTo(stream);
    }

    private static void WritePngArchiveEntry(IWriter writer, string name)
    {
        using var encoded = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap()));
        encoder.Save(encoded);
        encoded.Position = 0;

        writer.Write(name, encoded, null);
    }

    private static BitmapSource CreateBitmap()
    {
        var bitmap = BitmapSource.Create(
            2,
            2,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            new byte[]
            {
                0x28, 0xA7, 0x45, 0xFF, 0x28, 0xA7, 0x45, 0xFF,
                0x28, 0xA7, 0x45, 0xFF, 0x28, 0xA7, 0x45, 0xFF
            },
            8);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource CreateColoredBitmap(byte r, byte g, byte b)
    {
        var bitmap = BitmapSource.Create(
            2,
            2,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            new byte[]
            {
                b, g, r, 0xFF, b, g, r, 0xFF,
                b, g, r, 0xFF, b, g, r, 0xFF
            },
            8);
        bitmap.Freeze();
        return bitmap;
    }

    private static (byte B, byte G, byte R, byte A) ReadFirstPixel(BitmapSource bitmap)
    {
        var source = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        source.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        return (pixel[0], pixel[1], pixel[2], pixel[3]);
    }

    private static PropertyChangedEventHandler RecordChangedProperty(ICollection<string> changed)
        => (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.PropertyName))
                changed.Add(e.PropertyName);
        };

    private static void PumpUntil(Func<bool> condition, double timeoutSeconds = 3)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            PumpFor(TimeSpan.FromMilliseconds(10));
        }
    }

    private static void PumpFor(TimeSpan interval)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = interval
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };

        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }

    private sealed class FakeClipboardDataSource : IClipboardDataSource
    {
        public BitmapSource? Image { get; init; }
        public IReadOnlyList<string> Files { get; init; } = [];

        public bool ContainsFileDropList() => Files.Count > 0;

        public IReadOnlyList<string> GetFileDropList() => Files;

        public bool ContainsImage() => Image is not null;

        public BitmapSource? GetImage() => Image;
    }

    [Fact]
    public void OpenFileList_PopulatesGalleryWithAllItems()
    {
        RunOnSta(() =>
        {
            using var temp = TestDirectory.Create();
            var sub1 = Path.Combine(temp.Path, "sub1");
            var sub2 = Path.Combine(temp.Path, "sub2");
            Directory.CreateDirectory(sub1);
            Directory.CreateDirectory(sub2);
            var a = WritePng(temp.Path, "root.png");
            var b = WritePng(sub1, "child1.png");
            var c = WritePng(sub2, "child2.png");
            using var viewModel = CreateViewModelWithFastPreview(temp);

            viewModel.OpenFileList([a, b, c]);
            PumpUntil(() => !viewModel.IsOperationBusy && string.Equals(viewModel.CurrentPath, a, StringComparison.OrdinalIgnoreCase));

            Assert.Equal(a, viewModel.CurrentPath);
            Assert.Equal("1 / 3", viewModel.PositionText);
            Assert.Equal(3, viewModel.FolderPreviewItems.Count);
            Assert.Equal([a, b, c], viewModel.FolderPreviewItems.Select(i => i.Path));

            viewModel.ToggleGalleryCommand.Execute(null);

            Assert.True(viewModel.IsGalleryOpen);
            Assert.True(viewModel.ShowGallery);
            Assert.Equal(3, viewModel.GalleryItems.Count);
        });
    }
}
