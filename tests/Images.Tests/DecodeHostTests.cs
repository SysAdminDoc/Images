using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ImageMagick;
using Images.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Images.Tests;

// Each test starts real Images.DecodeHost.exe children, built beside this project by its reference.
[Collection("TimingSensitive")]
public sealed class DecodeHostTests
{
    [Fact]
    public async Task ArchiveReads_LeaveSharpCompressOutOfTheViewer()
    {
        // Other tests use SharpCompress to write books, so check a fresh viewer process.
        var book = Path.Combine(AppContext.BaseDirectory, "Fixtures", "archives", "solid-book.cb7");
        var result = await CodecProbeRunner.RunAsync("archive", book, HostPath());

        Assert.Equal(CodecProbeExecutionStatus.Completed, result.Status);
        Assert.Equal("Decoded", result.Payload?.Classification);
        Assert.Equal(2, result.Payload?.PageCount);
        Assert.Null(result.Payload?.Detail);
    }

    [Fact]
    public void ArchiveReads_PromptAgainForAWrongPasswordAndNeverRetryLocally()
    {
        using var temp = TestDirectory.Create();
        var book = Path.Combine(temp.Path, "book.cbz");
        // A ZipCrypto entry named cover.png with three payload bytes, made with bsdtar.
        File.WriteAllBytes(book, Convert.FromBase64String(
            "UEsDBBQACQAIALyNn10AAAAAAAAAAAAAAAAJACAAY292ZXIucG5ndXgLAAEEAAAAAAQAAAAAVVQNAAcl2zZrJds2ayXbNmt8" +
            "tpInKrKxijPX7IX87rOZ01BLBwgdgLxVEQAAAAMAAABQSwECFAMUAAkACAC8jZ9dHYC8VREAAAADAAAACQAYAAAAAAAAAAAA" +
            "toEAAAAAY292ZXIucG5ndXgLAAEEAAAAAAQAAAAAVVQFAAEl2zZrUEsFBgAAAAABAAEATwAAAGgAAAAAAA=="));
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        using var chosen = ViewDecoder.UsePool(pool);
        Assert.Throws<ArchiveBookService.ArchivePasswordRequiredException>(() => ArchiveBookService.LoadPage(book, 0));
        Assert.Throws<ArchiveBookService.ArchivePasswordRequiredException>(() => ArchiveBookService.LoadPage(book, 0, "wrong"));
        var page = Assert.Single(ArchiveBookService.LoadSpread(book, 0, "comic").Pages);
        Assert.True(page.IsCover);
        Assert.Equal(new byte[] { 1, 2, 3 }, page.Bytes);

        using var refused = EndingHostPool();
        using (ViewDecoder.UsePool(refused))
            Assert.Throws<DecodeHostRefusedException>(() => ArchiveBookService.ListPageNames(book));
        using (ViewDecoder.UsePool(null))
            Assert.Throws<DecodeHostUnavailableException>(() => ArchiveBookService.LoadPage(book, 0, "comic"));
    }

    [Fact]
    public void FolderReads_BatchSortStacksAndFiltersWithoutReadingSourcesInTheViewer()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var first = CatalogServiceTests.WriteImageWithExif(folder, "first.jpg");
        var second = Path.Combine(folder, "second.jpg");
        File.Copy(first, second);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(pool);
        var requests = 0;
        pool.RequestSent += _ => Interlocked.Increment(ref requests);
        var token = TestContext.Current.CancellationToken;

