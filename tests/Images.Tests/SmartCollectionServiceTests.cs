using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class SmartCollectionServiceTests
{
    [Fact]
    public void Add_CreatesAndPersists()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "collections.json");
        var service = new SmartCollectionService(path);

        var added = service.Add("Landscape Photos", new SmartCollectionCriteria(
            Orientation: "landscape",
            MinRating: 3));

        Assert.True(added);
        Assert.Single(service.Collections);
        Assert.Equal("Landscape Photos", service.Collections[0].Name);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Add_RejectsDuplicateName()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Test", new SmartCollectionCriteria());
        Assert.False(service.Add("test", new SmartCollectionCriteria()));
    }

    [Fact]
    public void Remove_DeletesCollection()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Remove Me", new SmartCollectionCriteria());

        Assert.True(service.Remove("remove me"));
        Assert.Empty(service.Collections);
    }

    [Fact]
    public void Rename_UpdatesName()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Old", new SmartCollectionCriteria());

        Assert.True(service.Rename("Old", "New"));
        Assert.Equal("New", service.Collections[0].Name);
    }

    [Fact]
    public void MoveUp_ReordersCollections()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("A", new SmartCollectionCriteria());
        service.Add("B", new SmartCollectionCriteria());

        service.MoveUp(1);

        Assert.Equal("B", service.Collections[0].Name);
        Assert.Equal("A", service.Collections[1].Name);
    }

    [Fact]
    public void Apply_FiltersByCriteria()
    {
        using var temp = TestDirectory.Create();
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Rated", new SmartCollectionCriteria(MinRating: 4));

        var items = new[]
        {
            CreateItem("a.jpg", rating: 5),
            CreateItem("b.jpg", rating: 2),
            CreateItem("c.jpg", rating: 4),
        };

        var result = service.Apply("Rated", items);

        Assert.Equal(2, result.Count);
        Assert.All(result, item => Assert.True(item.Rating >= 4));
    }

    [Fact]
    public void Criteria_MatchesOrientation()
    {
        var criteria = new SmartCollectionCriteria(Orientation: "landscape");
        Assert.True(criteria.Matches(CreateItem("wide.jpg", orientation: "landscape")));
        Assert.False(criteria.Matches(CreateItem("tall.jpg", orientation: "portrait")));
    }

    [Fact]
    public void Criteria_MatchesTags()
    {
        var criteria = new SmartCollectionCriteria(RequiredTags: ["vacation"]);
        Assert.True(criteria.Matches(CreateItem("beach.jpg", tags: ["vacation", "beach"])));
        Assert.False(criteria.Matches(CreateItem("work.jpg", tags: ["office"])));
    }

    [Fact]
    public void Criteria_MatchesDuplicatesOnly()
    {
        var criteria = new SmartCollectionCriteria(DuplicatesOnly: true);
        Assert.True(criteria.Matches(CreateItem("dup.jpg", isDuplicate: true)));
        Assert.False(criteria.Matches(CreateItem("unique.jpg", isDuplicate: false)));
    }

    [Fact]
    public void Load_RestoresPersistedCollections()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var service1 = new SmartCollectionService(path);
        service1.Add("Persisted", new SmartCollectionCriteria(MinRating: 3));

        var service2 = new SmartCollectionService(path);
        Assert.Single(service2.Collections);
        Assert.Equal("Persisted", service2.Collections[0].Name);
        Assert.Equal(3, service2.Collections[0].Criteria.MinRating);
    }

    [Fact]
    public void Load_WhenStoreExceedsStateLimit_DegradesToEmptyCollection()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "collections.json");
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.SetLength(BoundedTextFileReader.MaxServiceStateBytes + 1L);

        var service = new SmartCollectionService(path);

        Assert.Empty(service.Collections);
    }

    [Fact]
    public void Add_UsesGuidTempFileAndLeavesFixedTempUntouched()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var fixedTemp = path + ".tmp";
        File.WriteAllText(fixedTemp, "sentinel");
        var service = new SmartCollectionService(path);

        Assert.True(service.Add("Persisted", new SmartCollectionCriteria(MinRating: 3)));

        Assert.Equal("sentinel", File.ReadAllText(fixedTemp));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "c.json.*.tmp"));
    }

    [Fact]
    public void Criteria_SummaryDescribesFilters()
    {
        var criteria = new SmartCollectionCriteria(
            MinRating: 4,
            Orientation: "landscape",
            RequiredTags: ["vacation"]);
        var summary = criteria.ToSummary();

        Assert.Contains("rating", summary);
        Assert.Contains("landscape", summary);
        Assert.Contains("1 tag", summary);
    }

    private static AssetSmartFilterItem CreateItem(
        string fileName,
        int? rating = null,
        string orientation = "landscape",
        IReadOnlyList<string>? tags = null,
        bool isDuplicate = false)
    {
        return new AssetSmartFilterItem(
            Path: $@"C:\photos\{fileName}",
            FileName: fileName,
            Folder: @"C:\photos",
            Extension: Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant(),
            Format: "JPG",
            Length: 1024,
            ModifiedUtc: DateTimeOffset.UtcNow,
            Width: orientation == "landscape" ? 1920 : 1080,
            Height: orientation == "landscape" ? 1080 : 1920,
            Orientation: orientation,
            DimensionBucket: "HD",
            DateBucket: "This week",
            IsDuplicate: isDuplicate,
            Rating: rating,
            Tags: tags ?? [],
            Palette: "warm");
    }

    [Fact]
    public void Update_RenamesAndReplacesTheRulesButNeverTakesAnotherName()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "c.json");
        var service = new SmartCollectionService(path);
        service.Add("Birds", new SmartCollectionCriteria());
        service.Add("Trips", new SmartCollectionCriteria());

        Assert.True(service.Update("Birds", " birds ", new SmartCollectionCriteria(MinRating: 4)));
        Assert.False(service.Update("birds", "TRIPS", new SmartCollectionCriteria()));
        Assert.False(service.Update("birds", "  ", new SmartCollectionCriteria()));
        Assert.False(service.Update("missing", "New", new SmartCollectionCriteria()));

        var reloaded = new SmartCollectionService(path).Collections;
        Assert.Equal(["birds", "Trips"], reloaded.Select(collection => collection.Name));
        Assert.Equal(4, reloaded[0].Criteria.MinRating);
    }

    [Fact]
    public void Find_SearchesTheFoldersAndEverythingBelowThem()
    {
        using var temp = TestDirectory.Create();
        var nested = Directory.CreateDirectory(Path.Combine(temp.Path, "2026", "July")).FullName;
        var wide = WriteImage(temp.Path, "wide.png", 40, 20);
        WriteImage(temp.Path, "tall.png", 20, 40);
        var nestedWide = WriteImage(nested, "wide too.png", 60, 20);
        File.WriteAllText(Path.Combine(temp.Path, "notes.txt"), "not a photo");
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Wide", new SmartCollectionCriteria(Orientation: "landscape"));

        var matches = service.Find("Wide", [temp.Path, Path.Combine(temp.Path, "gone")]);

        Assert.Equal([nestedWide, wide], matches.Paths);
        Assert.Equal(3, matches.SearchedCount);
        Assert.Equal([Path.Combine(temp.Path, "gone")], matches.UnreadFolders);
        Assert.Empty(service.Find("No such collection", [temp.Path]).Paths);
    }

    [Fact]
    public void Find_ComparesFilesOnlyWhenTheRuleAsksForCopies()
    {
        using var temp = TestDirectory.Create();
        var original = WriteImage(temp.Path, "a.png", 40, 20);
        var copy = Path.Combine(temp.Path, "b.png");
        File.Copy(original, copy);
        WriteImage(temp.Path, "c.png", 20, 40);
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("Copies", new SmartCollectionCriteria(DuplicatesOnly: true));

        Assert.Equal([original, copy], service.Find("Copies", [temp.Path]).Paths);
    }

    [Fact]
    public void Find_StopsWhenCanceled()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "a.png", 40, 20);
        var service = new SmartCollectionService(Path.Combine(temp.Path, "c.json"));
        service.Add("All", new SmartCollectionCriteria());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        Assert.Throws<OperationCanceledException>(() => service.Find("All", [temp.Path], cancellationToken: canceled.Token));
    }

    [Fact]
    public void Save_KeepsAFileItCouldNotReadInsteadOfReplacingIt()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("c.json", "{ \"collections\": [ { \"name\": \"Years of work\", ");
        var service = new SmartCollectionService(path);
        Assert.Empty(service.Collections);

        Assert.True(service.Add("New", new SmartCollectionCriteria()));
        Assert.True(service.Add("Newer", new SmartCollectionCriteria()));

        var kept = Assert.Single(Directory.GetFiles(temp.Path, "c.json.corrupt-*"));
        Assert.Contains("Years of work", File.ReadAllText(kept), StringComparison.Ordinal);
        Assert.Equal(2, new SmartCollectionService(path).Collections.Count);
        Assert.False(service.SaveFailed);
    }

    [Fact]
    public void Save_SaysWhenTheFileCannotBeWritten()
    {
        using var temp = TestDirectory.Create();
        // A folder with the store's name can't be replaced by a file.
        var path = Directory.CreateDirectory(Path.Combine(temp.Path, "c.json")).FullName;
        var service = new SmartCollectionService(path);

        Assert.True(service.Add("New", new SmartCollectionCriteria()));

        Assert.True(service.SaveFailed);
        Assert.Single(service.Collections);
    }

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Teal, width, height) { Format = ImageMagick.MagickFormat.Png };
        image.Write(path);
        return path;
    }
}
