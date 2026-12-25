using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class SmartCollectionsWindowTests
{
    [Fact]
    public void Rules_ReadBackWhatTheyWroteAndLeaveTheOtherRulesAlone()
    {
        var full = new SmartCollectionCriteria(
            FolderRoots: [@"D:\Photos", @"E:\Trips, old"],
            MinRating: 2,
            MaxRating: 5,
            RequiredTags: ["bird", "winter"],
            RequiredFormats: ["jpg", "nef"],
            Orientation: "portrait",
            DimensionBucket: "large",
            DateBucket: "year",
            DuplicatesOnly: true,
            Camera: "Canon EOS R5",
            Lens: "85mm",
            MinIso: 400,
            MaxIso: 6400,
            MapArea: new SmartCollectionMapArea(51.25, -0.625, 51.75, 0.3),
            ColorLabel: "Purple",
            MinFaces: 0,
            MaxFaces: 4);
        var fields = SmartCollectionRules.CreateFields();
        Assert.Equal(fields.Count, fields.Select(field => field.Id).Distinct(StringComparer.Ordinal).Count());

        var copied = fields.Aggregate(new SmartCollectionCriteria(), (criteria, field) => field.Write(criteria, field.Read(full)));
        Assert.Equivalent(full, copied, strict: true);

        foreach (var field in fields)
        {
            Assert.False(string.IsNullOrWhiteSpace(field.Label));
            var cleared = field.Write(full, "");
            Assert.Equal("", field.Read(cleared));
            Assert.All(fields.Where(other => other.Id != field.Id), other => Assert.Equal(other.Read(full), other.Read(cleared)));
            // Every choice in the list has to survive a trip through the criteria.
            Assert.All(field.Choices, choice => Assert.Equal(choice.Value, field.Read(field.Write(new SmartCollectionCriteria(), choice.Value))));
        }

        Assert.True(fields.Aggregate(new SmartCollectionCriteria(), (criteria, field) => field.Write(criteria, "")).IsEmpty);
    }

    [Fact]
    public void Rules_CoverEveryChoiceThePhotoIndexCanProduce()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var sizes = new (uint Width, uint Height)[] { (100, 50), (50, 100), (1500, 1500), (3000, 2000), (5000, 3000) };
        var ages = new[] { 0, 3, 20, 100, 600 };
        var paths = sizes.Select((size, i) =>
        {
            var path = Path.Combine(temp.Path, $"{i}.png");
            using (var image = new MagickImage(MagickColors.White, size.Width, size.Height) { Format = MagickFormat.Png })
                image.Write(path);
            File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-ages[i]));
            return path;
        }).ToArray();

        var items = AssetSmartFilterService.BuildIndex(paths, now, readPalette: false);

        Assert.Equal(["landscape", "portrait", "square"], Values("orientation").Order(StringComparer.Ordinal));
        Assert.Equal(Values("orientation").ToHashSet(), items.Select(item => item.Orientation).ToHashSet());
        Assert.Equal(Values("size").ToHashSet(), items.Select(item => item.DimensionBucket).ToHashSet());
        Assert.Equal(Values("date").ToHashSet(), items.Select(item => item.DateBucket).ToHashSet());

        static IEnumerable<string> Values(string id)
            => SmartCollectionRules.CreateFields().Single(field => field.Id == id).Choices.Select(choice => choice.Value).Where(value => value.Length > 0);
    }

    [Fact]
    public void Editor_CreatesRenamesDeletesAndBringsBackACollection()
        => WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var store = Path.Combine(temp.Path, "c.json");
            var viewModel = CreateViewModel(store, @"D:\Photos");
            Assert.False(viewModel.HasSelection);
            Assert.False(viewModel.DeleteCommand.CanExecute(null));

            viewModel.NewCommand.Execute(null);
            viewModel.NewCommand.Execute(null);
            Assert.Equal(
                [Strings.SmartCollectionsNew, Strings.SmartCollectionsNew + " 2", Strings.SmartRuleKindScreenshots, Strings.SmartRuleKindReceipts, Strings.SmartRuleKindDocuments, Strings.SmartCollectionOnThisDay],
                viewModel.Collections.Select(item => item.Name));
            Assert.Equal(@"D:\Photos", Row(viewModel, "folders").Value);

            viewModel.Name = " Birds ";
            Row(viewModel, "tags").Value = "bird, winter";
            Row(viewModel, "min-rating").Value = "4";
            Assert.Equal("Birds", viewModel.Name);
            Assert.Equal("Folders: Photos, Lowest rating: 4 stars, Tags: bird, winter", viewModel.Selected!.Summary);
            var saved = new SmartCollectionService(store).Collections.Single(collection => collection.Name == "Birds");
            Assert.Equal(["bird", "winter"], saved.Criteria.RequiredTags);
            Assert.Equal(4, saved.Criteria.MinRating);

            viewModel.Name = Strings.SmartCollectionsNew;
            Assert.Equal("Birds", viewModel.Name);
            Assert.Equal(ToolStatusTone.Warning, viewModel.StatusTone);
            viewModel.Name = " ";
            Assert.Equal(Strings.SmartCollectionsNameNeeded, viewModel.StatusText);

            viewModel.DeleteCommand.Execute(null);
            Assert.Equal(Strings.SmartCollectionsNew, viewModel.Name);
            Assert.DoesNotContain(new SmartCollectionService(store).Collections, collection => collection.Name == "Birds");

            viewModel.UndoDeleteCommand.Execute(null);
            Assert.Equal("Birds", viewModel.Name);
            Assert.Equal("bird, winter", Row(viewModel, "tags").Value);
            Assert.False(viewModel.CanUndoDelete);
            Assert.Equal(2, new SmartCollectionService(store).Collections.Count);
            return Task.CompletedTask;
        });

    [Fact]
    public void Editor_SaysWhenAChangeCouldNotBeSaved()
        => WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            // A folder with the store's name can't be replaced by a file.
            var viewModel = CreateViewModel(Directory.CreateDirectory(Path.Combine(temp.Path, "c.json")).FullName, null);

            viewModel.Create();

            Assert.Equal(Strings.SmartCollectionsNotSaved, viewModel.StatusText);
            Assert.Equal(ToolStatusTone.Error, viewModel.StatusTone);
            return Task.CompletedTask;
        });

    [Fact]
    public void Editor_KeepsValuesItHasNoChoiceFor()
        => WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var store = temp.WriteFile("c.json", """
                { "collections": [ null, { "name": "By hand", "criteria": { "orientation": "Unknown", "dateBucket": "TODAY", "semanticText": "red kite" } } ] }
                """);
            var viewModel = CreateViewModel(store, null);

            Assert.Equal("By hand", viewModel.Name);
            Assert.Equal("Unknown", Row(viewModel, "orientation").Value);
            Assert.Equal("today", Row(viewModel, "date").Value);
            Row(viewModel, "duplicates").IsOn = true;

            var criteria = Assert.Single(new SmartCollectionService(store).Collections).Criteria;
            Assert.Equal(("Unknown", true), (criteria.Orientation, criteria.DuplicatesOnly));
            // Search text never narrowed the results, so an old file still loads and the next save drops it.
            Assert.DoesNotContain("semanticText", File.ReadAllText(store), StringComparison.OrdinalIgnoreCase);
            return Task.CompletedTask;
        });

    [Fact]
    public void ShowPhotos_SearchesTheRuleFoldersAndSendsTheMatches()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
            var wide = WriteImage(photos, "wide.png", 40, 20);
            WriteImage(photos, "tall.png", 20, 40);
            var sent = new List<(string Name, IReadOnlyList<string> Paths)>();
            var folder = "";
            var viewModel = new SmartCollectionsViewModel(
                new SmartCollectionService(Path.Combine(temp.Path, "c.json")),
                openFolder: null,
                (name, paths) =>
                {
                    sent.Add((name, paths));
                    return Task.CompletedTask;
                },
                () => folder);
            viewModel.Create();
            await viewModel.ShowPhotosAsync();
            Assert.Equal(Strings.SmartCollectionsFolderNeeded, viewModel.StatusText);

            folder = photos + Path.DirectorySeparatorChar;
            viewModel.AddFolderCommand.Execute(Row(viewModel, "folders"));
            Row(viewModel, "orientation").Value = "landscape";
            await viewModel.ShowPhotosAsync();
            var match = Assert.Single(sent);
            Assert.Equal(Strings.SmartCollectionsNew, match.Name);
            Assert.Equal([wide], match.Paths);
            Assert.Equal("1 of 2 photos match.", viewModel.StatusText);

            Row(viewModel, "orientation").Value = "square";
            await viewModel.ShowPhotosAsync();
            Assert.Single(sent);
            Assert.Equal(ToolStatusTone.Warning, viewModel.StatusTone);
            Assert.True(viewModel.IsIdle);

            viewModel.ClearRuleCommand.Execute(Row(viewModel, "folders"));
            Assert.Equal("", Row(viewModel, "folders").Value);
        });

    [Fact]
    public void ShowPhotos_UsesTheOpenFolderWhenTheCollectionNamesNone()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var photo = WriteImage(temp.Path, "photo.png", 40, 20);
            var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
            service.Add("Everything", new SmartCollectionCriteria());
            IReadOnlyList<string>? sent = null;
            var viewModel = new SmartCollectionsViewModel(service, temp.Path, (_, paths) =>
            {
                sent = paths;
                return Task.CompletedTask;
            }, () => null);

            Assert.Equal(Strings.SmartCollectionsNoRules, viewModel.Selected!.Summary);
            await viewModel.ShowPhotosAsync();

            Assert.Equal([photo], sent);
        });

    [Fact]
    public void Window_GivesEveryRuleANamedInputAndStoresTextLeftInABox()
        => WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var store = Path.Combine(temp.Path, "c.json");
            var service = new SmartCollectionService(store);
            service.Add("Birds", new SmartCollectionCriteria(FolderRoots: [@"D:\Photos"], MinRating: 3, RequiredTags: ["bird"]));
            var window = new SmartCollectionsWindow(service, null, (_, _) => Task.CompletedTask, () => null);
            WindowThread.Arrange(window);

            Assert.Equal("Birds", window.NameTextBox.Text);
            Assert.Equal(Strings.SmartCollectionsReady, window.StatusText.Text);
            var inputs = WindowThread.Descendants<Control>(window.RulesList)
                .Where(control => control is TextBox or ComboBox or CheckBox)
                .ToDictionary(AutomationProperties.GetName, StringComparer.Ordinal);
            var rules = window.ViewModel.Rules;
            Assert.Equal(rules.Select(rule => rule.Label).Order(StringComparer.Ordinal), inputs.Keys.Order(StringComparer.Ordinal));
            Assert.All(rules, rule => Assert.True(inputs[rule.Label].ActualWidth > 0));
            Assert.Equal("3", ((Selector)inputs[Strings.SmartRuleMinRating]).SelectedValue);
            Assert.Equal("bird", ((TextBox)inputs[Strings.SmartRuleTags]).Text);

            ((Selector)inputs[Strings.SmartRuleOrientation]).SelectedValue = "square";
            ((ToggleButton)inputs[Strings.SmartRuleDuplicates]).IsChecked = true;
            var tags = (TextBox)inputs[Strings.SmartRuleTags];
            System.Windows.Input.FocusManager.SetFocusedElement(window, tags);
            tags.Text = "bird, kite";
            window.Close();

            var criteria = Assert.Single(new SmartCollectionService(store).Collections).Criteria;
            Assert.Equal("square", criteria.Orientation);
            Assert.True(criteria.DuplicatesOnly);
            Assert.Equal(["bird", "kite"], criteria.RequiredTags);
            Assert.Equal([@"D:\Photos"], criteria.FolderRoots);
            return Task.CompletedTask;
        });

    private static SmartCollectionsViewModel CreateViewModel(string store, string? openFolder)
        => new(new SmartCollectionService(store), openFolder, (_, _) => Task.CompletedTask, () => null);

    private static SmartRuleRow Row(SmartCollectionsViewModel viewModel, string id)
        => viewModel.Rules.Single(row => row.Id == id);

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Teal, width, height) { Format = MagickFormat.Png };
        image.Write(path);
        return path;
    }
}
