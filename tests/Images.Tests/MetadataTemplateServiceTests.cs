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
