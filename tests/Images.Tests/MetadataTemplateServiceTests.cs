using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class MetadataTemplateServiceTests
{
    [Fact]
    public void Save_KeepsTheTemplateForTheNextStart()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "metadata-templates.json");
        var service = new MetadataTemplateService(path);

        var saved = service.Save(new MetadataTemplate(
            "  Studio  ",
            new Dictionary<MetadataField, string>
            {
                [MetadataField.Creator] = " Ana Lima ;  Ben Ross ",
                [MetadataField.Copyright] = "© 2026 Ana Lima",
                [MetadataField.Credit] = "   "
            },
            ReplaceExisting: true));

        Assert.NotNull(saved);
        var reloaded = Assert.Single(new MetadataTemplateService(path).Templates);
        Assert.Equal("Studio", reloaded.Name);
        Assert.True(reloaded.ReplaceExisting);
        Assert.Equal(
            new Dictionary<MetadataField, string>
            {
                [MetadataField.Creator] = "Ana Lima; Ben Ross",
                [MetadataField.Copyright] = "© 2026 Ana Lima"
            },
            reloaded.Fields);
    }

    [Fact]
    public void Save_SameNameReplacesTheTemplate_AndRemoveDeletesIt()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "metadata-templates.json");
        var service = new MetadataTemplateService(path);
        service.Save(new MetadataTemplate("Studio", new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Old" }));

        service.Save(new MetadataTemplate("studio", new Dictionary<MetadataField, string> { [MetadataField.Credit] = "New" }));

        Assert.Equal("New", Assert.Single(service.Templates).Fields[MetadataField.Credit]);
        Assert.True(service.Remove("STUDIO"));
        Assert.Empty(new MetadataTemplateService(path).Templates);
        Assert.False(service.Remove("Studio"));
    }

    [Fact]
    public void Save_WithoutANameOrAnyValue_KeepsNothing()
    {
        using var temp = TestDirectory.Create();
        var service = new MetadataTemplateService(Path.Combine(temp.Path, "metadata-templates.json"));

        Assert.Null(service.Save(new MetadataTemplate(" ", new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Lima Photo" })));
        Assert.Null(service.Save(new MetadataTemplate("Empty", new Dictionary<MetadataField, string> { [MetadataField.Credit] = " " })));
        Assert.Empty(service.Templates);
    }

    [Fact]
    public void Load_DamagedFile_StartsWithNoTemplates()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("metadata-templates.json", "{ not json");

        Assert.Empty(new MetadataTemplateService(path).Templates);
    }

    // V140-170: saving into a store that couldn't be read keeps the old file under a dated name
    // first, null entries are passed over, and a save that can't reach the disk says so.
    [Fact]
    public void Save_KeepsAnUnreadableStoreAside_SkipsNullEntries_AndReportsAFailedWrite()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("metadata-templates.json", "{ not json");
        var service = new MetadataTemplateService(path, () => new DateTime(2026, 12, 25, 9, 30, 0));

        Assert.NotNull(service.Save(new MetadataTemplate("Studio", new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Lima Photo" })));

        Assert.False(service.LastSaveFailed);
        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(temp.Path, "metadata-templates.unreadable-20261225-093000.json")));
        Assert.Equal("Studio", Assert.Single(new MetadataTemplateService(path).Templates).Name);

        var withNulls = File.ReadAllText(path).Replace("\"templates\": [", "\"templates\": [ null, { \"name\": \"No fields\" },", StringComparison.Ordinal);
        File.WriteAllText(path, withNulls);
        var reloaded = new MetadataTemplateService(path);
        Assert.Equal("Studio", Assert.Single(reloaded.Templates).Name);

        Directory.CreateDirectory(path + ".tmp");
        Assert.NotNull(reloaded.Save(new MetadataTemplate("Second", new Dictionary<MetadataField, string> { [MetadataField.Credit] = "Ben" })));
        Assert.True(reloaded.LastSaveFailed);
    }

    [Fact]
    public void Apply_WritesTheTemplateAsOneRecoveryGroup()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var paths = MetadataWriteServiceTests.MixedPhotos(photos, 5);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var writer = new MetadataWriteService(recovery, JpegMetadataRewriteTests.Backup(temp.Path));
        var template = new MetadataTemplate("Studio", MetadataWriteServiceTests.Everything);

        var result = MetadataTemplateService.Apply(template, paths, writer);

        var records = recovery.ListRestorableBatch(result.BatchId);
        Assert.Equal(5, records.Count);
        Assert.All(records, record => Assert.Equal(Images.Localization.Strings.Format(nameof(Images.Localization.Strings.MetadataTemplateRecoveryTitleFormat), "Studio"), record.Title));
    }
}
