using System.IO;
using ImageMagick;
using Images.Services;
using Microsoft.Data.Sqlite;

namespace Images.Tests;

[Collection("TimingSensitive")]
public sealed class SemanticSearchServiceTests
{
    [Fact]
    public void Rebuild_IndexesCatalogAssetsAndSearchesByLocalEmbedding()
    {
        using var temp = TestDirectory.Create();
        var sunset = WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        WriteImage(temp.Path, "receipt-paper-scan.png", 8, 16);
        var service = CreateService(temp.Path);

        var result = service.Rebuild([temp.Path]);
        var matches = service.Search("sunset water", limit: 5);

        Assert.Equal(2, result.IndexedCount);
        Assert.NotEmpty(matches);
        Assert.Equal(Path.GetFullPath(sunset), matches[0].SourcePath);
        Assert.True(matches[0].Score > 0);
    }

    [Fact]
    public void Search_RepeatQueryOnUnchangedIndex_DoesNotReReadVectorsFromDisk()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        WriteImage(temp.Path, "receipt-paper-scan.png", 8, 16);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);
        // A rebuild reads what the index held, so it can skip photos that haven't changed.
        var loadsAfterRebuild = service.CacheLoadCountForTests;

        var first = service.Search("sunset water", limit: 5);
        var loadsAfterFirst = service.CacheLoadCountForTests;
        var second = service.Search("receipt paper", limit: 5);

        // The second query on the unchanged index reuses the cached vectors: no extra DB load.
        Assert.Equal(loadsAfterRebuild + 1, loadsAfterFirst);
        Assert.Equal(loadsAfterFirst, service.CacheLoadCountForTests);
        Assert.NotEmpty(first);
        Assert.NotEmpty(second);
    }

    [Fact]
    public void Search_AfterRebuild_ReloadsVectorCache()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);
        service.Search("sunset", limit: 5);
        var loadsBefore = service.CacheLoadCountForTests;

        service.Rebuild([temp.Path]);
        service.Search("sunset", limit: 5);

        // A Rebuild bumps the index generation, so the next search reloads rather than serving stale vectors.
        Assert.Equal(loadsBefore + 1, service.CacheLoadCountForTests);
    }

    [Fact]
    public void Search_AppliesFolderFilter()
    {
        using var temp = TestDirectory.Create();
        var keepFolder = Directory.CreateDirectory(Path.Combine(temp.Path, "keep")).FullName;
        var otherFolder = Directory.CreateDirectory(Path.Combine(temp.Path, "other")).FullName;
        var expected = WriteImage(keepFolder, "dog-portrait.png", 8, 16);
        WriteImage(otherFolder, "dog-landscape.png", 16, 8);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);

        var matches = service.Search("dog", folderFilter: keepFolder);

        var match = Assert.Single(matches);
        Assert.Equal(Path.GetFullPath(expected), match.SourcePath);
    }

    [Fact]
    public void Search_DeterministicFallbackRanksDocumentQuery()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        var receipt = WriteImage(temp.Path, "receipt-paper-scan.png", 8, 16);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);

        var matches = service.Search("document receipt", limit: 2);

        Assert.NotEmpty(matches);
        Assert.Equal(Path.GetFullPath(receipt), matches[0].SourcePath);
    }

    [Fact]
    public void Search_HonorsCandidateCeiling()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "dog-one.png", 16, 8);
        WriteImage(temp.Path, "dog-two.png", 16, 8);
        WriteImage(temp.Path, "dog-three.png", 16, 8);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);

        var exhaustive = service.Search("dog", limit: 50);
        var bounded = service.Search("dog", limit: 50, maxCandidates: 1);

        // Below the ceiling the scan is exhaustive; the ceiling caps how many candidates are scored.
        Assert.True(exhaustive.Count >= 2);
        Assert.True(bounded.Count <= 1);
    }

    [Fact]
    public void GetStatus_WhenClipProviderFallsBack_ReportsReason()
    {
        using var temp = TestDirectory.Create();
        var service = new SemanticSearchService(
            Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(Path.Combine(temp.Path, "catalog.db")),
            clock: () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero),
            clipProviderFactory: () => (null, "CLIP fixture unavailable."));

        var status = service.GetStatus();

        Assert.Equal("deterministic-local-metadata", status.ProviderId);
        Assert.Equal("CLIP fixture unavailable.", status.ProviderFallbackReason);
        Assert.Contains("Deterministic local metadata", status.ProviderStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void Rebuild_WhenCanceledKeepsPreviousSemanticIndexUsable()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => service.Rebuild([temp.Path], cts.Token));

        Assert.NotEmpty(service.Search("sunset water"));
    }

    [Fact]
    public void Rebuild_WithALibraryFolderOffline_KeepsThatFolderItsRowsAndItsVectors()
    {
        using var temp = TestDirectory.Create();
        var home = Directory.CreateDirectory(Path.Combine(temp.Path, "home")).FullName;
        var usb = Directory.CreateDirectory(Path.Combine(temp.Path, "usb")).FullName;
        WriteImage(home, "receipt-paper-scan.png", 8, 16);
        var sunset = WriteImage(usb, "sunset-over-water.png", 16, 8);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var service = new SemanticSearchService(Path.Combine(temp.Path, "semantic-index.db"), catalog);
        service.Rebuild([home, usb]);

        // The drive is unplugged while the index is built again.
        var away = Path.Combine(temp.Path, "unplugged");
        Directory.Move(usb, away);
        var result = service.Rebuild([home, usb]);
        Directory.Move(away, usb);

        Assert.Contains(catalog.GetRoots(), root => string.Equals(root.RootPath, usb, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, result.IndexedCount);
        Assert.Contains(service.Search("sunset water", limit: 5), match => match.SourcePath == Path.GetFullPath(sunset));
        Assert.DoesNotContain(
            service.Rebuild([home, Path.Combine(temp.Path, "never-a-library-folder")]).Roots,
            root => root.EndsWith("never-a-library-folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Rebuild_EmbedsOnlyWhatChanged_AndAPhotoThatFailsKeepsItsRow()
    {
        using var temp = TestDirectory.Create();
        var sunset = WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        WriteImage(temp.Path, "receipt-paper-scan.png", 8, 16);
        var embedder = new CountingImageEmbedder();
        var service = new SemanticSearchService(
            Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(Path.Combine(temp.Path, "catalog.db")),
            embedder);
        service.Rebuild([temp.Path]);
        embedder.ImageCalls = 0;

        var unchanged = service.Rebuild([temp.Path]);
        Assert.Equal(0, embedder.ImageCalls);
        Assert.Equal(2, unchanged.IndexedCount);
        Assert.Equal(0, unchanged.FailedCount);

        // The photo changes on disk, and this time the model can't read it.
        WriteImage(temp.Path, "sunset-over-water.png", 20, 10);
        embedder.FailFor = Path.GetFullPath(sunset);
        var failed = service.Rebuild([temp.Path]);

        Assert.Equal(1, embedder.ImageCalls);
        Assert.Equal(1, failed.FailedCount);
        Assert.Equal(2, failed.IndexedCount);
        Assert.Contains(service.Search("sunset water", limit: 5), match => match.SourcePath == Path.GetFullPath(sunset));
    }

    [Fact]
    public void Clear_RemovesIndexedRows()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        var service = CreateService(temp.Path);
        service.Rebuild([temp.Path]);

        service.Clear();

        Assert.Empty(service.Search("sunset water"));
        Assert.Equal(0, service.GetStatus().IndexedCount);
    }

    [Fact]
    public void Search_WhenTextEmbeddingFails_ReturnsEmptyMatches()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "sunset-over-water.png", 16, 8);
        var service = new SemanticSearchService(
            Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(Path.Combine(temp.Path, "catalog.db")),
            new ThrowingTextEmbeddingProvider(),
            clock: () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero));
        service.Rebuild([temp.Path]);

        var matches = service.Search("sunset");

        Assert.Empty(matches);
    }

    [Fact]
    public void ConnectionString_UsesPrivateCacheForWalConcurrency()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(temp.Path);

        var builder = new SqliteConnectionStringBuilder(service.ConnectionStringForTests);

        Assert.Equal(SqliteCacheMode.Private, builder.Cache);
    }

    [Fact]
    public void SearchSimilar_UsesTheStoredVectorAndEmbedsAnUnindexedPhotoOnce()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(temp.Path, "other")).FullName;
        var sunset = WriteImage(photos, "sunset-over-water.png", 16, 8);
        var sunsetAgain = WriteImage(photos, "sunset-over-water-again.png", 16, 8);
        WriteImage(photos, "receipt-paper-scan.png", 8, 16);
        var unindexed = WriteImage(other, "sunset-over-water-later.png", 16, 8);
        var embedder = new CountingImageEmbedder();
        var service = new SemanticSearchService(
            Path.Combine(temp.Path, "semantic-index.db"),
            new CatalogService(Path.Combine(temp.Path, "catalog.db")),
            embedder);
        service.Rebuild([photos]);
        embedder.ImageCalls = 0;

        var indexed = service.SearchSimilar(sunset, limit: 5);
        Assert.NotNull(indexed);
        Assert.Equal(0, embedder.ImageCalls);
        Assert.DoesNotContain(indexed, match => match.SourcePath == Path.GetFullPath(sunset));
        Assert.Equal(Path.GetFullPath(sunsetAgain), indexed[0].SourcePath);
        Assert.Single(service.SearchSimilar(sunset, limit: 5, maxCandidates: 1)!);

        var first = service.SearchSimilar(unindexed, limit: 5);
        var second = service.SearchSimilar(unindexed, limit: 5);
        Assert.Equal(1, embedder.ImageCalls);
        Assert.NotNull(first);
        Assert.DoesNotContain(first, match => match.SourcePath == Path.GetFullPath(unindexed));
        Assert.Equal(first.Select(match => match.SourcePath), second!.Select(match => match.SourcePath));

        Assert.Null(service.SearchSimilar(Path.Combine(other, "missing.png")));
    }

    private sealed class CountingImageEmbedder : ISemanticEmbeddingProvider
    {
        private readonly DeterministicSemanticEmbeddingProvider _inner = new();
        public int ImageCalls { get; set; }
        public string? FailFor { get; set; }
        public string ProviderId => _inner.ProviderId;
        public string ModelId => _inner.ModelId;
        public int Dimensions => _inner.Dimensions;
        public string StatusText => _inner.StatusText;
        public IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input)
        {
            ImageCalls++;
            if (string.Equals(input.Asset.SourcePath, FailFor, StringComparison.OrdinalIgnoreCase))
                throw new IOException("the model could not read the photo");
            return _inner.EmbedImage(input);
        }
        public IReadOnlyList<float> EmbedText(string query) => _inner.EmbedText(query);
        public string DescribeAsset(CatalogAssetRecord asset) => _inner.DescribeAsset(asset);
    }

    private static SemanticSearchService CreateService(string root)
    {
        var catalog = new CatalogService(Path.Combine(root, "catalog.db"));
        return new SemanticSearchService(
            Path.Combine(root, "semantic-index.db"),
            catalog,
            clock: () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero));
    }

    private static string WriteImage(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Red, width, height)
        {
            Format = MagickFormat.Png
        };
        image.Write(path);
        return path;
    }

    private sealed class ThrowingTextEmbeddingProvider : ISemanticEmbeddingProvider
    {
        public string ProviderId => "throwing-text";
        public string ModelId => "test";
        public int Dimensions => 2;
        public string StatusText => "Test provider";

        public IReadOnlyList<float> EmbedImage(SemanticAssetEmbeddingInput input) => [1.0f, 0.0f];

        public IReadOnlyList<float> EmbedText(string query)
            => throw new InvalidOperationException("text embedding failed");

        public string DescribeAsset(CatalogAssetRecord asset) => Path.GetFileName(asset.SourcePath);
    }
}
