using System.IO;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

public sealed class ImportInboxServiceTests
{
    [Fact]
    public void BuildInbox_DetectsInboxAndDestinationDuplicates()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var first = WriteFile(source, "first.png", [1, 2, 3]);
        var second = WriteFile(source, "second.png", [1, 2, 3]);
        var unique = WriteFile(source, "unique.png", [9, 8, 7]);
        WriteFile(destination, "already.png", [1, 2, 3]);

        var result = new ImportInboxService().BuildInbox([source], destination);

        Assert.Equal(3, result.SourceCount);
        Assert.Equal(2, result.DuplicateCount);
        Assert.Equal(2, result.DestinationDuplicateCount);
        Assert.Contains(result.Items, item => item.Path == first && item.IsDuplicateInInbox && item.IsDuplicateInDestination);
        Assert.Contains(result.Items, item => item.Path == second && item.DuplicateCount == 2);
        Assert.Contains(result.Items, item => item.Path == unique && !item.IsDuplicate);
    }

    [Fact]
    public void BuildInbox_SkipsReparsePointDirectories()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var linkedTarget = Directory.CreateDirectory(Path.Combine(temp.Path, "linked-target")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var real = WriteFile(source, "real.png", [1, 2, 3]);
        WriteFile(linkedTarget, "linked.png", [4, 5, 6]);
        ReparsePointTestHelper.CreateDirectoryLinkOrSkip(Path.Combine(source, "linked"), linkedTarget);

        var result = new ImportInboxService().BuildInbox([source], destination);

        var item = Assert.Single(result.Items);
        Assert.Equal(real, item.Path);
        Assert.Equal(1, result.SourceCount);
    }

    [Fact]
    public void BuildInbox_SkipsDestinationReparsePointDirectories()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var linkedTarget = Directory.CreateDirectory(Path.Combine(temp.Path, "linked-target")).FullName;
        var imported = WriteFile(source, "incoming.png", [4, 5, 6]);
        WriteFile(linkedTarget, "outside-duplicate.png", [4, 5, 6]);
        ReparsePointTestHelper.CreateDirectoryLinkOrSkip(Path.Combine(destination, "linked"), linkedTarget);

        var result = new ImportInboxService().BuildInbox([source], destination);

        var item = Assert.Single(result.Items);
        Assert.Equal(imported, item.Path);
        Assert.False(item.IsDuplicateInDestination);
        Assert.Equal(0, result.DestinationDuplicateCount);
    }

    [Fact]
    public void Commit_CopiesFileWritesExpandedTagsAndRatingSidecar()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.png", [4, 5, 6]);
        var tagGraph = new TagGraphService(Path.Combine(temp.Path, "tag-graph.json"));
        Assert.True(tagGraph.AddAlias("ally", "person:Alice").Success);
        Assert.True(tagGraph.AddParent("person:alice", "people").Success);

        var result = new ImportInboxService(tagGraph).Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "ally", 4, StripGps: false, MoveOriginal: false)]);

        var move = Assert.Single(result.Imported);
        Assert.Empty(result.Failed);
        Assert.True(File.Exists(sourcePath));
        Assert.True(File.Exists(move.DestinationPath));

        var sidecar = XDocument.Load(move.DestinationPath + ".xmp");
        var tags = sidecar.Descendants()
            .Where(element => element.Name.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase))
            .Select(element => element.Value)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.Equal(["people", "person:alice"], tags);
        Assert.Contains(
            sidecar.Descendants().Attributes(),
            attribute => attribute.Name.LocalName.Equals("Rating", StringComparison.OrdinalIgnoreCase) && attribute.Value == "4");
    }

    [Fact]
    public void Commit_MoveOriginalResolvesDestinationCollision()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.png", [1, 1, 1]);
        WriteFile(destination, "photo.png", [2, 2, 2]);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "", null, StripGps: false, MoveOriginal: true)]);

        var move = Assert.Single(result.Imported);
        Assert.Empty(result.Failed);
        Assert.False(File.Exists(sourcePath));
        Assert.EndsWith("photo (2).png", move.DestinationPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(move.DestinationPath));
    }

    [Fact]
    public void Commit_CorruptExistingRatingSidecarFailsOneImportAndContinuesBatch()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var corruptSourcePath = WriteFile(source, "corrupt-sidecar.png", [1, 2, 3]);
        var goodSourcePath = WriteFile(source, "good.png", [4, 5, 6]);
        var corruptDestinationPath = Path.Combine(destination, "corrupt-sidecar.png");
        File.WriteAllText(corruptDestinationPath + ".xmp", "<x:xmpmeta><rdf:RDF>");

        var result = new ImportInboxService().Commit(
        [
            new ImportInboxCommitRequest(corruptSourcePath, destination, "", 5, StripGps: false, MoveOriginal: true),
            new ImportInboxCommitRequest(goodSourcePath, destination, "", 4, StripGps: false, MoveOriginal: true)
        ]);

        var move = Assert.Single(result.Imported);
        Assert.Equal(goodSourcePath, move.SourcePath);
        Assert.True(move.MovedOriginal);
        Assert.False(File.Exists(goodSourcePath));
        Assert.True(File.Exists(move.DestinationPath));

        var failure = Assert.Single(result.Failed);
        Assert.Equal(corruptSourcePath, failure.Path);
        Assert.Contains("undeclared prefix", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(corruptSourcePath));
        Assert.False(File.Exists(corruptDestinationPath));
    }

    [Fact]
    public void Commit_TagExportFailureReportsFailureAndPreservesExistingDestinationSidecar()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.png", [1, 2, 3]);
        var destinationPath = Path.Combine(destination, "photo.png");
        var sidecarPath = destinationPath + ".xmp";
        const string corruptSidecar = "<x:xmpmeta><rdf:RDF>";
        File.WriteAllText(sidecarPath, corruptSidecar);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "person:Alice", null, StripGps: false, MoveOriginal: false)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("Sidecar", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(destinationPath));
        Assert.Equal(corruptSidecar, File.ReadAllText(sidecarPath));
    }

    [Fact]
    public void Commit_OversizedExistingSidecarFailsBeforeEditsAndRollsBackTransfer()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.png", [1, 2, 3]);
        var destinationPath = Path.Combine(destination, "photo.png");
        var sidecarPath = destinationPath + ".xmp";
        var oversizedSidecar = new byte[(int)ImportInboxService.MaxSidecarRollbackBytes + 1];
        oversizedSidecar[0] = 1;
        oversizedSidecar[^1] = 2;
        File.WriteAllBytes(sidecarPath, oversizedSidecar);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "person:Alice", null, StripGps: false, MoveOriginal: false)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("rollback snapshot limit", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(destinationPath));
        Assert.Equal(oversizedSidecar.Length, new FileInfo(sidecarPath).Length);
    }

    [Fact]
    public void Commit_InPlaceFailureRollsBackWrittenTagSidecar()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var sourcePath = WriteFile(source, "photo.gif", [1, 2, 3]);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, source, "person:Alice", null, StripGps: true, MoveOriginal: false)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("GPS metadata", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(sourcePath + ".xmp"));
    }

    [Fact]
    public void Commit_CopyWithGpsStripFailureReportsFailureAndDeletesDestinationCopy()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.jpg", [1, 2, 3]);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "", null, StripGps: true, MoveOriginal: false)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("GPS metadata", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(Path.Combine(destination, "photo.jpg")));
    }

    [Fact]
    public void Commit_MoveWithGpsStripFailureReportsFailureAndRestoresOriginal()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.jpg", [1, 2, 3]);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "", null, StripGps: true, MoveOriginal: true)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("GPS metadata", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(Path.Combine(destination, "photo.jpg")));
    }

    [Fact]
    public void RollBackMovedOriginal_RestoresToUniqueSiblingWhenSourceSlotIsReoccupied()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;

        // Simulate the race: the moved original is sitting at the import destination while a
        // different file has re-occupied the original source path.
        var sourcePath = WriteFile(source, "photo.jpg", [9, 9, 9]);
        var destinationPath = WriteFile(destination, "photo.jpg", [1, 2, 3]);

        var recovered = ImportInboxService.RollBackMovedOriginalForTests(sourcePath, destinationPath);

        Assert.NotNull(recovered);
        Assert.Equal(Path.Combine(source, "photo (recovered).jpg"), recovered);
        Assert.True(File.Exists(recovered));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(recovered!));
        // The moved original is never stranded at the destination, and the re-occupying file is untouched.
        Assert.False(File.Exists(destinationPath));
        Assert.Equal([9, 9, 9], File.ReadAllBytes(sourcePath));
    }

    [Fact]
    public void RollBackMovedOriginal_RestoresToSourceWhenSlotIsFree()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = Path.Combine(source, "photo.jpg");
        var destinationPath = WriteFile(destination, "photo.jpg", [1, 2, 3]);

        var recovered = ImportInboxService.RollBackMovedOriginalForTests(sourcePath, destinationPath);

        Assert.Null(recovered);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(destinationPath));
    }

    [Fact]
    public void Commit_CopyWithGpsStripPreviewReadFailureReportsFailureAndDeletesDestinationCopy()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = WriteFile(source, "photo.gif", [1, 2, 3]);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "", null, StripGps: true, MoveOriginal: false)]);

        Assert.Empty(result.Imported);
        var failure = Assert.Single(result.Failed);
        Assert.Equal(sourcePath, failure.Path);
        Assert.Contains("GPS metadata", failure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(sourcePath));
        Assert.False(File.Exists(Path.Combine(destination, "photo.gif")));
    }

    [Theory]
    [InlineData("a.gif")]
    [InlineData("a.webp")]
    [InlineData("a.tif")]
    public void Commit_WithGpsStrip_KeepsEveryFrame(string name)
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        var sourcePath = MultiFrameSamples.Write(source, name);

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(sourcePath, destination, "", null, StripGps: true, MoveOriginal: false)]);

        Assert.Empty(result.Failed);
        var imported = Assert.Single(result.Imported).DestinationPath;
        Assert.False(MultiFrameSamples.HasLocation(imported));
        Assert.Equal(MultiFrameSamples.ReadTimeline(sourcePath), MultiFrameSamples.ReadTimeline(imported));
    }

    [Fact]
    public void Commit_WithGpsStrip_ImportsOnlyWhatIsClean()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        // Neither is a real PDF. Import must look for a location without rendering the document.
        var clean = WriteFile(source, "clean.pdf", [.. "%PDF-1.7 nothing here"u8]);
        var located = WriteFile(source, "located.pdf", [.. "%PDF-1.7 exif:GPSLatitude"u8]);
        var animated = MultiFrameSamples.WriteAnimatedPng(source, "moving.png");

        var result = new ImportInboxService().Commit(
            new[] { clean, located, animated }.Select(path =>
                new ImportInboxCommitRequest(path, destination, "", null, StripGps: true, MoveOriginal: false)));

        Assert.Equal(clean, Assert.Single(result.Imported).SourcePath);
        Assert.Equal([located, animated], result.Failed.Select(failure => failure.Path));
        Assert.All(result.Failed, failure => Assert.Contains("location metadata", failure.Error));
        Assert.Equal([Path.Combine(destination, "clean.pdf")], Directory.GetFiles(destination));
        Assert.True(File.Exists(located));
    }

    private static string WriteFile(string folder, string name, byte[] bytes)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Commit_MoveOriginal_TakesBothSidecarForms()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "card")).FullName;
        var destination = Path.Combine(temp.Path, "library");
        var photo = Path.Combine(source, "DSC1.jpg");
        File.WriteAllText(photo, "jpeg");
        File.WriteAllText(photo + ".xmp", "full");
        File.WriteAllText(Path.Combine(source, "DSC1.xmp"), "stem");

        var result = new ImportInboxService().Commit(
            [new ImportInboxCommitRequest(photo, destination, "", null, StripGps: false, MoveOriginal: true)]);

        Assert.Equal(1, result.ImportedCount);
        Assert.Empty(Directory.EnumerateFiles(source));
        Assert.Equal("full", File.ReadAllText(Path.Combine(destination, "DSC1.jpg.xmp")));
        Assert.Equal("stem", File.ReadAllText(Path.Combine(destination, "DSC1.xmp")));
    }
}
