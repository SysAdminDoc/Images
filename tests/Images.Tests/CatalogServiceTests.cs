using System.IO;
using ImageMagick;
using Images.Services;
using Microsoft.Data.Sqlite;

namespace Images.Tests;

public sealed class CatalogServiceTests
{
    [Fact]
    public void Rebuild_IndexesImageMetadataFingerprintAndSidecarState()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 16, 8);
        File.WriteAllText(
            source + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/">
              <rdf:RDF>
                <rdf:Description xmp:Rating="4">
                  <dc:subject>
                    <rdf:Bag>
                      <rdf:li>project:Images</rdf:li>
                      <rdf:li>Needs Review</rdf:li>
                    </rdf:Bag>
                  </dc:subject>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        var asset = Assert.Single(result.Assets);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(Path.GetFullPath(source), asset.SourcePath);
        Assert.Equal(64, asset.Fingerprint.Length);
        Assert.Equal(16, asset.Width);
        Assert.Equal(8, asset.Height);
        Assert.Equal("PNG", asset.Format);
        Assert.Equal(4, asset.Rating);
        Assert.Contains("project:images", asset.Tags);
        Assert.Contains("needs-review", asset.Tags);
        Assert.Equal(source + ".xmp", asset.SidecarPath);

        var stored = service.GetByPath(source);
        Assert.NotNull(stored);
        Assert.Equal(asset.Fingerprint, stored.Fingerprint);
        Assert.Equal(asset.Tags, stored.Tags);
    }

    // V140-380: a sidecar another program holds open mid-scan used to read as "no rating, no tags".
    [Fact]
    public void Rebuild_KeepsStoredMarks_WhileTheSidecarCantBeRead_AndClearsThemOnceItReadsEmpty()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "photo.png", 8, 8);
        var sidecar = source + ".xmp";
        WriteSidecar("""<rdf:Description xmp:Rating="4"><dc:subject><rdf:Bag><rdf:li>trip</rdf:li></rdf:Bag></dc:subject></rdf:Description>""", 0);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        WriteSidecar("""<rdf:Description xmp:Rating="2"><dc:subject><rdf:Bag><rdf:li>home</rdf:li></rdf:Bag></dc:subject></rdf:Description>""", 1);
        using (new FileStream(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var held = Assert.Single(service.Rebuild([temp.Path]).Assets);
            Assert.Equal(4, held.Rating);
            Assert.Equal(new[] { "trip" }, held.Tags);
            Assert.False(service.RefreshSidecar(source));
            Assert.Equal(4, service.GetByPath(source)!.Rating);
        }

        // The sidecar time stayed at the old read, so the next scan reads it again.
        var reread = Assert.Single(service.Rebuild([temp.Path]).Assets);
        Assert.Equal(2, reread.Rating);
        Assert.Equal(new[] { "home" }, reread.Tags);

        WriteSidecar("<rdf:Description/>", 2);
        var cleared = Assert.Single(service.Rebuild([temp.Path]).Assets);
        Assert.Null(cleared.Rating);
        Assert.Empty(cleared.Tags);

        void WriteSidecar(string description, int minutes)
        {
            File.WriteAllText(sidecar, $"""
                <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/">
                  <rdf:RDF>{description}</rdf:RDF>
                </x:xmpmeta>
                """);
            // Sidecar times are compared to the second, so each write gets its own minute.
            File.SetLastWriteTimeUtc(sidecar, new DateTime(2026, 6, 1, 12, minutes, 0, DateTimeKind.Utc));
        }
    }

    [Fact]
    public void Search_LeavesOutAWordWithADash_AndSearchesALoneDashOrDoubleDashAsWritten()
    {
        using var temp = TestDirectory.Create();
        var clear = WriteImage(temp.Path, "clear.png", 8, 8);
        var cloudy = WriteImage(temp.Path, "cloudy.png", 8, 8);
        var dashed = WriteImage(temp.Path, "c--x.png", 8, 8);
        WriteSubjects(clear, "sky");
        WriteSubjects(cloudy, "sky", "clouds");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        Assert.Equal(2, service.Search("sky").Assets.Count);
        Assert.Equal(Path.GetFullPath(clear), Assert.Single(service.Search("sky -clouds").Assets).SourcePath);
        Assert.Equal(Path.GetFullPath(dashed), Assert.Single(service.Search("--x").Assets).SourcePath);
        Assert.Contains(service.Search("-").Assets, asset => asset.SourcePath == Path.GetFullPath(dashed));

        static void WriteSubjects(string image, params string[] subjects) => File.WriteAllText(
            image + ".xmp",
            $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:dc="http://purl.org/dc/elements/1.1/">
              <rdf:RDF><rdf:Description><dc:subject><rdf:Bag>{string.Concat(subjects.Select(s => $"<rdf:li>{s}</rdf:li>"))}</rdf:Bag></dc:subject></rdf:Description></rdf:RDF>
            </x:xmpmeta>
            """);
    }

    [Theory]
    [InlineData("manual.pdf")]
    [InlineData("photo.jpg")]
    public void Rebuild_ListsADocumentWithoutRenderingIt(string fileName)
    {
        using var temp = TestDirectory.Create();
        // A complete red page. Rendering it would give the row a size, a palette and a hash.
        var source = temp.WriteFile(fileName, MinimalPdf);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        Assert.Equal(0, result.FailedCount);
        var asset = Assert.Single(result.Assets);
        Assert.Equal("PDF", asset.Codec);
        Assert.Equal(0, asset.Width);
        Assert.Equal(0, asset.Height);
        Assert.Null(asset.PerceptualHash);
        Assert.Equal(1, service.Rebuild([temp.Path]).ReusedCount);
        Assert.NotNull(service.GetByPath(source));
    }

    [Fact]
    public void Rebuild_LeavesSketchGridsForTheNextScan_WhenTheDecoderCantStart()
    {
        using var temp = TestDirectory.Create();
        WriteImageWithExif(temp.Path, "photo.jpg");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);
        Assert.Equal((1L, true), GridState());
        Run("UPDATE catalog_assets SET color_grid = NULL, color_grid_state = 0;");

        using (var refusing = DecodeHostTests.EndingHostPool())
        using (ViewDecoder.UsePool(refusing))
            service.Rebuild([temp.Path]);
        Assert.Equal((0L, false), GridState());

        service.Rebuild([temp.Path]);
        Assert.Equal((1L, true), GridState());

        (long State, bool HasGrid) GridState()
        {
            using var conn = new SqliteConnection(service.ConnectionStringForTests);
            conn.Open();
            using var read = conn.CreateCommand();
            read.CommandText = "SELECT color_grid_state, color_grid IS NOT NULL FROM catalog_assets;";
            using var reader = read.ExecuteReader();
            Assert.True(reader.Read());
            return (reader.GetInt64(0), reader.GetInt64(1) == 1);
        }

        void Run(string sql)
        {
            using var conn = new SqliteConnection(service.ConnectionStringForTests);
            conn.Open();
            using var write = conn.CreateCommand();
            write.CommandText = sql;
            write.ExecuteNonQuery();
        }
    }

    private const string MinimalPdf = """
        %PDF-1.4
        1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj
        2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj
        3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 100 100]/Contents 4 0 R>>endobj
        4 0 obj<</Length 27>>stream
        1 0 0 rg 0 0 100 100 re f  
        endstream endobj
        trailer<</Root 1 0 R>>
        %%EOF
        """;

    // V140-297: photo.xmp beside photo.cr3 and photo.jpg holds the RAW's metadata (the file every
    // sidecar write skips for the JPEG), so the catalog shows it on the RAW file only.
    [Fact]
    public void Rebuild_ShowsARawTwinsSharedSidecar_OnTheRawFileOnly()
    {
        using var temp = TestDirectory.Create();
        // Document bytes are listed without being decoded, so neither file needs real camera data.
        var raw = temp.WriteFile("photo.cr3", MinimalPdf);
        var jpeg = temp.WriteFile("photo.jpg", MinimalPdf);
        var shared = temp.WriteFile("photo.xmp", SidecarOwnerTests.SharedRawSidecar);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        Assert.Equal(0, result.FailedCount);
        var rawAsset = Assert.Single(result.Assets, asset => asset.SourcePath == Path.GetFullPath(raw));
        Assert.Equal(3, rawAsset.Rating);
        Assert.Contains("harbor", rawAsset.Tags);
        Assert.Contains("person:ada-lovelace", rawAsset.Tags);
        Assert.Equal(Path.GetFullPath(shared), rawAsset.SidecarPath);

        var jpegAsset = Assert.Single(result.Assets, asset => asset.SourcePath == Path.GetFullPath(jpeg));
        Assert.Null(jpegAsset.Rating);
        Assert.DoesNotContain("harbor", jpegAsset.Tags);
        Assert.DoesNotContain("person:ada-lovelace", jpegAsset.Tags);
        Assert.Null(jpegAsset.SidecarPath);

        // A rebuild finds both rows unchanged: the change check uses the same lookup.
        Assert.Equal(2, service.Rebuild([temp.Path]).ReusedCount);
    }

    [Fact]
    public void Rebuild_StoresPerceptualHashAndBackfillsAnUnattemptedV3Row()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "hash.png", 16, 8);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);
        var first = service.Rebuild([temp.Path]);
        Assert.NotNull(Assert.Single(first.Assets).PerceptualHash);

        ExecuteSql(dbPath, "UPDATE catalog_assets SET perceptual_hash = NULL, perceptual_hash_state = 0;");
        var backfilled = service.Rebuild([temp.Path]);

        Assert.Equal(1, backfilled.UpdatedCount);
        Assert.NotNull(service.GetByPath(source)!.PerceptualHash);
        Assert.Equal(1, ReadInt(dbPath, "SELECT perceptual_hash_state FROM catalog_assets LIMIT 1;"));
    }

    [Fact]
    public void Rebuild_CorrectsSizesStoredByVersion4WithoutHashingAgain()
    {
        using var temp = TestDirectory.Create();
        var source = TurnedPhotos.Write(temp.Path, "portrait.jpg", 6);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        new CatalogService(dbPath).Rebuild([temp.Path]);
        ExecuteSql(
            dbPath,
            $"""
            UPDATE catalog_assets SET width = {TurnedPhotos.Height}, height = {TurnedPhotos.Width}, fingerprint = 'from version 4';
            UPDATE catalog_schema_canary SET schema_version = 4;
            PRAGMA user_version = 4;
            """);

        var service = new CatalogService(dbPath);
        Assert.True(service.IsAvailable);
        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));

        // A file that can't be read keeps its place in line.
        CatalogRebuildResult locked;
        using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None))
            locked = service.Rebuild([temp.Path]);
        Assert.Equal(1, locked.ReusedCount);
        Assert.Equal((int)TurnedPhotos.Height, service.GetByPath(source)!.Width);

        var result = service.Rebuild([temp.Path]);

        Assert.Equal((1, 0), (result.ReusedCount, result.UpdatedCount));
        var asset = service.GetByPath(source)!;
        Assert.Equal(((int)TurnedPhotos.Width, (int)TurnedPhotos.Height), (asset.Width, asset.Height));
        Assert.Equal("from version 4", asset.Fingerprint);
        Assert.Equal(1, ReadInt(dbPath, "SELECT perceptual_hash_state FROM catalog_assets LIMIT 1;"));
    }

    [Fact]
    public void Open_UsesPrivateCacheSoConcurrentWritesDoNotLockReaders()
    {
        using var temp = TestDirectory.Create();
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        // Private cache under WAL is the contract that keeps a concurrent writer from raising
        // shared-cache SQLITE_LOCKED on a UI-thread read (which GetAllAssets would swallow to empty).
        Assert.Contains("Cache=Private", service.ConnectionStringForTests, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Cache=Shared", service.ConnectionStringForTests, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetAllAssets_ReturnsCommittedRowsWhileAnotherWriteTransactionIsOpen()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "a.png", 16, 8);
        WriteImage(temp.Path, "b.png", 16, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        var rebuilt = service.Rebuild([temp.Path]);
        Assert.Equal(2, rebuilt.Assets.Count);

        // Hold an uncommitted write transaction on the same database through the service's own
        // connection string (same cache semantics), then read. Under the old shared cache this
        // could throw SQLITE_LOCKED and blank the catalog; under WAL + private cache the reader
        // still observes the last committed snapshot.
        using var writer = new SqliteConnection(service.ConnectionStringForTests);
        writer.Open();
        using (var tx = writer.BeginTransaction())
        {
            using var write = writer.CreateCommand();
            write.Transaction = tx;
            // Acquire and hold the WAL write lock for the duration of the transaction.
            write.CommandText = "CREATE TABLE _concurrency_probe(x); INSERT INTO _concurrency_probe VALUES (1);";
            write.ExecuteNonQuery();

            var assets = service.GetAllAssets();
            Assert.Equal(2, assets.Count);

            tx.Rollback();
        }
    }

    [Fact]
    public void Rebuild_MapsMicrosoftPhotoRatingScale()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 16, 8);
        File.WriteAllText(
            source + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:MicrosoftPhoto="http://ns.microsoft.com/photo/1.0/">
              <rdf:RDF>
                <rdf:Description MicrosoftPhoto:Rating="50" />
              </rdf:RDF>
            </x:xmpmeta>
            """);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        Assert.Equal(3, Assert.Single(result.Assets).Rating);
    }

    [Fact]
    public void Rebuild_ClearsPreviousRowsBecauseCatalogIsRebuildableCache()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImage(temp.Path, "source.png", 8, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);
        File.Delete(source);

        var result = service.Rebuild([temp.Path]);

        Assert.Empty(result.Assets);
        Assert.Empty(service.GetAllAssets());
    }

    [Fact]
    public void Rebuild_SkipsUnsupportedFiles()
    {
        using var temp = TestDirectory.Create();
        temp.WriteFile("notes.txt", "not an image");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        Assert.Empty(result.Assets);
        Assert.Equal(0, result.FailedCount);
    }

    [Fact]
    public void Rebuild_StoresPerRootIndexedAndFailedCounts()
    {
        using var temp = TestDirectory.Create();
        var root1 = Directory.CreateDirectory(Path.Combine(temp.Path, "root1")).FullName;
        var root2 = Directory.CreateDirectory(Path.Combine(temp.Path, "root2")).FullName;
        WriteImage(root1, "first.png", 8, 8);
        WriteImage(root1, "second.png", 8, 8);
        WriteImage(root2, "third.png", 8, 8);
        File.WriteAllText(Path.Combine(root2, "broken.png"), "not an image");
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);

        var result = service.Rebuild([root1, root2]);

        Assert.Equal(3, result.IndexedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(2, ReadRootInt(dbPath, root1, "indexed_count"));
        Assert.Equal(0, ReadRootInt(dbPath, root1, "failed_count"));
        Assert.Equal(1, ReadRootInt(dbPath, root2, "indexed_count"));
        Assert.Equal(1, ReadRootInt(dbPath, root2, "failed_count"));
    }

    [Fact]
    public void Rebuild_PreservesCachedAssetsWhenOneRegisteredRootIsOffline()
    {
        using var temp = TestDirectory.Create();
        var onlineRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "online")).FullName;
        var offlineRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "removable")).FullName;
        var onlineAsset = WriteImage(onlineRoot, "online.png", 8, 8);
        var offlineAsset = WriteImage(offlineRoot, "offline.png", 8, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([onlineRoot, offlineRoot]);
        Directory.Move(offlineRoot, offlineRoot + "-disconnected");

        var result = service.Rebuild([onlineRoot, offlineRoot]);

        Assert.Equal(2, result.Assets.Count);
        Assert.Contains(result.Assets, asset => asset.SourcePath == onlineAsset);
        Assert.Contains(result.Assets, asset => asset.SourcePath == offlineAsset);
        Assert.Equal(offlineRoot, Assert.Single(result.OfflineRoots));
        Assert.False(service.GetRoots().Single(root => root.RootPath == offlineRoot).IsOnline);
    }

    [Fact]
    public void Rebuild_WhenAFolderCannotBeListed_KeepsItsRowsUntilItIsReallyGone()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "open.png", 8, 8);
        var closed = Directory.CreateDirectory(Path.Combine(temp.Path, "closed"));
        var hidden = WriteImage(closed.FullName, "hidden.png", 8, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        var deny = new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = closed.GetAccessControl();
        security.AddAccessRule(deny);
        closed.SetAccessControl(security);
        CatalogRebuildResult result;
        try
        {
            result = service.Rebuild([temp.Path]);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            closed.SetAccessControl(security);
        }

        Assert.Equal(1, result.UnreadableFolderCount);
        Assert.Equal(0, result.RemovedCount);
        Assert.NotNull(service.GetByPath(hidden));

        closed.Delete(recursive: true);
        var after = service.Rebuild([temp.Path]);

        Assert.Equal(0, after.UnreadableFolderCount);
        Assert.Null(service.GetByPath(hidden));
    }

    [Fact]
    public void RegisterAndRemoveRoot_PersistsLifecycleAndDeletesOnlyOwnedAssets()
    {
        using var temp = TestDirectory.Create();
        var firstRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "first")).FullName;
        var secondRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "second")).FullName;
        var firstAsset = WriteImage(firstRoot, "first.png", 8, 8);
        var secondAsset = WriteImage(secondRoot, "second.png", 8, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        Assert.True(service.RegisterRoot(firstRoot));
        Assert.True(service.RegisterRoot(secondRoot));
        service.Rebuild(service.GetRoots().Select(root => root.RootPath));
        Assert.Equal(2, service.GetRoots().Count);

        Assert.True(service.RemoveRoot(firstRoot));

        Assert.Null(service.GetByPath(firstAsset));
        Assert.NotNull(service.GetByPath(secondAsset));
        Assert.Equal(secondRoot, Assert.Single(service.GetRoots()).RootPath);
    }

    [Fact]
    public void RelinkRoot_PointsAMovedFolderAtItsNewPlace_KeepingTagsAndText_AndRefusesOtherPhotos()
    {
        using var temp = TestDirectory.Create();
        var oldRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "Photos")).FullName;
        var tagged = WriteImage(oldRoot, "beach.png", 16, 8);
        WriteImage(Directory.CreateDirectory(Path.Combine(oldRoot, "2024")).FullName, "hike.png", 8, 16);
        WriteImage(oldRoot, "dog.png", 12, 12);
        File.WriteAllText(
            tagged + ".xmp",
            """
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/">
              <rdf:RDF>
                <rdf:Description xmp:Rating="5">
                  <dc:subject><rdf:Bag><rdf:li>vacation</rdf:li></rdf:Bag></dc:subject>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);
        Assert.True(service.RegisterRoot(oldRoot));
        service.Rebuild([oldRoot]);
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO catalog_text_state (source_path, size_bytes, modified_utc, text_rowid) VALUES ($path, 1, 1, NULL);";
            cmd.Parameters.AddWithValue("$path", tagged);
            cmd.ExecuteNonQuery();
        }

        // Same names, different pictures: a folder that only looks like the library is refused.
        var lookalike = Directory.CreateDirectory(Path.Combine(temp.Path, "Lookalike")).FullName;
        using (var other = new MagickImage(MagickColors.Blue, 16, 8) { Format = MagickFormat.Png })
            other.Write(Path.Combine(lookalike, "beach.png"));
        Directory.CreateDirectory(Path.Combine(lookalike, "2024"));
        File.Copy(Path.Combine(oldRoot, "2024", "hike.png"), Path.Combine(lookalike, "2024", "hike.png"));
        File.Copy(Path.Combine(oldRoot, "dog.png"), Path.Combine(lookalike, "dog.png"));
        var refused = service.RelinkRoot(oldRoot, lookalike);
        Assert.Equal(CatalogRelinkOutcome.Mismatch, refused.Outcome);
        Assert.Equal(oldRoot, Assert.Single(service.GetRoots()).RootPath);
        Assert.NotNull(service.GetByPath(tagged));

        var newRoot = Path.Combine(temp.Path, "Moved Photos");
        Directory.Move(oldRoot, newRoot);
        var result = service.RelinkRoot(oldRoot, newRoot);

        Assert.Equal(CatalogRelinkOutcome.Relinked, result.Outcome);
        Assert.Equal(3, result.MovedCount);
        Assert.Equal(newRoot, Assert.Single(service.GetRoots()).RootPath);
        Assert.Null(service.GetByPath(tagged));
        var moved = service.GetByPath(Path.Combine(newRoot, "beach.png"));
        Assert.NotNull(moved);
        Assert.Equal(5, moved!.Rating);
        Assert.Contains("vacation", moved.Tags);
        Assert.Equal(Path.Combine(newRoot, "beach.png.xmp"), moved.SidecarPath);
        Assert.NotNull(service.GetByPath(Path.Combine(newRoot, "2024", "hike.png")));
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_path FROM catalog_text_state;";
            Assert.Equal(Path.Combine(newRoot, "beach.png"), (string?)cmd.ExecuteScalar());
        }

        // The next scan finds every file where the catalog now says it is, so nothing is read again.
        Assert.Equal(3, service.Rebuild([newRoot]).ReusedCount);
    }

    [Fact]
    public void Rebuild_SkipsReparsePointDirectories()
    {
        using var temp = TestDirectory.Create();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var linkedTarget = Directory.CreateDirectory(Path.Combine(temp.Path, "linked-target")).FullName;
        var source = WriteImage(root, "source.png", 8, 8);
        WriteImage(linkedTarget, "linked.png", 8, 8);
        ReparsePointTestHelper.CreateDirectoryLinkOrSkip(Path.Combine(root, "linked"), linkedTarget);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([root]);

        var asset = Assert.Single(result.Assets);
        Assert.Equal(Path.GetFullPath(source), asset.SourcePath);
        Assert.Equal(0, result.FailedCount);
    }

    // V140-154: version 8 read only DateTimeOriginal. After the upgrade, the next scan gives a
    // photo that carries just the digitized date its date, without reading the file in full.
    [Fact]
    public void Rebuild_AfterTheUpgrade_FillsTheDateOfAPhotoCataloguedWithoutOne()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "scans")).FullName;
        var scan = Path.Combine(photos, "scan.jpg");
        using (var image = new MagickImage(MagickColors.Gray, 8, 8) { Format = MagickFormat.Jpeg })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeDigitized, "2024:01:31 10:15:00");
            exif.SetValue(ExifTag.OffsetTimeDigitized, "-05:00");
            image.SetProfile(exif);
            image.Write(scan);
        }
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        new CatalogService(dbPath).Rebuild([photos]);
        ExecuteSql(
            dbPath,
            """
            UPDATE catalog_assets SET captured_utc = NULL, fingerprint = 'from version 8';
            DROP TABLE catalog_date_recheck;
            UPDATE catalog_schema_canary SET schema_version = 8;
            PRAGMA user_version = 8;
            """);

        var service = new CatalogService(dbPath);
        Assert.Equal(1, ReadInt(dbPath, "SELECT COUNT(*) FROM catalog_date_recheck;"));
        var result = service.Rebuild([photos]);

        Assert.Equal(1, result.ReusedCount);
        Assert.Equal(new DateTimeOffset(2024, 1, 31, 15, 15, 0, TimeSpan.Zero), service.GetByPath(scan)!.ExifFacts.CapturedUtc);
        Assert.Equal("from version 8", ReadString(dbPath, "SELECT fingerprint FROM catalog_assets LIMIT 1;"));
        Assert.Equal(0, ReadInt(dbPath, "SELECT COUNT(*) FROM catalog_date_recheck;"));
    }

    [Fact]
    public void EnsureSchema_BackupsExistingVersionZeroCatalogBeforeMigration()
    {
        using var temp = TestDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        ExecuteSql(
            dbPath,
            """
            CREATE TABLE legacy_marker (
                value TEXT NOT NULL
            );
            INSERT INTO legacy_marker (value) VALUES ('kept-before-migration');
            PRAGMA user_version = 0;
            """);

        var service = new CatalogService(dbPath);

        Assert.True(service.IsAvailable);
        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.Equal(12, ReadInt(dbPath, "SELECT schema_version FROM catalog_schema_canary WHERE id = 1;"));
        Assert.Equal(1, ReadInt(dbPath, "SELECT COUNT(*) FROM pragma_table_info('catalog_assets') WHERE name = 'perceptual_hash';"));
        // V140-206: after an upgrade that goes through, only the copy made last is kept. It still
        // holds what the catalog had before the upgrade.
        var backupPath = dbPath + ".bak.v11-12";
        Assert.True(File.Exists(backupPath));
        Assert.False(File.Exists(dbPath + ".bak.v0-1"));
        Assert.Single(Directory.GetFiles(temp.Path, "catalog.db.bak.v*"));
        Assert.Equal("kept-before-migration", ReadString(backupPath, "SELECT value FROM legacy_marker LIMIT 1;"));
    }

    [Fact]
    public void EnsureSchema_RestoresBackupWhenMigrationFails()
    {
        using var temp = TestDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        ExecuteSql(
            dbPath,
            """
            CREATE TABLE catalog_schema_canary (
                id INTEGER PRIMARY KEY
            );
            PRAGMA user_version = 0;
            """);

        var service = new CatalogService(dbPath);

        Assert.False(service.IsAvailable);
        Assert.Equal(0, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.Equal(0, ReadInt(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'catalog_assets';"));
        Assert.Equal(1, ReadInt(dbPath, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'catalog_schema_canary';"));
        Assert.True(File.Exists(dbPath + ".bak.v0-1"));
    }

    // V140-54: a catalog from a newer version is kept as it was under a dated name, never
    // downgraded, and a new one takes its place so the library keeps working.
    [Fact]
    public void EnsureSchema_SetsANewerSchemaAsideWithoutDowngradingIt()
    {
        using var temp = TestDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        ExecuteSql(dbPath, "PRAGMA user_version = 99;");

        var service = new CatalogService(dbPath);

        Assert.True(service.IsAvailable);
        Assert.NotNull(service.SetAsidePath);
        Assert.StartsWith(dbPath + ".set-aside-", service.SetAsidePath);
        Assert.Equal(99, ReadInt(service.SetAsidePath!, "PRAGMA user_version;"));
        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.False(File.Exists(dbPath + ".bak.v99-100"));
    }

    // V140-54: a truncated catalog is set aside, a new one starts, the folders it watched come back
    // when they can still be read, and the app hears about it so it can say so.
    [Fact]
    public void EnsureSchema_ReplacesATruncatedCatalogAndSaysSo()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        WriteImage(photos, "a.png", 16, 16);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var first = new CatalogService(dbPath);
        first.RegisterRoot(photos);
        first.Rebuild([photos]);
        SqliteConnection.ClearAllPools();
        var fullLength = new FileInfo(dbPath).Length;
        using (var file = new FileStream(dbPath, FileMode.Open, FileAccess.Write))
            file.SetLength(8192);

        string? announced = null;
        EventHandler<string> listen = (_, path) => announced = path;
        CatalogService.UnreadableCatalogSetAside += listen;
        CatalogService service;
        try
        {
            service = new CatalogService(dbPath);
        }
        finally
        {
            CatalogService.UnreadableCatalogSetAside -= listen;
        }

        Assert.True(fullLength > 8192);
        Assert.True(service.IsAvailable);
        Assert.Equal(service.SetAsidePath, announced);
        Assert.Equal(8192, new FileInfo(service.SetAsidePath!).Length);
        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.Equal("ok", ReadString(dbPath, "PRAGMA integrity_check;"));
    }

    // V140-389: the damaged file is read through the hardened connection, and the folders it watched
    // come back from the table's own page even when the primary key's index page is gone too.
    [Fact]
    public void EnsureSchema_BringsBackTheWatchedFoldersOfADamagedCatalog()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        WriteImage(photos, "a.png", 16, 16);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var first = new CatalogService(dbPath);
        first.RegisterRoot(photos);
        first.Rebuild([photos]);
        SqliteConnection.ClearAllPools();
        var pageSize = ReadInt(dbPath, "PRAGMA page_size;");
        var assetsPage = ReadInt(dbPath, "SELECT rootpage FROM sqlite_schema WHERE name = 'catalog_assets';");
        var rootsIndexPage = ReadInt(dbPath, "SELECT rootpage FROM sqlite_schema WHERE name = 'sqlite_autoindex_catalog_roots_1';");
        SqliteConnection.ClearAllPools();
        using (var file = new FileStream(dbPath, FileMode.Open, FileAccess.Write))
        {
            var garbage = Enumerable.Repeat((byte)0xFF, pageSize).ToArray();
            foreach (var page in new[] { assetsPage, rootsIndexPage })
            {
                file.Position = (long)(page - 1) * pageSize;
                file.Write(garbage);
            }
        }

        var service = new CatalogService(dbPath);

        Assert.NotNull(service.SetAsidePath);
        Assert.Contains(service.GetRoots(), root => string.Equals(root.RootPath, photos, StringComparison.OrdinalIgnoreCase));
    }

    // V140-54: a catalog another program holds is left alone, reported as in use, and opens once
    // the other program lets go.
    [Fact]
    public void EnsureSchema_LeavesACatalogInUseAloneAndOpensItLater()
    {
        using var temp = TestDirectory.Create();
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        new CatalogService(dbPath).RegisterRoot(temp.Path);
        SqliteConnection.ClearAllPools();

        CatalogService service;
        using (new FileStream(dbPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service = new CatalogService(dbPath);
            Assert.False(service.IsAvailable);
            Assert.True(service.IsInUse);
            Assert.Null(service.SetAsidePath);
        }

        Assert.True(service.Reopen());
        Assert.False(service.IsInUse);
        Assert.Single(service.GetRoots());
        Assert.Empty(Directory.GetFiles(temp.Path, "catalog.db.set-aside-*"));
    }

    [Fact]
    public void Rebuild_IndexesGpsAndCameraExifIntoCatalog()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImageWithExif(temp.Path, "geotagged.jpg");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));

        var result = service.Rebuild([temp.Path]);

        var asset = Assert.Single(result.Assets);
        var exif = asset.ExifFacts;
        Assert.True(exif.HasGeo);
        Assert.Equal(48.8583, exif.Latitude!.Value, 2);
        Assert.Equal(2.2945, exif.Longitude!.Value, 2);
        Assert.Equal("TestCam", exif.CameraMake);
        Assert.Equal(200, exif.Iso);
        Assert.Equal(new DateTimeOffset(2021, 7, 15, 14, 30, 0, TimeSpan.Zero), exif.CapturedUtc!.Value);
    }

    [Fact]
    public void GetByPath_RoundTripsPersistedExifFacts()
    {
        using var temp = TestDirectory.Create();
        var source = WriteImageWithExif(temp.Path, "geotagged.jpg");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        var reloaded = service.GetByPath(source);

        Assert.NotNull(reloaded);
        Assert.True(reloaded.ExifFacts.HasGeo);
        Assert.Equal(48.8583, reloaded.ExifFacts.Latitude!.Value, 2);
        Assert.Equal("TestCam", reloaded.ExifFacts.CameraMake);
    }

    [Fact]
    public void GetGeoTimedAssets_PushesRequiredMetadataPredicatesIntoSql()
    {
        using var temp = TestDirectory.Create();
        WriteImageWithExif(temp.Path, "older.jpg");
        var newer = WriteImageWithExif(temp.Path, "newer.jpg");
        WriteImage(temp.Path, "plain.png", 8, 8);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);
        service.Rebuild([temp.Path]);
        ExecuteSql(dbPath, "UPDATE catalog_assets SET captured_utc = CASE WHEN source_path LIKE '%older.jpg' THEN 1 ELSE 2 END WHERE captured_utc IS NOT NULL;");

        var assets = service.GetGeoTimedAssets(limit: 1);

        Assert.Equal(newer, Assert.Single(assets).SourcePath);
    }

    [Fact]
    public void GetTimelineAssets_AppliesNewestFirstLimitInSql()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "older.png", 8, 8);
        var newer = WriteImage(temp.Path, "newer.png", 8, 8);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);
        service.Rebuild([temp.Path]);
        ExecuteSql(dbPath, "UPDATE catalog_assets SET modified_utc = CASE WHEN source_path LIKE '%older.png' THEN 1 ELSE 2 END;");

        var assets = service.GetTimelineAssets(limit: 1);

        Assert.Equal(newer, Assert.Single(assets).SourcePath);
    }

    [Fact]
    public void FindWithinBounds_ReturnsOnlyAssetsInsideBox()
    {
        using var temp = TestDirectory.Create();
        WriteImageWithExif(temp.Path, "paris.jpg");        // 48.8583, 2.2945
        WriteImage(temp.Path, "no-gps.png", 8, 8);          // no EXIF at all
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        var inside = service.FindWithinBounds(48.0, 49.0, 2.0, 3.0);
        Assert.Single(inside);
        Assert.EndsWith("paris.jpg", inside[0].SourcePath);

        var outside = service.FindWithinBounds(-10.0, 10.0, -10.0, 10.0);
        Assert.Empty(outside);
    }

    // V40-31: the photo map gets every located photo and nothing else.
    [Fact]
    public void GetLocatedPhotos_ListsEveryPhotoWithAPositionAndNoOther()
    {
        using var temp = TestDirectory.Create();
        var paris = WriteImageWithExif(temp.Path, "paris.jpg");
        WriteImage(temp.Path, "no-gps.png", 8, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        var pin = Assert.Single(service.GetLocatedPhotos());

        Assert.Equal(paris, pin.Path);
        Assert.Equal(48.8583, pin.Latitude, 2);
        Assert.Equal(2.2945, pin.Longitude, 2);
        Assert.Empty(new CatalogService(dbPath: null).GetLocatedPhotos());
    }

    [Fact]
    public void FindWithinBounds_AntimeridianBoxWrapsLongitude()
    {
        using var temp = TestDirectory.Create();
        WriteImageWithExif(temp.Path, "paris.jpg");        // lon 2.29, should be excluded
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);

        // Box crossing the antimeridian: lon >= 170 OR lon <= -170. Paris (2.29) is not in it.
        var wrapped = service.FindWithinBounds(40.0, 50.0, 170.0, -170.0);
        Assert.Empty(wrapped);
    }

    // V140-31: the text index reads a real screenshot with Windows OCR, finds it by phrase, and
    // leaves photos alone on the next run when their size and modified time haven't changed.
    [Fact]
    public async Task PhotoText_FindsAPhraseInAScreenshotAndSkipsPhotosThatHaveNotChanged()
    {
        if (!new OcrService().IsAvailable())
            Assert.Skip("Windows OCR has no language installed on this PC.");

        using var temp = TestDirectory.Create();
        var shot = Path.Combine(temp.Path, "screenshot.png");
        using (var image = new MagickImage(MagickColors.White, 1400, 240))
        {
            new ImageMagick.Drawing.Drawables()
                .Font(@"C:\Windows\Fonts\arial.ttf")
                .FontPointSize(72)
                .FillColor(MagickColors.Black)
                .Text(40, 150, "Quarterly invoice total due")
                .Draw(image);
            image.Write(shot, MagickFormat.Png);
        }
        WriteImage(temp.Path, "plain.png", 64, 64);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var catalog = new CatalogService(dbPath);
        catalog.Rebuild([temp.Path]);
        var reads = 0;
        var indexer = new PhotoTextIndexer(
            () => new CatalogService(dbPath),
            (path, token) =>
            {
                Interlocked.Increment(ref reads);
                return OcrService.ReadFileLines(path, token);
            },
            () => true);

        await indexer.Start();

        Assert.Equal(2, reads);
        Assert.Equal(Path.GetFullPath(shot), Assert.Single(catalog.SearchText("invoice total")).SourcePath);
        Assert.Empty(catalog.SearchText("total invoice"));

        await indexer.Start();
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task PhotoText_PausesBetweenPhotosAndAStopKeepsWhatWasRead()
    {
        using var temp = TestDirectory.Create();
        WriteImage(temp.Path, "a.png", 16, 16);
        WriteImage(temp.Path, "b.png", 16, 16);
        WriteImage(temp.Path, "c.png", 16, 16);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var catalog = new CatalogService(dbPath);
        catalog.Rebuild([temp.Path]);
        var reads = 0;
        PhotoTextIndexer? indexer = null;
        indexer = new PhotoTextIndexer(
            () => new CatalogService(dbPath),
            (_, _) =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                    indexer!.Pause();
                return ["harbor lights"];
            },
            () => true);

        _ = indexer.Start();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!(indexer.IsPaused && indexer.Done == 1) && waited.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(20);
        await Task.Delay(200);
        Assert.Equal(1, reads);

        await indexer.Stop();
        Assert.False(indexer.IsRunning);
        Assert.Single(catalog.SearchText("harbor lights"));

        // The next run reads only the two photos left.
        await indexer.Start();
        Assert.Equal(3, reads);
        Assert.Equal(3, catalog.SearchText("harbor lights").Count);
    }

    // V140-382: FTS5 kept a Chinese or Japanese run as one token, so 東京 never matched 東京タワーの写真.
    [Fact]
    public void SearchText_FindsAWordInsideChineseOrJapaneseText_AndShowsTheTextAsRead()
    {
        using var temp = TestDirectory.Create();
        var tower = Path.GetFullPath(WriteImage(temp.Path, "tower.png", 8, 8));
        var castle = Path.GetFullPath(WriteImage(temp.Path, "castle.png", 8, 8));
        var menu = Path.GetFullPath(WriteImage(temp.Path, "menu.png", 8, 8));
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        StoreText(catalog, tower, "東京タワーの写真");
        // Text that already has spaces between the characters finds the same words.
        StoreText(catalog, castle, "大 阪 城");
        StoreText(catalog, menu, "Café menu");

        foreach (var word in new[] { "東京", "タワー", "写" })
            Assert.Equal(tower, Assert.Single(catalog.SearchText(word)).SourcePath);
        Assert.Equal("東京タワーの写真", Assert.Single(catalog.SearchText("東京")).Snippet);
        Assert.Equal(castle, Assert.Single(catalog.SearchText("大阪")).SourcePath);
        Assert.Equal(menu, Assert.Single(catalog.SearchText("cafe menu")).SourcePath);
    }

    [Fact]
    public void Migration_SpacesChineseAndJapaneseTextReadBeforeVersion11()
    {
        using var temp = TestDirectory.Create();
        var tower = Path.GetFullPath(WriteImage(temp.Path, "tower.png", 8, 8));
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var catalog = new CatalogService(dbPath);
        catalog.Rebuild([temp.Path]);
        StoreText(catalog, tower, "placeholder");
        ExecuteSql(
            dbPath,
            """
            UPDATE catalog_text SET body = '東京タワーの写真';
            UPDATE catalog_schema_canary SET schema_version = 10;
            PRAGMA user_version = 10;
            """);

        var migrated = new CatalogService(dbPath);

        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.Equal(tower, Assert.Single(migrated.SearchText("タワー")).SourcePath);
    }

    // V140-383: the catalog search reads the capture day on the camera's clock, as the folder filter does.
    [Fact]
    public void Search_FindsPhotosByTheDayTheyWereTaken_OnTheCamerasClock()
    {
        using var temp = TestDirectory.Create();
        AssetSmartFilterServiceTests.WriteTakenJpeg(temp.Path, "late.jpg", "2019:06:14 23:00:00", "-04:00");
        AssetSmartFilterServiceTests.WriteTakenJpeg(temp.Path, "noon.jpg", "2021:03:02 12:00:00", offset: null);
        var plain = WriteImage(temp.Path, "plain.png", 8, 8);
        File.SetLastWriteTimeUtc(plain, new DateTime(2019, 6, 14, 12, 0, 0, DateTimeKind.Utc));
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var catalog = new CatalogService(dbPath);
        catalog.Rebuild([temp.Path]);

        string[] Found(string query) => catalog.Search(query).Assets
            .Select(asset => Path.GetFileName(asset.SourcePath))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(new[] { "late.jpg" }, Found("taken:2019-06-14"));
        Assert.Empty(Found("taken:2019-06-15"));
        Assert.Equal(new[] { "late.jpg", "noon.jpg" }, Found("taken:2019..2021"));
        Assert.Equal(new[] { "plain.png" }, Found("taken:none"));
        Assert.Equal(new[] { "noon.jpg", "plain.png" }, Found("-taken:2019"));

        // A photo catalogued before the offset was kept is read on this PC's clock.
        ExecuteSql(dbPath, "UPDATE catalog_assets SET captured_offset_min = NULL;");
        Assert.Equal(new[] { "noon.jpg" }, Found("taken:2021-03-02"));
    }

    private static void StoreText(CatalogService catalog, string path, string text)
    {
        var info = new FileInfo(path);
        var candidate = new CatalogTextCandidate(path, info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
        Assert.True(catalog.StoreRecognizedText(candidate, text));
    }

    // V140-284: search finds a photo by the town, region or country nearest its position, and
    // stops finding it there once its position moves, until the next scan looks the place up again.
    [Fact]
    public void Search_FindsPhotosByThePlaceNearTheirPosition()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var located = WriteImageWithExif(photos, "img_0001.jpg");
        WriteImage(photos, "img_0002.png", 16, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"))
        {
            PlaceNames = WritePlaceTable(temp.Path)
        };

        service.Rebuild([photos]);

        Assert.Equal(located, Assert.Single(service.Search("paris").Assets).SourcePath);
        Assert.Equal(located, Assert.Single(service.Search("Île-de-France").Assets).SourcePath);
        Assert.Equal(located, Assert.Single(service.Search("paris france").Assets).SourcePath);
        Assert.Empty(service.Search("lyon").Assets);

        Assert.True(service.RefreshLocation(located, 45.76, 4.84));
        Assert.Empty(service.Search("paris").Assets);

        service.Rebuild([photos]);
        Assert.Equal(located, Assert.Single(service.Search("lyon").Assets).SourcePath);
        Assert.Equal(located, Assert.Single(service.Search("auvergne").Assets).SourcePath);
        Assert.Empty(service.Search("paris").Assets);

        Assert.True(service.RefreshLocation(located, null, null));
        service.Rebuild([photos]);
        Assert.Empty(service.Search("france").Assets);
        Assert.Equal(0, ReadInt(service.CatalogPath!, "SELECT COUNT(*) FROM catalog_places;"));
    }

    // V140-315: a place name matches whatever the accents and case typed, in any script, and the
    // search's LIKE escapes still hold.
    [Fact]
    public void Search_MatchesPlaceNamesWithoutRegardToAccentsOrCase()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var located = WriteImageWithExif(photos, "img_0001.jpg");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db")) { PlaceNames = WritePlaceTable(temp.Path) };
        service.Rebuild([photos]);

        Assert.True(service.RefreshLocation(located, 47.36667, 8.55));
        service.Rebuild([photos]);
        foreach (var query in new[] { "zurich", "ZURICH", "Zürich", "ZÜRICH", "zürich switzerland" })
            Assert.Equal(located, Assert.Single(service.Search(query).Assets).SourcePath);
        Assert.Empty(service.Search("zur%ch").Assets);
        Assert.Empty(service.Search("z_rich").Assets);

        Assert.True(service.RefreshLocation(located, -23.5475, -46.63611));
        service.Rebuild([photos]);
        Assert.Equal(located, Assert.Single(service.Search("Sao Paulo").Assets).SourcePath);
        Assert.Equal(located, Assert.Single(service.Search("brazil").Assets).SourcePath);
        Assert.Empty(service.Search("zurich").Assets);
    }

    // V140-320: letters of their own (ø, ł, ß) have no accent to strip, so they match the way they
    // are typed without them.
    [Fact]
    public void Search_MatchesPlaceNamesWithLettersThatHaveNoAccentToStrip()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var located = WriteImageWithExif(photos, "img_0001.jpg");
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db")) { PlaceNames = WritePlaceTable(temp.Path) };
        service.Rebuild([photos]);

        foreach (var (latitude, longitude, queries) in new[]
                 {
                     (69.6489, 18.95508, new[] { "tromso", "TROMSO norway", "Tromsø" }),
                     (51.75, 19.46667, new[] { "lodz", "LODZ", "Łódź" }),
                     (50.48, 7.53, new[] { "strasse", "STRASSENHAUS", "Straßenhaus" }),
                 })
        {
            Assert.True(service.RefreshLocation(located, latitude, longitude));
            service.Rebuild([photos]);
            foreach (var query in queries)
                Assert.Equal(located, Assert.Single(service.Search(query).Assets).SourcePath);
        }

        Assert.Empty(service.Search("tromso").Assets);
    }

    // V140-284: a catalog from version 9 gets the place table, and the next scan fills it for the
    // photos already catalogued without reading them again.
    [Fact]
    public void Rebuild_LooksUpPlacesForPhotosCataloguedByVersion9()
    {
        using var temp = TestDirectory.Create();
        var photos = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var located = WriteImageWithExif(photos, "img_0001.jpg");
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        new CatalogService(dbPath).Rebuild([photos]);
        ExecuteSql(
            dbPath,
            """
            DROP TABLE catalog_places;
            UPDATE catalog_assets SET fingerprint = 'from version 9';
            UPDATE catalog_schema_canary SET schema_version = 9;
            PRAGMA user_version = 9;
            """);

        var service = new CatalogService(dbPath) { PlaceNames = WritePlaceTable(temp.Path) };
        Assert.Equal(12, ReadInt(dbPath, "PRAGMA user_version;"));
        Assert.Empty(service.Search("paris").Assets);
        var result = service.Rebuild([photos]);

        Assert.Equal(1, result.ReusedCount);
        Assert.Equal("from version 9", ReadString(dbPath, "SELECT fingerprint FROM catalog_assets LIMIT 1;"));
        Assert.Equal(located, Assert.Single(service.Search("paris").Assets).SourcePath);
    }

    private static ReverseGeocodeService WritePlaceTable(string folder)
    {
        var index = Path.Combine(folder, "cities.tsv.gz");
        using (var gzip = new System.IO.Compression.GZipStream(File.Create(index), System.IO.Compression.CompressionLevel.Fastest))
        using (var writer = new StreamWriter(gzip, new System.Text.UTF8Encoding(false)))
        {
            writer.Write("Paris\tÎle-de-France\tFrance\t48.85341\t2.3488\n");
            writer.Write("Lyon\tAuvergne-Rhône-Alpes\tFrance\t45.74846\t4.84671\n");
            writer.Write("Zürich\tZürich\tSwitzerland\t47.36667\t8.55\n");
            writer.Write("São Paulo\tSão Paulo\tBrazil\t-23.5475\t-46.63611\n");
            writer.Write("Tromsø\tTroms\tNorway\t69.6489\t18.95508\n");
            writer.Write("Łódź\tŁódź Voivodeship\tPoland\t51.75\t19.46667\n");
            writer.Write("Straßenhaus\tRhineland-Palatinate\tGermany\t50.48\t7.53\n");
        }

        return new ReverseGeocodeService(index);
    }

    internal static string WriteImageWithExif(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.Blue, 16, 12)
        {
            Format = MagickFormat.Jpeg
        };

        var exif = new ExifProfile();
        // Eiffel Tower: 48°51'30"N, 2°17'40"E
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(48, 1), new Rational(51, 1), new Rational(30, 1)]);
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(2, 1), new Rational(17, 1), new Rational(40, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "E");
        exif.SetValue(ExifTag.Make, "TestCam");
        exif.SetValue(ExifTag.Model, "Model-X");
        exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 200 });
        exif.SetValue(ExifTag.DateTimeOriginal, "2021:07:15 14:30:00");
        exif.SetValue(ExifTag.OffsetTimeOriginal, "+00:00");
        image.SetProfile(exif);

        image.Write(path);
        return path;
    }

    [Fact]
    public void RefreshSidecar_ShowsARatingSavedAfterTheScanWithoutARescan()
    {
        using var temp = TestDirectory.Create();
        var photo = WriteImage(temp.Path, "keeper.png", 16, 8);
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        service.Rebuild([temp.Path]);
        Assert.Null(service.GetByPath(photo)!.Rating);

        new PhotoFlagService(() => service).SetRating(photo, 5);

        var stored = service.GetByPath(photo)!;
        Assert.Equal(5, stored.Rating);
        Assert.Equal(photo + ".xmp", stored.SidecarPath);
        Assert.False(service.RefreshSidecar(Path.Combine(temp.Path, "never-scanned.png")));
    }

    [Fact]
    public void Rebuild_SortsScreenshotsAndPaperAndKeepsAClearedGuessCleared()
    {
        using var temp = TestDirectory.Create();
        var screenshot = WriteImage(temp.Path, "Screenshot 2026-12-24 101500.png", 40, 30);
        var photo = WriteImage(temp.Path, "beach.png", 40, 30);
        var receipt = WritePaper(temp.Path, "IMG_0001.jpg", 300, 700);
        var ocr = new List<string>();
        var service = new CatalogService(Path.Combine(temp.Path, "catalog.db"), path =>
        {
            ocr.Add(Path.GetFileName(path));
            return new OcrTextStats(Words: 30, Lines: 12, PriceLines: 6);
        });

        service.Rebuild([temp.Path]);

        Assert.Equal(ContentKinds.Screenshot, service.GetContentKind(screenshot));
        Assert.Equal(ContentKinds.Receipt, service.GetContentKind(receipt));
        Assert.Null(service.GetContentKind(photo));
        Assert.Equal(["IMG_0001.jpg"], ocr); // the red photo never goes to OCR

        Assert.True(service.ClearContentKind(receipt));
        WritePaper(temp.Path, "IMG_0001.jpg", 320, 700); // a changed file is read again
        service.Rebuild([temp.Path]);

        Assert.Null(service.GetContentKind(receipt));
        Assert.True(service.GetContentKindStates()[Path.GetFullPath(receipt)].Cleared);
        Assert.Equal(ContentKinds.Screenshot, service.GetContentKind(screenshot));
    }

    private static string WritePaper(string folder, string name, uint width, uint height)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.White, width, height) { Format = MagickFormat.Jpeg };
        image.Write(path);
        return path;
    }

    [Fact]
    public void Rebuild_StoppedPartway_KeepsWhatItRead_AndTheNextScanDoesNotReadItAgain()
    {
        using var temp = TestDirectory.Create();
        var library = Directory.CreateDirectory(Path.Combine(temp.Path, "library")).FullName;
        for (var i = 0; i < 10; i++)
            WriteImage(library, $"p{i}.png", 4 + (uint)i, 4);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        using var stop = new CancellationTokenSource();
        var hashed = 0;
        string Hash(string path, CancellationToken token)
        {
            if (++hashed == 7)
                stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        }

        var first = new CatalogService(dbPath, CatalogService.ReadSidecarFileSummary, Hash) { ScanSaveBatchSize = 3 };
        Assert.ThrowsAny<OperationCanceledException>(() => first.Rebuild([library], stop.Token));
        Assert.Equal(6, first.GetAllAssets().Count);

        hashed = 0;
        var next = new CatalogService(dbPath, CatalogService.ReadSidecarFileSummary, Hash).Rebuild([library]);

        Assert.Equal(4, hashed);
        Assert.Equal(10, next.Assets.Count);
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

    private static void ExecuteSql(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static int ReadInt(string dbPath, string sql)
        => Convert.ToInt32(ReadScalar(dbPath, sql));

    private static int ReadRootInt(string dbPath, string rootPath, string columnName)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {columnName} FROM catalog_roots WHERE root_path = $root;";
        cmd.Parameters.AddWithValue("$root", rootPath);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public void Rebuild_IncrementalReusesUnchangedRows()
    {
        using var temp = TestDirectory.Create();
        var img1 = WriteImage(temp.Path, "stable.png", 8, 8);
        var img2 = WriteImage(temp.Path, "updated.png", 8, 8);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);

        var first = service.Rebuild([temp.Path]);
        Assert.Equal(2, first.IndexedCount);
        Assert.Equal(0, first.ReusedCount);
        Assert.Equal(2, first.UpdatedCount);

        File.WriteAllBytes(img2, File.ReadAllBytes(WriteImage(temp.Path, "temp-replace.png", 16, 16)));
        File.Delete(Path.Combine(temp.Path, "temp-replace.png"));

        var second = service.Rebuild([temp.Path]);
        Assert.Equal(2, second.IndexedCount);
        Assert.Equal(1, second.ReusedCount);
        Assert.Equal(1, second.UpdatedCount);
        Assert.Equal(0, second.RemovedCount);
    }

    [Fact]
    public void Rebuild_IncrementalUpdatesWhenSidecarAppearsOrDisappears()
    {
        using var temp = TestDirectory.Create();
        var image = WriteImage(temp.Path, "rated.png", 8, 8);
        var sidecar = image + ".xmp";
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);

        var first = service.Rebuild([temp.Path]);
        Assert.Equal(1, first.UpdatedCount);
        Assert.Null(Assert.Single(first.Assets).Rating);

        WriteRatingSidecar(sidecar, 4);

        var withSidecar = service.Rebuild([temp.Path]);
        Assert.Equal(0, withSidecar.ReusedCount);
        Assert.Equal(1, withSidecar.UpdatedCount);
        var withSidecarAsset = Assert.Single(withSidecar.Assets);
        Assert.Equal(4, withSidecarAsset.Rating);
        Assert.Equal(sidecar, withSidecarAsset.SidecarPath);

        File.Delete(sidecar);

        var withoutSidecar = service.Rebuild([temp.Path]);
        Assert.Equal(0, withoutSidecar.ReusedCount);
        Assert.Equal(1, withoutSidecar.UpdatedCount);
        var withoutSidecarAsset = Assert.Single(withoutSidecar.Assets);
        Assert.Null(withoutSidecarAsset.Rating);
        Assert.Null(withoutSidecarAsset.SidecarPath);
    }

    [Fact]
    public void Rebuild_TransientSidecarProbeDefersHashAndRetriesLater()
    {
        using var temp = TestDirectory.Create();
        var image = WriteImage(temp.Path, "rated.png", 8, 8);
        var sidecar = image + ".xmp";
        WriteRatingSidecar(sidecar, 2);
        var originalSidecarMtime = File.GetLastWriteTimeUtc(sidecar);
        var probeFails = false;
        var hashCalls = 0;
        var service = new CatalogService(
            Path.Combine(temp.Path, "catalog.db"),
            _ =>
            {
                if (probeFails)
                    throw new IOException("Simulated transient sidecar metadata failure.");

                return new CatalogService.CatalogSidecarFileSummary(
                    sidecar,
                    new DateTimeOffset(File.GetLastWriteTimeUtc(sidecar)));
            },
            (_, _) => Interlocked.Increment(ref hashCalls).ToString("x64"));

        var first = service.Rebuild([temp.Path]);
        Assert.Equal(1, first.UpdatedCount);
        Assert.Equal(2, Assert.Single(first.Assets).Rating);
        Assert.Equal(1, hashCalls);

        WriteRatingSidecar(sidecar, 5);
        File.SetLastWriteTimeUtc(sidecar, originalSidecarMtime.AddSeconds(5));
        probeFails = true;

        var deferred = service.Rebuild([temp.Path]);
        Assert.Equal(1, deferred.ReusedCount);
        Assert.Equal(0, deferred.UpdatedCount);
        Assert.Equal(0, deferred.FailedCount);
        Assert.Equal(2, Assert.Single(deferred.Assets).Rating);
        Assert.Equal(1, hashCalls);

        probeFails = false;

        var retried = service.Rebuild([temp.Path]);
        Assert.Equal(0, retried.ReusedCount);
        Assert.Equal(1, retried.UpdatedCount);
        Assert.Equal(5, Assert.Single(retried.Assets).Rating);
        Assert.Equal(2, hashCalls);
    }

    [Fact]
    public void Rebuild_IncrementalRemovesDeletedFiles()
    {
        using var temp = TestDirectory.Create();
        var img1 = WriteImage(temp.Path, "keep.png", 8, 8);
        var img2 = WriteImage(temp.Path, "delete.png", 8, 8);
        var dbPath = Path.Combine(temp.Path, "catalog.db");
        var service = new CatalogService(dbPath);

        service.Rebuild([temp.Path]);
        File.Delete(img2);

        var result = service.Rebuild([temp.Path]);
        Assert.Equal(1, result.IndexedCount);
        Assert.Equal(1, result.ReusedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(1, result.RemovedCount);
    }

    private static void WriteRatingSidecar(string path, int rating)
    {
        File.WriteAllText(
            path,
            $$"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:xmp="http://ns.adobe.com/xap/1.0/">
              <rdf:RDF>
                <rdf:Description xmp:Rating="{{rating}}" />
              </rdf:RDF>
            </x:xmpmeta>
            """);
    }

    private static string ReadString(string dbPath, string sql)
        => Convert.ToString(ReadScalar(dbPath, sql)) ?? "";

    private static object? ReadScalar(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