        WithNoLocalReads(folder, () =>
        {
            using var navigator = new DirectoryNavigator(null, folderOpened: _ => { });
            Assert.True(navigator.Open(first));
            Assert.Equal(2, PhotoSortFacts.Fill(navigator.Files, token));
            Assert.True(navigator.SetSortMode(DirectorySortMode.TakenNewest));
            Assert.Equal(1, requests);
            Assert.True(PhotoSortFacts.TryGet(first, out var facts));
            Assert.Equal((16, 12), (facts.Width, facts.Height));
            Assert.Equal(new DateTime(2021, 7, 15, 14, 30, 0, DateTimeKind.Utc), facts.TakenUtc);

            var stack = Assert.Single(new GalleryStackService(_ => []).Build(navigator.Files, token));
            Assert.Equal(2, stack.Assets.Count);
            Assert.Equal(2, requests);

            var items = AssetSmartFilterService.BuildIndex(navigator.Files, cancellationToken: token);
            Assert.Equal(3, requests);
            Assert.Equal(2, items.Count);
            Assert.All(items, item =>
            {
                Assert.True(item.MetadataRead && item.HasLocation && item.IsDuplicate);
                Assert.Equal(facts.TakenUtc, item.CapturedUtc?.UtcDateTime);
                Assert.Equal("TestCam", item.CameraMake);
                Assert.Equal("Model-X", item.CameraModel);
                Assert.Equal(200, item.Iso);
                Assert.Equal("blue", item.Palette);
            });

            var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
            var scan = catalog.Rebuild([folder], token);
            Assert.Equal(2, scan.Assets.Count);
            Assert.Equal(2, catalog.GetColorGrids().Count);
            Assert.Equal(5, requests);
            Assert.All(scan.Assets, asset =>
            {
                Assert.Equal("blue", asset.Palette);
                Assert.Equal(stack.Assets[0].PerceptualHash, asset.PerceptualHash);
                Assert.Equal(facts.TakenUtc, asset.ExifFacts.CapturedUtc?.UtcDateTime);
            });

            Assert.True(DuplicateFileFactsReader.Read(first).Metadata.IsReadable);
            Assert.NotEmpty(ImageMetadataService.Read(first).Rows);
            Assert.NotEmpty(ImageColorAnalysisService.Read(first).Rows);
            var samples = new double[PerceptualHashService.SampleCount];
            Assert.Equal(stack.Assets[0].PerceptualHash, PerceptualHashService.TryComputeAverageHash(first, samples, token));
            Assert.All(samples, sample => Assert.True(sample > 0));
            var cache = new ThumbnailCache(Path.Combine(temp.Path, "cache"), pool);
            Assert.NotNull(cache.GenerateAndCache(first, token));
        });
    }

    [Fact]
    public void HeaderBatch_MatchesTheOriginalExifAndUprightSizeAndIsolatesBadFiles()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "turned.jpg");
        using (var image = new MagickImage(MagickColors.Red, 60, 40) { Orientation = Orientation.RightTop })
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.DateTimeOriginal, "2024:03:04 12:30:00");
            exif.SetValue(ExifTag.OffsetTimeOriginal, "-05:00");
            exif.SetValue(ExifTag.LensModel, "Prime");
            exif.SetValue(ExifTag.FNumber, new Rational(28, 10));
            exif.SetValue(ExifTag.ExposureTime, new Rational(1, 125));
            exif.SetValue(ExifTag.FocalLength, new Rational(50, 1));
            image.SetProfile(exif);
            image.Write(path, MagickFormat.Jpeg);
        }
        using var original = MagickSafeReader.Ping(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        var expected = CatalogExifExtractor.Extract(original);
        var (width, height) = MagickSafeReader.GetUprightSize(original);
        Assert.Equal((40u, 60u), (width, height));
        Assert.NotNull(expected.CapturedUtc);
        var damaged = temp.WriteFile("damaged.jpg");
        var held = temp.WriteFile("document.jpg", "%PDF-1.4");
        var missing = Path.Combine(temp.Path, "gone.jpg");
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(pool);
        var requests = 0;
        pool.RequestSent += _ => requests++;
        var batch = ViewDecoder.ReadBatch([new(path), new(damaged), new(held), new(missing), new(path, BrowseRead.Palette)]);
        Assert.Equal(1, requests);
        Assert.Equal(expected, batch[0].Header?.Exif);
        Assert.Null(batch[0].Palette);
        Assert.Null(batch[1].Header);
        Assert.Equal("PDF", batch[2].HeldType);
        Assert.Null(batch[3].Header);
        Assert.Equal("red", batch[4].Palette);
        var header = ViewDecoder.Ping(path, null, ".jpg");
        Assert.Equal(header, batch[4].Header);
        Assert.Equal(((int)width, (int)height), header.UprightSize);

        Assert.Equal(1, PhotoSortFacts.Fill([path]));
        Assert.True(PhotoSortFacts.TryGet(path, out var facts));
        Assert.Equal(header.UprightSize, (facts.Width, facts.Height));
        Assert.Equal(MetadataDate.FromExif(original.GetExifProfile()).Value?.UtcDateTime, facts.TakenUtc);
        var item = Assert.Single(AssetSmartFilterService.BuildIndex([path], readPalette: false));
        Assert.Equal("unknown", item.Palette);
        Assert.Equal("portrait", item.Orientation);
        Assert.Equal(expected.CapturedUtc, item.CapturedUtc);
    }

    [Fact]
    public void HeaderReplies_RejectUnexpectedCountsAndOversizedItems()
    {
        BrowseFile[] files = [new("unopened.jpg")];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        DecodeHostProtocol.WriteHeaders(writer, files);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            DecodeHostProtocol.ReadReply(reader, 0, [.. files, .. files], _ => { }));

        // The first item's byte length follows the reply kind and count.
        stream.Position = sizeof(byte) + sizeof(int);
        writer.Write(int.MaxValue);
        writer.Flush();
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() =>
            DecodeHostProtocol.ReadReply(reader, 0, files, _ => { }));
    }

    [Fact]
    public void AViewHeader_KeepsEveryExifFactAcrossThePipe()
    {
        var full = new PictureHeader(6000, 4000, Orientation.RightTop, MagickFormat.Jpeg)
        {
            Exif = new CatalogExifFacts(27.0998, -82.4543, null,
                "Canon", "EOS R6 Mark II", "RF 24-105mm F4 L", 400, 50, 2.8, 1 / 125d)
                .WithCaptured(new DateTimeOffset(2024, 3, 4, 12, 30, 0, TimeSpan.FromHours(-5))),
        };
        PictureHeader[] headers = [full, new(16, 12, Orientation.Undefined, MagickFormat.Png)];
        foreach (var header in headers)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                DecodeHostProtocol.WriteView(writer, ViewDecodeResult.None with { Header = header });
            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            var sent = DecodeHostProtocol.ReadReply(reader, 0).View?.Header;
            Assert.Equal(header, sent);
            // DateTimeOffset equality ignores the offset the camera wrote, so check it on its own.
            Assert.Equal(header.Exif.CapturedOffsetMinutes, sent?.Exif.CapturedOffsetMinutes);
            Assert.Equal(stream.Length, stream.Position);
        }
    }

    // A child that swaps its work folder for a junction can't point the sweep at someone else's files.
    [Fact]
    public void DeleteLeftovers_LeavesAJunctionsTarget_AtAnyLevelItChecks()
    {
        using var temp = TestDirectory.Create();
        var elsewhere = Directory.CreateDirectory(Path.Combine(temp.Path, "Documents")).FullName;
        var sentinel = Path.Combine(elsewhere, "letter.txt");
        File.WriteAllText(sentinel, "keep me");
        File.SetLastWriteTimeUtc(sentinel, DateTime.UtcNow.AddDays(-3));
        var link = Path.Combine(temp.Path, "DecodeHostOffline");
        CreateJunction(link, elsewhere);
        var parentLink = Path.Combine(temp.Path, "Images");
        CreateJunction(parentLink, temp.Path);

        DecodeHostPool.DeleteLeftovers(link);
        DecodeHostPool.DeleteLeftovers(Path.Combine(parentLink, "Documents"), foldersChecked: 2);

        Assert.Equal("keep me", File.ReadAllText(sentinel));
        Directory.Delete(link);
        Directory.Delete(parentLink);
    }

    private static void CreateJunction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit(30_000);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "The junction was not created.");
    }

    [Fact]
    public void AnEndedChildsLeftovers_InTheContainersTempFolder_AreSweptOnceOld()
    {
        // Windows points a contained child's TEMP here, whatever the viewer set, so ImageMagick's
        // configuration from every child the job ended at exit lands in this folder.
        var temp = OfflineSandbox.DecodeHost.TempFolder();
        Assert.NotNull(temp);
        Assert.EndsWith(Path.Combine("AC", "Temp"), temp, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(temp);

        var old = Directory.CreateDirectory(Path.Combine(temp, "images-test-old-" + Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(old.FullName, "configure.xml"), "<configuremap />");
        old.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
        var fresh = Directory.CreateDirectory(Path.Combine(temp, "images-test-fresh-" + Guid.NewGuid().ToString("N")));
        try
        {
            DecodeHostPool.DeleteLeftovers(temp);
            Assert.False(Directory.Exists(old.FullName));
            Assert.True(Directory.Exists(fresh.FullName));
        }
        finally
        {
            if (Directory.Exists(old.FullName))
                old.Delete(recursive: true);
            fresh.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderFacts_MissingOrRefusedHostLeavesFactsUnknown(bool refused)
    {
        using var temp = TestDirectory.Create();
        var path = CatalogServiceTests.WriteImageWithExif(temp.Path, "photo.jpg");
        using var pool = refused ? EndingHostPool() : null;
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(pool);
        WithNoLocalReads(temp.Path, () =>
        {
            Assert.Equal(1, PhotoSortFacts.Fill([path]));
            Assert.True(PhotoSortFacts.TryGet(path, out var facts));
            Assert.Null(facts.TakenUtc);
            Assert.Equal(0L, facts.Pixels);
            Assert.Empty(new GalleryStackService(_ => []).Build([path], TestContext.Current.CancellationToken));
            var item = Assert.Single(AssetSmartFilterService.BuildIndex([path]));
            Assert.False(item.MetadataRead);
            Assert.Equal("unknown", item.Palette);
            Assert.False(DuplicateFileFactsReader.Read(path).Metadata.IsReadable);
        });
    }

    private static void WithNoLocalReads(string folder, Action browse)
    {
        var local = new ConcurrentQueue<string>();
        var previous = MagickSafeReader.PathReadForTests.Value;
        MagickSafeReader.PathReadForTests.Value = path =>
        {
            if (string.Equals(folder, Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase))
                local.Enqueue(path);
        };
        try
        {
            browse();
            Assert.Empty(local);
        }
        finally
        {
            MagickSafeReader.PathReadForTests.Value = previous;
        }
    }

    [Fact]
    public void Decode_GivesThePixelsReadingInProcessWould()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "pattern.png", 300, 200);
        using var pool = new DecodeHostPool(HostPath());

        var decoded = pool.Decode(path, 128);

        var expected = ReadInProcess(path, 128);
        Assert.Equal((128, 85), (decoded.Width, decoded.Height));
        Assert.Equal(expected, decoded.Bgra);
    }

    // The app host alone can't start: the SDK copies it, its deps and runtimeconfig beside a project
    // that references the host without its assembly, and every thumbnail then failed.
    [Theory]
    [InlineData("Images.DecodeHost.exe")]
    [InlineData("Images.DecodeHost.exe", "Images.DecodeHost.deps.json", "Images.DecodeHost.runtimeconfig.json")]
    [InlineData("Images.DecodeHost.exe", "Images.DecodeHost.dll", "Images.DecodeHost.deps.json")]
    public void FindHost_IgnoresACopyThatCannotStart(params string[] files)
    {
        using var temp = TestDirectory.Create();
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(temp.Path, file), [0]);

        Assert.Null(DecodeHostPool.FindHost(temp.Path));
        var report = new StringBuilder();
        CliReport.AppendDecoderStatus(report, temp.Path);
        foreach (var file in DecodeHostPool.RequiredFiles)
            Assert.Contains($"{file}: {(files.Contains(file) ? "present" : "missing")}", report.ToString(), StringComparison.Ordinal);
    }

    // A build that isn't for one runtime keeps ImageMagick's native library under runtimes, listed in
    // runtimeTargets; leaving that folder closed stopped every decode in the container.
    [Fact]
    public void ProgramLayout_OpensTheRuntimesFolder_ABuildKeepsNativesIn()
    {
        using var temp = TestDirectory.Create();
        Directory.CreateDirectory(Path.Combine(temp.Path, "runtimes", "win-x64", "native"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "Unrelated"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "Holiday"));
        File.WriteAllText(Path.Combine(temp.Path, "Images.DecodeHost.deps.json"), """
            {"targets":{".NETCoreApp,Version=v10.0":{"Magick.NET-Q16-HDRI-AnyCPU/15.1.2":{
              "runtime":{"lib/net8.0/Magick.NET-Q16-HDRI-AnyCPU.dll":{}},
              "runtimeTargets":{"runtimes/win-x64/native/Magick.Native-Q16-HDRI-x64.dll":{"rid":"win-x64","assetType":"native"}}}}}}
            """);
        // Another program unpacked in the same folder, as in Downloads, names its own folder.
        File.WriteAllText(Path.Combine(temp.Path, "Other.deps.json"), """
            {"targets":{".NETCoreApp,Version=v10.0":{"Other/1.0.0":{
              "runtimeTargets":{"Holiday/win-x64/native/other.dll":{"rid":"win-x64","assetType":"native"}}}}}}
            """);

        var layout = ProgramLayout.Read(temp.Path, "Images.DecodeHost");

        Assert.Contains("runtimes", layout.Folders);
        Assert.DoesNotContain("Unrelated", layout.Folders);
        Assert.DoesNotContain("Holiday", layout.Folders);
        Assert.DoesNotContain("Other.exe", layout.Files);
        Assert.Contains("Magick.NET-Q16-HDRI-AnyCPU.dll", layout.Files);
    }

    [Fact]
    public void FindHost_UsesACompleteCopy()
    {
        using var temp = TestDirectory.Create();
        foreach (var file in new[] { "Images.DecodeHost.exe", "Images.DecodeHost.dll", "Images.DecodeHost.runtimeconfig.json" })
            File.WriteAllBytes(Path.Combine(temp.Path, file), [0]);

        Assert.Equal(Path.Combine(temp.Path, DecodeHostPool.HostFileName), DecodeHostPool.FindHost(temp.Path));
    }

    [Fact]
    public void Child_RunsAtLowIntegrity_AndEndsWithThePool()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "small.png", 16, 16);
        var pool = new DecodeHostPool(HostPath());
        var pid = 0;
        pool.RequestSent += id => pid = id;

        pool.Decode(path, 16);
        using var child = Process.GetProcessById(pid);

        Assert.Equal(LowIntegrity, IntegrityLevelOf(child));
        pool.Dispose();
        Assert.True(child.WaitForExit(5000), "The child outlived its pool.");
    }

    // V140-273: the child runs in the offline AppContainer with no capabilities, so no network, and
    // opens none of the user's files but the one the viewer hands it, while pictures still decode.
    [Fact]
    public void Child_RunsInTheOfflineAppContainer_AndCannotOpenAFileItWasNotHanded()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "photo.png", 64, 48);
        var secret = WritePicture(temp.Path, "secret.png", 16, 16);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var pid = 0;
        pool.RequestSent += id => pid = id;

        var decoded = pool.Decode(picture, 64);

        Assert.Equal((64, 48), (decoded.Width, decoded.Height));
        using (var child = Process.GetProcessById(pid))
        {
            Assert.Equal(1, TokenValue(child, TokenIsAppContainer));
            // The first field of the capability list is its length.
            Assert.Equal(0, TokenValue(child, TokenCapabilities));
        }

        // A slide request names its file and hands nothing; as a background read the child reads the
        // file's first bytes by that name before anything else.
        var unhanded = DecodeHostRequest.ForSlideInfo(secret) with { Background = true };
        using (var contained = DecodeHostProcess.Start(HostPath(), [], DecodeHostPool.DefaultMemoryLimitBytes, DecodeHostPool.WorkDirectory(sandboxed: true), TimeSpan.FromSeconds(60), sandboxed: true, NullLogger.Instance))
            Assert.Throws<UnauthorizedAccessException>(() => contained.Send(unhanded, TimeSpan.FromSeconds(60), null));

        // Outside the container the same read goes through, so the container is what refused it. That
        // child runs at low integrity from the same folder and with the same work folder as the
        // Explorer thumbnail decoder and the slide decoder, and still loads ImageMagick and writes its
        // temporary files after container children have started: Windows refuses a low-integrity
        // program outside a container any file or folder whose access list names one container.
        using (var outside = DecodeHostProcess.Start(HostPath(), [], DecodeHostPool.DefaultMemoryLimitBytes, DecodeHostPool.WorkDirectory(sandboxed: false), TimeSpan.FromSeconds(60), sandboxed: false, NullLogger.Instance))
        {
            Assert.IsNotType<UnauthorizedAccessException>(Record.Exception(() => outside.Send(unhanded, TimeSpan.FromSeconds(60), null)));
            var thumbnail = outside.Send(new DecodeHostRequest(picture, 32, 0) { Background = true }, TimeSpan.FromSeconds(60), null);
            Assert.Equal((32, 24), (thumbnail.Pixels!.Width, thumbnail.Pixels.Height));
        }
    }

    [Fact]
    public void OneChild_ServesPictureAfterPicture_AndSurvivesOneItCantDecode()
    {
        using var temp = TestDirectory.Create();
        var first = WritePicture(temp.Path, "first.png", 40, 30);
        var second = WritePicture(temp.Path, "second.png", 30, 40);
        var broken = temp.WriteFile("broken.png", "not a picture");
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var children = new HashSet<int>();
        pool.RequestSent += id => children.Add(id);

        pool.Decode(first, 64);
        Assert.Throws<DecodeHostException>(() => pool.Decode(broken, 64));
        Assert.Throws<IOException>(() => pool.Decode(Path.Combine(temp.Path, "missing.png"), 64));
        var decoded = pool.Decode(second, 64);

        Assert.Equal((30, 40), (decoded.Width, decoded.Height));
        Assert.Single(children);
    }

    [Fact]
    public void KillingTheChildMidDecode_FailsThatPicture_AndANewChildTakesTheNext()
    {
        using var temp = TestDirectory.Create();
        var small = WritePicture(temp.Path, "small.png", 16, 16);
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var children = new List<int>();
        var killNext = false;
        pool.RequestSent += id =>
        {
            children.Add(id);
            if (killNext)
                Process.GetProcessById(id).Kill();
        };
        pool.Decode(small, 16);

        killNext = true;
        var failure = Assert.Throws<DecodeHostException>(() => pool.Decode(large, 256));
        killNext = false;
        pool.Decode(small, 16);

        Assert.Contains("stopped", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, children.Count);
        Assert.Equal(children[0], children[1]);
        Assert.NotEqual(children[1], children[2]);
    }

    [Fact]
    public void ADecodePastTheDeadline_IsStopped()
    {
        using var temp = TestDirectory.Create();
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        using var pool = new DecodeHostPool(HostPath(), deadline: TimeSpan.FromMilliseconds(1));

        var failure = Assert.Throws<DecodeHostException>(() => pool.Decode(large, 256));

        Assert.Contains("took longer", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Job_CapsMemory_AndStartsNoFurtherProcess()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
                     "Start-Sleep -Milliseconds 500; " +
                     "try { $a = New-Object byte[] (512MB); 'allocated' } catch { 'refused memory' }; " +
                     "try { [Diagnostics.Process]::Start('cmd.exe', '/c exit') | Out-Null; 'started' } catch { 'refused process' }" })
            start.ArgumentList.Add(argument);

        using var child = job.Start(start);
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.Process.WaitForExit(60_000));

        Assert.Contains("refused memory", output, StringComparison.Ordinal);
        Assert.Contains("refused process", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Thumbnail_FromTheChild_IsTheSameFileAsOneReadInProcess()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "photo.png", 640, 480);
        using var pool = new DecodeHostPool(HostPath());
        var inChild = new ThumbnailCache(Path.Combine(temp.Path, "child"), pool);
        var inProcess = new ThumbnailCache(Path.Combine(temp.Path, "here"), ThumbnailCache.DefaultThumbSize, ThumbnailCache.DefaultDiskCapBytes);

        var fromChild = inChild.GenerateAndCache(path);
        var fromHere = inProcess.GenerateAndCache(path);

        Assert.NotNull(fromChild);
        Assert.NotNull(fromHere);
        Assert.Equal(File.ReadAllBytes(fromHere), File.ReadAllBytes(fromChild));
    }

    [Fact]
    public void Thumbnail_WhoseChildIsKilled_HasNoPicture_AndTheNextFileStillGetsOne()
    {
        using var temp = TestDirectory.Create();
        var large = WriteLargePng(temp.Path, "large.png", 4000, 3000);
        var small = WritePicture(temp.Path, "small.png", 64, 48);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var requests = 0;
        pool.RequestSent += id =>
        {
            if (++requests == 1)
                Process.GetProcessById(id).Kill();
        };
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), pool);

        Assert.Null(cache.GetOrCreateImageSource(large));
        Assert.NotNull(cache.GetOrCreateImageSource(small));
        // The file that stopped a decoder isn't tried again.
        Assert.Null(cache.GetOrCreateImageSource(large));
        Assert.Equal(2, requests);
    }

    // V140-251: an Explorer thumbnail is a background read, so PostScript named .tga is refused by
    // its first bytes before any decoder (and so Ghostscript) runs, and a real TGA still decodes.
    [Fact]
    public void ABackgroundRead_RefusesPostScriptNamedAsAPicture_AndStillDecodesARealOne()
    {
        using var temp = TestDirectory.Create();
        var disguised = temp.WriteFile("disguised.tga", "%!PS-Adobe-3.0\n0 0 moveto 100 100 lineto stroke showpage\n");
        var picture = WritePicture(temp.Path, "real.tga", 40, 30, MagickFormat.Tga);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);

        var refused = Assert.Throws<DecodeHostException>(() => pool.Decode(disguised, 64, background: true));
        var decoded = pool.Decode(picture, 64, background: true);

        Assert.StartsWith(nameof(BackgroundDecodeRefusedException) + ":", refused.Message, StringComparison.Ordinal);
        Assert.Equal(new BackgroundDecodeRefusedException("PS").Message, refused.Reason);
        Assert.False(refused.ChildStopped);
        Assert.Equal((40, 30), (decoded.Width, decoded.Height));
    }

    private const int LowIntegrity = 0x1000;

    // V140-94: opening a picture reads it in the child too, and shows what the viewer's own read shows.
    [Fact]
    public void OpeningAPicture_ThroughTheChild_ShowsWhatReadingInTheViewerShows()
    {
        using var temp = TestDirectory.Create();
        var still = WritePicture(temp.Path, "still.tga", 300, 200, MagickFormat.Tga);
        // Wider than the 8192 px a thumbnail request may ask for.
        var wide = WritePicture(temp.Path, "wide.tga", 9000, 40, MagickFormat.Tga);
        var pages = WriteFrames(temp.Path, "pages.tif", MagickFormat.Tiff);
        var animation = WriteFrames(temp.Path, "moving.gif", MagickFormat.Gif);
        using var pool = new DecodeHostPool(HostPath());
        var requests = 0;
        pool.RequestSent += _ => Interlocked.Increment(ref requests);
        var cases = new List<(string Path, int Page)> { (still, 0), (wide, 0), (pages, 1), (animation, 0) };
        // A document is drawn by Ghostscript, which a build stages only where its download is allowed.
        if (CodecRuntime.Configure().GhostscriptAvailable)
            cases.Add((temp.WriteFile("two-pages.pdf", TwoPagePdf), 1));

        foreach (var (path, page) in cases)
        {
            ImageLoader.LoadResult inViewer;
            ImageLoader.LoadResult inChild;
            using (ViewDecoder.UsePool(null))
                inViewer = ImageLoader.Load(path, page);
            var before = requests;
            using (ViewDecoder.UsePool(pool))
                inChild = ImageLoader.Load(path, page);

            var name = Path.GetFileName(path);
            Assert.True(requests > before, $"{name} was never read in the child.");
            Assert.Contains("Magick.NET", inViewer.DecoderUsed, StringComparison.Ordinal);
            Assert.Equal(inViewer.DecoderUsed, inChild.DecoderUsed);
            Assert.Equal(inViewer.Pages, inChild.Pages);
            Assert.Equal(PixelsOf(inViewer.Image), PixelsOf(inChild.Image));
            Assert.Equal(inViewer.Animation?.Delays, inChild.Animation?.Delays);
            Assert.Equal(
                inViewer.Animation?.Frames.Select(PixelsOf).ToArray(),
                inChild.Animation?.Frames.Select(PixelsOf).ToArray());
        }

        using (ViewDecoder.UsePool(pool))
        {
            Assert.Equal((9000, 40), (ImageLoader.Load(wide).PixelWidth, ImageLoader.Load(wide).PixelHeight));
            Assert.Equal(new PageSequence(1, 3, "Page"), ImageLoader.Load(pages, 1).Pages);
            Assert.Equal(3, ImageLoader.Load(animation).Animation?.Frames.Count);
        }
    }

    [Fact]
    public void KillingTheChildWhileAPictureOpens_FailsThatOpen_AndTheNextOneOpens()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "big.tga", 3000, 2000, MagickFormat.Tga);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var kill = true;
        pool.RequestSent += id =>
        {
            if (kill)
                Process.GetProcessById(id).Kill();
        };
        using var chosen = ViewDecoder.UsePool(pool);

        var failure = Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(picture));
        kill = false;
        var opened = ImageLoader.Load(picture);

        Assert.Contains("stopped", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((3000, 2000), (opened.PixelWidth, opened.PixelHeight));
    }

    // Something about the PC keeps the child from starting: the picture is read in the viewer instead.
    [Fact]
    public void WarmingThePool_StartsOneChild_ThatTheFirstPictureThenUses()
    {
        using var temp = TestDirectory.Create();
        var path = WritePicture(temp.Path, "photo.tga", 64, 48, MagickFormat.Tga);
        using var pool = new DecodeHostPool(HostPath(), deadline: DecodeHostPool.ViewDeadline);

        pool.Warm();
        pool.Warm();
        Assert.Equal(1, pool.IdleHostCount);

        var opened = pool.DecodeView(new ViewDecodeRequest(ViewDecodeMode.Still, ".tga") { Bytes = File.ReadAllBytes(path) });

        Assert.Equal((64, 48), (opened.Frames[0].Width, opened.Frames[0].Height));
        Assert.Equal(1, pool.IdleHostCount);
    }

    [Fact]
    public void AChildThatCannotStart_RefusesThePictureWithoutReadingItHere()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "still.tga", 16, 12, MagickFormat.Tga);
        using var pool = new DecodeHostPool(Path.Combine(temp.Path, "nothing-here.exe"));
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(pool);
        var before = ViewDecoder.LocalDecodeCount;

        var failure = Assert.Throws<DecodeHostUnavailableException>(() => ImageLoader.Load(picture));

        Assert.Null(failure.MissingFile);
        Assert.False(string.IsNullOrWhiteSpace(failure.Reason));
        Assert.Equal(before, ViewDecoder.LocalDecodeCount);
    }

    [Fact]
    public void MissingHost_RefusesPicturesAndTiles_AndLetsThumbnailsRetry()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "still.tga", 16, 12, MagickFormat.Tga);
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), hostPool: null);
        using var chosen = ViewDecoder.UsePool(null);
        using var pyramid = TileService.UsePyramidPool(null);
        var before = ViewDecoder.LocalDecodeCount;
        using (DecodeHostPool.RequireIsolationForTests())
        {
            var failure = Assert.Throws<DecodeHostUnavailableException>(() => ImageLoader.Load(picture));
            Assert.NotNull(failure.MissingFile);
            Assert.Contains(failure.MissingFile, DecodeHostPool.RequiredFiles);
            Assert.Contains(failure.MissingFile, failure.Message, StringComparison.Ordinal);
            Assert.Equal(before, ViewDecoder.LocalDecodeCount);
            Assert.Throws<DecodeHostUnavailableException>(() => TileService.BuildPyramid(picture, Path.Combine(temp.Path, "tiles")));
            Assert.Null(cache.GenerateAndCache(picture));

            var batch = WatchFolderHost.CreateBatch(null);
            var preset = new BatchProcessorPreset("To PNG", ".png", 85, 0, 0);
            var result = batch.Run([picture], preset, Path.Combine(temp.Path, "out"), dryRun: false);
            Assert.False(Assert.Single(result.Items).Success);
        }

        Assert.NotNull(cache.GenerateAndCache(picture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsOpensAStillPng_WhenTheHostIsMissingOrRefuses(bool childRefuses)
    {
        using var temp = TestDirectory.Create();
        var picture = WriteLargePng(temp.Path, "still.png", 16, 12);
        using var pool = childRefuses ? EndingHostPool() : null;
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(pool);
        var before = ViewDecoder.LocalDecodeCount;

        var opened = ImageLoader.Load(picture);

        Assert.Equal("WIC", opened.DecoderUsed);
        Assert.Equal((16, 12), (opened.PixelWidth, opened.PixelHeight));
        Assert.Equal(before, ViewDecoder.LocalDecodeCount);
    }

    [Fact]
    public void WindowsFallback_RequiresSafeDimensionsAndAnEligibleFormat()
    {
        using var temp = TestDirectory.Create();
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        using var chosen = ViewDecoder.UsePool(null);
        // Windows recognizes the PNG signature even when the extension asks for an HEIC depth probe.
        var unknownDepth = WriteLargePng(temp.Path, "unknown.heic", 16, 12);
        var tooWide = WriteLargePng(temp.Path, "wide.png", MagickSecurityPolicy.RenderDimensionLimitPixels + 1, 1);
        var before = ViewDecoder.LocalDecodeCount;

        Assert.Throws<DecodeHostUnavailableException>(() => ImageLoader.Load(unknownDepth));
        Assert.Throws<DecodeHostUnavailableException>(() => ImageLoader.Load(tooWide));
        Assert.Equal(before, ViewDecoder.LocalDecodeCount);
    }

    [Fact]
    public void ADevelopStep_AlsoRequiresTheHostBeforeReadingSensorData()
    {
        using var temp = TestDirectory.Create();
        var picture = WriteLargePng(temp.Path, "preview.dng", 16, 12);
        using var chosen = ViewDecoder.UsePool(null);
        using var isolation = DecodeHostPool.RequireIsolationForTests();

        Assert.Throws<DecodeHostUnavailableException>(() => RawDevelopService.TryLoad(picture, RawDevelopPlan.Default));
    }

    [Fact]
    public void OnlyAVolumeWithoutPersistentAcls_SkipsAnUnsupportedGrant()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "still.tga", 16, 12, MagickFormat.Tga);
        // The test actually runs on NTFS. Give the container its ordinary access before simulating FAT.
        using (var setup = new DecodeHostPool(HostPath()))
            setup.Warm();

        using var pool = new DecodeHostPool(HostPath());
        using var isolation = DecodeHostPool.RequireIsolationForTests();
        var pid = 0;
        pool.RequestSent += id => pid = id;
        var previous = OfflineSandbox.TestAccess.Value;
        try
        {
            OfflineSandbox.TestAccess.Value = (true, () => throw new NotSupportedException("Cannot read access list."));
            var failure = Assert.Throws<DecodeHostUnavailableException>(() => pool.Decode(picture, 32));
            Assert.IsType<NotSupportedException>(failure.InnerException);
            Assert.Equal(0, pid);
            Assert.Contains(failure.Reason, DecodeHostPool.ProbeSandbox(pool.HostDirectory), StringComparison.Ordinal);

            OfflineSandbox.TestAccess.Value = (false, () => throw new NotSupportedException("Cannot read access list."));
            var decoded = pool.Decode(picture, 32);
            Assert.Equal((16, 12), (decoded.Width, decoded.Height));
            using var child = Process.GetProcessById(pid);
            Assert.Equal(1, TokenValue(child, TokenIsAppContainer));
        }
        finally
        {
            OfflineSandbox.TestAccess.Value = previous;
        }
    }

    // V140-139: the child cuts the tiles and the viewer writes them, and they match a build in the viewer.
    [Fact]
    public void APyramid_CutInTheChild_HasTheTilesOneCutInTheViewerHas_AndHeadersAreReadThere()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "wide.png", 600, 400);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        var requests = 0;
        pool.RequestSent += _ => Interlocked.Increment(ref requests);

        TilePyramidInfo fromChild;
        using (TileService.UsePyramidPool(pool))
            fromChild = TileService.BuildPyramid(picture, Path.Combine(temp.Path, "child"));
        TilePyramidInfo fromViewer;
        using (TileService.UsePyramidPool(null))
            fromViewer = TileService.BuildPyramid(picture, Path.Combine(temp.Path, "viewer"));

        Assert.Equal(1, requests);
        Assert.Equal(
            (fromViewer.SourceWidth, fromViewer.SourceHeight, fromViewer.MaxLevel, fromViewer.TotalTiles),
            (fromChild.SourceWidth, fromChild.SourceHeight, fromChild.MaxLevel, fromChild.TotalTiles));
        var tiles = Directory.GetFiles(fromViewer.CacheDirectory, "*.webp", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(fromViewer.CacheDirectory, file)).Order().ToArray();
        Assert.Equal(tiles, Directory.GetFiles(fromChild.CacheDirectory, "*.webp", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(fromChild.CacheDirectory, file)).Order().ToArray());
        foreach (var tile in new[] { Path.Combine("10", "0_0.webp"), Path.Combine("10", "2_1.webp"), Path.Combine("4", "0_0.webp") })
        {
            using var expected = MagickSafeReader.Read(Path.Combine(fromViewer.CacheDirectory, tile));
            using var actual = MagickSafeReader.Read(Path.Combine(fromChild.CacheDirectory, tile));
            Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
            using var expectedPixels = expected.GetPixels();
            using var actualPixels = actual.GetPixels();
            var a = expectedPixels.ToByteArray(PixelMapping.RGB)!;
            var b = actualPixels.ToByteArray(PixelMapping.RGB)!;
            Assert.True(a.Zip(b).All(pair => Math.Abs(pair.First - pair.Second) <= 4), $"Tile {tile} differs.");
        }

        using (ViewDecoder.UsePool(pool))
            Assert.Equal((600, 400), ImageLoader.QuickDimensions(picture));
        Assert.Equal(2, requests);
    }

    [Fact]
    public void KillingTheChildMidPyramid_RemovesTheHalfBuiltTiles_AndThePictureShowsAtFitSizeWithANote()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "huge.png", 1200, 900);
        using var pool = new DecodeHostPool(HostPath(), maxHosts: 1);
        pool.RequestSent += id => Process.GetProcessById(id).Kill();
        var cacheRoot = Path.Combine(temp.Path, "tiles");
        using var chosen = TileService.UsePyramidPool(pool);

        Assert.Throws<DecodeHostException>(() => TileService.BuildPyramid(picture, cacheRoot));
        var shown = ImageLoader.LoadTilePyramid(picture, 0);

        Assert.Empty(Directory.GetDirectories(cacheRoot));
        Assert.Null(shown.TilePyramid);
        Assert.Equal((1200, 900), (shown.PixelWidth, shown.PixelHeight));
        Assert.Equal(Images.Localization.Strings.Get(nameof(Images.Localization.Strings.MainTilePyramidStopped)), shown.FallbackNote);
    }

    private static byte[] PixelsOf(System.Windows.Media.ImageSource source)
    {
        var bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(
            Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(source), System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    // Three frames of different colours: pages in a TIFF, an animation in a GIF.
    private static string WriteFrames(string directory, string name, MagickFormat format)
    {
        CodecRuntime.Configure();
        using var frames = new MagickImageCollection();
        foreach (var color in new[] { MagickColors.Firebrick, MagickColors.SeaGreen, MagickColors.RoyalBlue })
        {
            var frame = new MagickImage(color, 48, 32) { AnimationDelay = 12 };
            frames.Add(frame);
        }

        var path = Path.Combine(directory, name);
        frames.Write(path, format);
        return path;
    }

    // V140-272: a decoder that can't lower its integrity reads no request and sends nothing, not
    // even its hello, and ends; one that gets there says hello before anything else.
    [Fact]
    public void AHostThatCantLowerItsIntegrity_ReadsNothing_AndEnds()
    {
        using var requests = new MemoryStream();
        using (var writer = new BinaryWriter(requests, Encoding.UTF8, leaveOpen: true))
            DecodeHostProtocol.WriteRequest(writer, new DecodeHostRequest(@"C:\photo.png", 64, 0));
        requests.Position = 0;
        using var replies = new MemoryStream();

        var exit = DecodeHostServer.Run(requests, replies, () => "Access is denied.");

        Assert.Equal(DecodeHostServer.IntegrityNotLowered, exit);
        Assert.Equal(0, requests.Position);
        Assert.Equal(0, replies.Length);

        requests.Position = requests.Length;
        Assert.Equal(0, DecodeHostServer.Run(requests, replies, () => null));
        using var hello = new BinaryReader(new MemoryStream(replies.ToArray()));
        Assert.Equal(DecodeHostProtocol.Version, DecodeHostProtocol.ReadHello(hello));
        Assert.Equal(-1, hello.PeekChar());
    }

    // V140-272: a reply that makes no sense retires its decoder, and a decoder from another build is
    // refused before it's sent a file. PowerShell stands in for the decoder and writes the bytes.
    [Fact]
    public void AMalformedReply_RetiresTheHost_AndAHostOfAnotherVersionIsRefused()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "photo.png", 64, 48);

        // A good hello, then an error reply whose name has a length longer than five bytes can say.
        using (var pool = StandInHostPool([.. Hello(DecodeHostProtocol.Version), 1, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]))
        {
            var children = new ConcurrentQueue<int>();
            pool.RequestSent += children.Enqueue;

            var failure = Assert.Throws<DecodeHostException>(() => pool.Decode(picture, 64));

            Assert.Contains("can't be read", failure.Message, StringComparison.Ordinal);
            Assert.Equal(0, pool.IdleHostCount);
            Assert.True(HasEnded(Assert.Single(children)), "The decoder that sent the bad reply is still running.");
        }

        using (var pool = StandInHostPool(Hello(99)))
        {
            var sent = 0;
            pool.RequestSent += _ => Interlocked.Increment(ref sent);

            var refused = Assert.Throws<DecodeHostRefusedException>(() => pool.Decode(picture, 64));

            Assert.Contains("protocol 99", refused.Message, StringComparison.Ordinal);
            Assert.Equal(0, sent);
            Assert.Equal(0, pool.IdleHostCount);
        }
    }

    // V140-300: a decoder that is there but refuses to start (it ends before its hello, as one that
    // can't lower its integrity does, or it comes from another build) leaves the picture unread:
    // the viewer neither opens nor cuts it itself, and the open fails with the refusal.
    [Fact]
    public void AHostThatRefusesToStart_LeavesThePictureUnread_InsteadOfReadingItInTheViewer()
    {
        using var temp = TestDirectory.Create();
        var picture = WritePicture(temp.Path, "still.tga", 64, 48, MagickFormat.Tga);
        var wide = WritePicture(temp.Path, "wide.png", 600, 400);
        var cacheRoot = Path.Combine(temp.Path, "tiles");

        using var isolation = DecodeHostPool.RequireIsolationForTests();
        foreach (var refusing in new[] { EndingHostPool(), StandInHostPool(Hello(99)) })
        {
            using (refusing)
            {
                Exception? opened;
                using (ViewDecoder.UsePool(refusing))
                    opened = Record.Exception(() => ImageLoader.Load(picture));
                using (TileService.UsePyramidPool(refusing))
                    Assert.Throws<DecodeHostRefusedException>(() => TileService.BuildPyramid(wide, cacheRoot));

                Assert.NotNull(DecodeHostRefusedException.FindIn(opened));
                Assert.Empty(Directory.GetDirectories(cacheRoot));
            }
        }
    }

    /// <summary>A decoder that ends before its hello, as one that can't lower its integrity does (V140-272).</summary>
    internal static DecodeHostPool EndingHostPool()
        => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), maxHosts: 1) { HostArguments = ["/c", "exit 3"] };

    private static byte[] Hello(byte version) => [(byte)'I', (byte)'M', (byte)'D', (byte)'H', version];

    private static DecodeHostPool StandInHostPool(byte[] replies)
        => new(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), maxHosts: 1, deadline: TimeSpan.FromSeconds(120))
        {
            HostArguments =
            [
                "-NoProfile", "-NonInteractive", "-Command",
                "$o = [Console]::OpenStandardOutput(); " +
                $"$b = [Convert]::FromBase64String('{Convert.ToBase64String(replies)}'); " +
                "$o.Write($b, 0, $b.Length); $o.Flush(); Start-Sleep -Seconds 300",
            ],
        };

    private static bool HasEnded(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(10_000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    internal static string HostPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        var path = Path.Combine(
            directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root."),
            "src", "Images.DecodeHost", "bin", configuration, "net10.0-windows10.0.22621.0", DecodeHostPool.HostFileName);
        return File.Exists(path) ? path : throw new FileNotFoundException("The decode host was not built.", path);
    }

    // Pixels with a different value in every channel, built directly so no coder is involved.
    private const string TwoPagePdf = """
        %PDF-1.4
        1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj
        2 0 obj<</Type/Pages/Kids[3 0 R 4 0 R]/Count 2>>endobj
        3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 100 100]>>endobj
        4 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 100 100]/Contents 5 0 R>>endobj
        5 0 obj<</Length 27>>stream
        1 0 0 rg 0 0 100 100 re f
        endstream endobj
        trailer<</Root 1 0 R>>
        %%EOF
        """;

    private static string WritePicture(string directory, string name, int width, int height, MagickFormat format = MagickFormat.Png)
    {
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 3;
            pixels[i] = (byte)(x * 255 / Math.Max(1, width - 1));
            pixels[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
            pixels[i + 2] = (byte)((x + y) % 256);
        }

        CodecRuntime.Configure();
        using var image = new MagickImage();
        image.ReadPixels(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
        var path = Path.Combine(directory, name);
        image.Write(path, format);
        return path;
    }

    // A plain grey PNG written row by row, so a large picture costs this process almost nothing.
    private static string WriteLargePng(string directory, string name, int width, int height)
    {
        var path = Path.Combine(directory, name);
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 2; // truecolour
        WriteChunk(file, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            Array.Fill(row, (byte)128, 1, width * 3);
            for (var y = 0; y < height; y++)
                zlib.Write(row);
        }

        WriteChunk(file, "IDAT"u8, compressed.ToArray());
        WriteChunk(file, "IEND"u8, []);
        return path;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, byte[] data)
    {
        var length = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var typed = new byte[4 + data.Length];
        type.CopyTo(typed);
        data.CopyTo(typed, 4);
        stream.Write(typed);
        var crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        stream.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }

    private static byte[] ReadInProcess(string path, int maxEdge)
    {
        using var frames = MagickSafeReader.ReadCollection(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1, BackgroundColor = MagickColors.White });
        var image = frames[0];
        image.Resize(new MagickGeometry((uint)maxEdge, (uint)maxEdge) { Greater = true });
        using var pixels = image.GetPixels();
        return pixels.ToByteArray(PixelMapping.BGRA)!;
    }

    private static int IntegrityLevelOf(Process process)
    {
        const uint TokenQuery = 0x0008;
        const int TokenIntegrityLevel = 25;

        if (!OpenProcessToken(process.Handle, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const int TokenIsAppContainer = 29;
    private const int TokenCapabilities = 30;

    /// <summary>The first four bytes of one of the process token's information classes.</summary>
    private static int TokenValue(Process process, int informationClass)
    {
        const uint TokenQuery = 0x0008;

        if (!OpenProcessToken(process.Handle, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out var length);
            var buffer = Marshal.AllocHGlobal((int)Math.Max(length, 4));
            try
            {
                if (!GetTokenInformation(token, informationClass, buffer, Math.Max(length, 4), out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return Marshal.ReadInt32(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, uint length, out uint returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
