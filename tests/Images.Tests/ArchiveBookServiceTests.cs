using System.IO;
using System.IO.Compression;
using System.Buffers.Binary;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Services;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Writers;
using SharpCompress.Writers.SevenZip;
using SharpCryptographicException = SharpCompress.Common.CryptographicException;
using SystemCryptographicException = System.Security.Cryptography.CryptographicException;

namespace Images.Tests;

public sealed class ArchiveBookServiceTests
{
    [Fact]
    public void LoadPage_WithGeneratedCbz_NaturalSortsPages()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("page10.png", 0xFF, 0x00, 0x00),
            ("page2.png", 0x00, 0xFF, 0x00),
            ("page1.png", 0x00, 0x00, 0xFF));

        var names = ArchiveBookService.ListPageNames(archivePath);
        var second = ArchiveBookService.LoadPage(archivePath, requestedPageIndex: 1);

        Assert.Equal(["page1.png", "page2.png", "page10.png"], names);
        Assert.Equal("page2.png", second.EntryName);
        Assert.Equal(1, second.PageIndex);
        Assert.Equal(3, second.PageCount);
        Assert.False(second.IsCover);
        Assert.NotEmpty(second.Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_WhenAPageHoldsADocument_RefusesIt(bool spread)
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            WriteBytesEntry(archive, "01.jpg", [.. "%!PS-Adobe-3.0\nshowpage"u8]);

        var error = Assert.Throws<NotSupportedException>(() => ImageLoader.Load(archivePath, archiveSpreadMode: spread));

        Assert.Contains("PS content", error.Message);
    }

    [Fact]
    public void LoadPage_WithGeneratedCb7_UsesManagedArchiveAdapterAndNaturalSortsPages()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cb7");
        WriteSevenZipArchive(
            archivePath,
            ("page10.png", 0xFF, 0x00, 0x00),
            ("page2.png", 0x00, 0xFF, 0x00),
            ("page1.png", 0x00, 0x00, 0xFF));

        var names = ArchiveBookService.ListPageNames(archivePath);
        var second = ArchiveBookService.LoadPage(archivePath, requestedPageIndex: 1);

        Assert.Equal(["page1.png", "page2.png", "page10.png"], names);
        Assert.Equal("page2.png", second.EntryName);
        Assert.Equal(1, second.PageIndex);
        Assert.Equal(3, second.PageCount);
        Assert.NotEmpty(second.Bytes);
    }

    [Theory]
    [InlineData(".rar")]
    [InlineData(".cbr")]
    [InlineData(".7z")]
    [InlineData(".cb7")]
    public void SupportedArchiveExtensions_IncludeManagedArchiveBooks(string extension)
    {
        Assert.True(SupportedImageFormats.IsSupported($"book{extension}"));
        Assert.True(SupportedImageFormats.IsArchive($"book{extension}"));
    }

    [Fact]
    public void LoadPage_WhenArchiveHasExplicitCover_PromotesCoverBeforeNaturalPages()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("pages/page1.png", 0xFF, 0x00, 0x00),
            ("bonus/cover.png", 0x00, 0xFF, 0x00),
            ("pages/page2.png", 0x00, 0x00, 0xFF));

        var names = ArchiveBookService.ListPageNames(archivePath);
        var cover = ArchiveBookService.LoadPage(archivePath, requestedPageIndex: 0);

        Assert.Equal(["bonus/cover.png", "pages/page1.png", "pages/page2.png"], names);
        Assert.Equal("bonus/cover.png", cover.EntryName);
        Assert.True(cover.IsCover);
        Assert.Equal(0, cover.PageIndex);
        Assert.Equal(3, cover.PageCount);
    }

    [Fact]
    public void LoadSpread_KeepsExplicitCoverSingleThenPairsNaturalPages()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("pages/page1.png", 0xFF, 0x00, 0x00),
            ("pages/page2.png", 0x00, 0xFF, 0x00),
            ("cover.png", 0x00, 0x00, 0xFF),
            ("pages/page3.png", 0xFF, 0xFF, 0x00));

        var cover = ArchiveBookService.LoadSpread(archivePath, requestedPageIndex: 0);
        var middle = ArchiveBookService.LoadSpread(archivePath, requestedPageIndex: 2);
        var last = ArchiveBookService.LoadSpread(archivePath, requestedPageIndex: 3);

        Assert.False(cover.IsSpread);
        Assert.Equal(0, cover.PageIndex);
        Assert.Equal(["cover.png"], cover.Pages.Select(page => page.EntryName));

        Assert.True(middle.IsSpread);
        Assert.Equal(1, middle.PageIndex);
        Assert.Equal(["pages/page1.png", "pages/page2.png"], middle.Pages.Select(page => page.EntryName));

        Assert.False(last.IsSpread);
        Assert.Equal(3, last.PageIndex);
        Assert.Equal(["pages/page3.png"], last.Pages.Select(page => page.EntryName));
    }

    [Fact]
    public void ListPageNames_SkipsUnsafeUnsupportedAndRecursiveEntries()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "mixed.zip");

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            WritePngEntry(archive, "../evil.png", 0xFF, 0x00, 0x00);
            WritePngEntry(archive, "safe/page1.png", 0x00, 0xFF, 0x00);
            WriteBytesEntry(archive, "safe/inner.cbz", [0x50, 0x4B, 0x03, 0x04]);
            WriteBytesEntry(archive, "notes.txt", "not an image"u8.ToArray());
        }

        var names = ArchiveBookService.ListPageNames(archivePath);

        Assert.Equal(["safe/page1.png"], names);
    }

    [Fact]
    public void ListPageNames_WithGenerated7z_SkipsUnsupportedDocumentsAndRecursiveEntries()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "mixed.7z");

        using (var output = File.Create(archivePath))
        using (var writer = WriterFactory.OpenWriter(
                   output,
                   ArchiveType.SevenZip,
                   new SevenZipWriterOptions(CompressionType.LZMA)))
        {
            WritePngEntry(writer, "safe/page1.png", 0x00, 0xFF, 0x00);
            WriteBytesEntry(writer, "safe/inner.cb7", [0x37, 0x7A, 0xBC, 0xAF]);
            WriteBytesEntry(writer, "preview.pdf", "%PDF-1.7"u8.ToArray());
            WriteBytesEntry(writer, "notes.txt", "not an image"u8.ToArray());
        }

        var names = ArchiveBookService.ListPageNames(archivePath);

        Assert.Equal(["safe/page1.png"], names);
    }

    [Fact]
    public void ListPageNames_WhenManagedArchiveIsCorrupt_ReturnsEmptyList()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "broken.7z");
        File.WriteAllBytes(archivePath, [0x37, 0x7A, 0xBC, 0xAF]);

        var names = ArchiveBookService.ListPageNames(archivePath);

        Assert.Empty(names);
    }

    [Fact]
    public void LoadPage_WhenZipEntryCrcDoesNotMatch_ReportsCorruption()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "crc-mismatch.cbz");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("page.png", CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(CreatePngBytes(0x20, 0x80, 0xE0));
        }
        CorruptFirstZipEntryPayload(archivePath);

        var error = Assert.Throws<InvalidOperationException>(() => ArchiveBookService.LoadPage(archivePath, 0));

        Assert.Contains("Could not read archive", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoadPage_WhenZipIsCutShort_ReportsTheDamagedArchive()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "cut.cbz");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("page.png", CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(CreatePngBytes(0x20, 0x80, 0xE0));
        }
        var bytes = File.ReadAllBytes(archivePath);
        File.WriteAllBytes(archivePath, bytes[..(bytes.Length / 2)]);

        var error = Assert.Throws<InvalidOperationException>(() => ArchiveBookService.LoadPage(archivePath, 0));

        Assert.Contains("Could not read archive", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListPageNames_WhenArchiveExceedsEntryBudget_FailsWithinTimeout()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "entry-flood.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            for (var i = 0; i <= ArchiveBudgetPolicy.MaxEntryCount; i++)
                archive.CreateEntry($"notes/{i:D5}.txt");
        }

        var operation = Task.Run(() => Record.Exception(() => ArchiveBookService.ListPageNames(archivePath)));
        var error = await operation.WaitAsync(TimeSpan.FromSeconds(10));

        var exceeded = Assert.IsType<ArchiveBudgetExceededException>(error);
        Assert.Equal(ArchiveBudgetKind.EntryCount, exceeded.Budget);
        Assert.DoesNotContain("notes/", exceeded.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListPageNames_WhenPageExceedsCompressionRatio_FailsWithinTimeout()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "ratio-bomb.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("secret-page.png", CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(new byte[8 * 1024 * 1024]);
        }

        var operation = Task.Run(() => Record.Exception(() => ArchiveBookService.ListPageNames(archivePath)));
        var error = await operation.WaitAsync(TimeSpan.FromSeconds(10));

        var exceeded = Assert.IsType<ArchiveBudgetExceededException>(error);
        Assert.Equal(ArchiveBudgetKind.CompressionRatio, exceeded.Budget);
        Assert.DoesNotContain("secret-page", exceeded.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LoadPage_OpensABookSavedWithSevenZipsUltraPreset()
    {
        // 7-Zip 26.06 "a -t7z -mx=9" of one 4800x4800 gray BMP (69,120,054 bytes); it wrote a
        // 96 MiB LZMA2 dictionary, past SharpCompress's 64 MiB default.
        var archivePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "archives", "ultra-preset-book.cb7");

        var page = ArchiveBookService.LoadPage(archivePath, 0);

        Assert.Equal("page1.bmp", page.EntryName);
        Assert.Equal(69_120_054, page.Bytes.Length);
    }

    [Fact]
    public async Task ASolidArchive_WithAHugeEntryAheadOfPageOne_IsRefusedLikeABombPage_AndAnOrdinaryOneOpens()
    {
        // Both made by 7-Zip 26.06 with -ms=on -mx=5. The bomb is 10 KB: 64 MiB of zeros named
        // aaa-notes.txt, then page1.png, all in one block, so reading the page unpacks the zeros.
        var archives = Path.Combine(AppContext.BaseDirectory, "Fixtures", "archives");

        var operation = Task.Run(() => Record.Exception(() => ArchiveBookService.ListPageNames(Path.Combine(archives, "solid-ratio-bomb.cb7"))));
        var error = await operation.WaitAsync(TimeSpan.FromSeconds(10));

        var exceeded = Assert.IsType<ArchiveBudgetExceededException>(error);
        Assert.Equal(ArchiveBudgetKind.CompressionRatio, exceeded.Budget);
        Assert.DoesNotContain("notes", exceeded.Message, StringComparison.OrdinalIgnoreCase);

        var book = Path.Combine(archives, "solid-book.cb7");
        Assert.Equal(["page1.png", "page2.png"], ArchiveBookService.ListPageNames(book));
        Assert.Equal("page2.png", ArchiveBookService.LoadPage(book, 1).EntryName);
    }

    [Fact]
    public async Task LoadPage_WhenSevenZipDataIsCutShort_FailsWithinTimeout()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "cut.cb7");
        WriteCutSevenZipArchive(archivePath);

        var operation = Task.Run(() => Record.Exception(() => ArchiveBookService.LoadPage(archivePath, 0)));
        var error = await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("Could not read archive", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListPageNames_WhenZipHeaderPointsBackToItself_FinishesWithinTimeout()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "loop.cbz");
        WriteLoopingZipArchive(archivePath);

        var operation = Task.Run(() => ArchiveBookService.ListPageNames(archivePath));
        var names = await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(names);
    }

    [Fact]
    public void ArchiveBudgetPolicy_EnforcesNameAndAggregatePageBudgets()
    {
        var names = new ArchiveBudgetPolicy();
        var nameError = Assert.Throws<ArchiveBudgetExceededException>(() =>
            names.AccountEntry(new string('a', checked((int)ArchiveBudgetPolicy.MaxEntryNameBytes + 1))));

        var pages = new ArchiveBudgetPolicy();
        var pageError = Assert.Throws<ArchiveBudgetExceededException>(() =>
        {
            pages.AccountPage(ArchiveBudgetPolicy.MaxAggregatePageBytes, compressedSize: 0);
            pages.AccountPage(1, compressedSize: 0);
        });

        Assert.Equal(ArchiveBudgetKind.EntryNameBytes, nameError.Budget);
        Assert.Equal(ArchiveBudgetKind.AggregatePageBytes, pageError.Budget);
    }

    [Fact]
    public void LoadPage_WhenArchiveHasNoSupportedPages_ThrowsActionableError()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "empty.cbz");

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            WriteBytesEntry(archive, "notes.txt", "not an image"u8.ToArray());

        var ex = Assert.Throws<InvalidOperationException>(() => ArchiveBookService.LoadPage(archivePath, 0));

        Assert.Contains("does not contain supported image pages", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArchiveReadClassifier_TreatsCryptographicFailuresAsPasswordFailures()
    {
        var sharpCompress = new SharpCryptographicException("Bad password.");
        var system = new SystemCryptographicException("Bad password.");

        Assert.True(ArchiveBookService.IsArchiveReadException(sharpCompress));
        Assert.True(ArchiveBookService.IsArchivePasswordException(sharpCompress));
        Assert.True(ArchiveBookService.IsArchiveReadException(system));
        Assert.True(ArchiveBookService.IsArchivePasswordException(system));
    }

    [Fact]
    public void ImageLoader_LoadsGeneratedArchiveAsPageSequence()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("page1.png", 0xFF, 0x00, 0x00),
            ("page2.png", 0x00, 0xFF, 0x00));

        var first = ImageLoader.Load(archivePath);
        var second = ImageLoader.Load(archivePath, pageIndex: 1);

        Assert.Equal(6, first.PixelWidth);
        Assert.Equal(4, first.PixelHeight);
        Assert.NotNull(first.Pages);
        Assert.Equal(0, first.Pages.PageIndex);
        Assert.Equal(2, first.Pages.PageCount);
        Assert.Equal(1, first.Pages.PageSpan);

        Assert.Equal(6, second.PixelWidth);
        Assert.Equal(4, second.PixelHeight);
        Assert.NotNull(second.Pages);
        Assert.Equal(1, second.Pages.PageIndex);
        Assert.Equal(2, second.Pages.PageCount);
        Assert.Contains("archive page 2 of 2", second.DecoderUsed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImageLoader_LoadsArchiveSpreadAsCompositePageSequence()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("page1.png", 0xFF, 0x00, 0x00),
            ("page2.png", 0x00, 0xFF, 0x00),
            ("page3.png", 0x00, 0x00, 0xFF));

        var spread = ImageLoader.Load(archivePath, archiveSpreadMode: true);

        Assert.Equal(12, spread.PixelWidth);
        Assert.Equal(4, spread.PixelHeight);
        Assert.NotNull(spread.Pages);
        Assert.Equal(0, spread.Pages.PageIndex);
        Assert.Equal(3, spread.Pages.PageCount);
        Assert.Equal(2, spread.Pages.PageSpan);
        Assert.Equal("Pages", spread.Pages.Label);
        Assert.Contains("archive spread, pages 1-2 of 3", spread.DecoderUsed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ImageLoader_LoadsExplicitArchiveCoverWithDecoderProvenance()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        WriteArchive(
            archivePath,
            ("pages/page1.png", 0xFF, 0x00, 0x00),
            ("cover.png", 0x00, 0xFF, 0x00));

        var loaded = ImageLoader.Load(archivePath);

        Assert.NotNull(loaded.Pages);
        Assert.Equal(0, loaded.Pages.PageIndex);
        Assert.Contains("archive cover, page 1 of 2", loaded.DecoderUsed, StringComparison.OrdinalIgnoreCase);
    }

    // V120-03: SharpCompress 0.50.0 changed the Detection API. ArchiveBookService's CRC gate
    // (ManagedArchiveReader.ExpectedCrc) only verifies page checksums when the detected archive
    // type is Zip, Rar, or SevenZip, so a detection regression would silently disable CRC checks.
    // Pin the detected type for the CBZ and CB7 fixtures so such a regression fails a test.
    [Theory]
    [InlineData("book.cbz", ArchiveType.Zip)]
    [InlineData("book.cb7", ArchiveType.SevenZip)]
    public void Detection_PinsSharpCompressArchiveTypeForManagedBooks(string fileName, ArchiveType expected)
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, fileName);
        if (expected == ArchiveType.Zip)
            WriteArchive(archivePath, ("page1.png", 0x00, 0x00, 0xFF));
        else
            WriteSevenZipArchive(archivePath, ("page1.png", 0x00, 0x00, 0xFF));

        using var stream = File.OpenRead(archivePath);
        using var archive = ArchiveFactory.OpenArchive(stream, new SharpCompress.Readers.ReaderOptions());

        Assert.Equal(expected, archive.Type);
    }

    [Fact]
    public void LoadPage_WithValidCbz_PassesCrcVerificationAndReturnsExactBytes()
    {
        using var temp = TestDirectory.Create();
        var archivePath = Path.Combine(temp.Path, "book.cbz");
        var payload = CreatePngBytes(0x12, 0x34, 0x56);
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            WriteBytesEntry(archive, "page1.png", payload);

        // CRC verification is default-on in SharpCompress 0.50.0; a valid archive must not be rejected.
        var page = ArchiveBookService.LoadPage(archivePath, requestedPageIndex: 0);

        Assert.Equal(payload, page.Bytes);
    }

    private static void WriteArchive(string path, params (string Name, byte Red, byte Green, byte Blue)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, red, green, blue) in entries)
            WritePngEntry(archive, name, red, green, blue);
    }

    private static void WriteSevenZipArchive(string path, params (string Name, byte Red, byte Green, byte Blue)[] entries)
    {
        using var output = File.Create(path);
        using var writer = WriterFactory.OpenWriter(
            output,
            ArchiveType.SevenZip,
            new SevenZipWriterOptions(CompressionType.LZMA));
        foreach (var (name, red, green, blue) in entries)
            WritePngEntry(writer, name, red, green, blue);
    }

    /// <summary>
    /// Removes more of the packed data than the index behind it is long, so the decoder meets the
    /// end of the file where the next block should start.
    /// </summary>
    private static void WriteCutSevenZipArchive(string path)
    {
        const int startHeaderLength = 32;

        var noise = new byte[1024 * 1024];
        new Random(1).NextBytes(noise);
        using var output = new MemoryStream();
        using (var writer = WriterFactory.OpenWriter(output, ArchiveType.SevenZip, new SevenZipWriterOptions(CompressionType.LZMA2) { LeaveStreamOpen = true }))
            writer.Write("page1.png", new MemoryStream(noise), DateTime.UnixEpoch);

        var bytes = output.ToArray();
        var indexOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12));
        var index = bytes.AsSpan(startHeaderLength + indexOffset);
        var secondBlock = GetLzma2BlockLength(bytes.AsSpan(startHeaderLength));
        var kept = secondBlock + GetLzma2BlockLength(bytes.AsSpan(startHeaderLength + secondBlock)) - index.Length;
        var start = bytes.AsSpan(0, startHeaderLength).ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(start.AsSpan(12), kept);
        BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(8), Crc32Checksum.Compute(start.AsSpan(12, 20)));
        File.WriteAllBytes(path, [.. start, .. bytes.AsSpan(startHeaderLength, kept), .. index]);
    }

    private static int GetLzma2BlockLength(ReadOnlySpan<byte> block)
        => block[0] < 0x80
            ? 3 + BinaryPrimitives.ReadUInt16BigEndian(block[1..]) + 1
            : (block[0] < 0xC0 ? 5 : 6) + BinaryPrimitives.ReadUInt16BigEndian(block[3..]) + 1;

    /// <summary>One entry whose 64-bit size is negative by the length of its own header.</summary>
    private static void WriteLoopingZipArchive(string path)
    {
        var name = "page1.png"u8;
        var extra = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(extra, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2), 8);
        BinaryPrimitives.WriteInt64LittleEndian(extra.AsSpan(4), -(30 + name.Length + extra.Length));

        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0x04034B50u);
        writer.Write((ushort)20);
        writer.Write(new byte[6]);
        writer.Write((ushort)0x21);
        writer.Write(0u);
        writer.Write(uint.MaxValue);
        writer.Write(0u);
        writer.Write((ushort)name.Length);
        writer.Write((ushort)extra.Length);
        writer.Write(name);
        writer.Write(extra);

        // The end record says the directory starts at that entry.
        writer.Write(0x06054B50u);
        writer.Write(new byte[4]);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(new byte[10]);
    }

    private static void WritePngEntry(ZipArchive archive, string name, byte red, byte green, byte blue)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(CreatePngBytes(red, green, blue));
    }

    private static void WriteBytesEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void WritePngEntry(IWriter writer, string name, byte red, byte green, byte blue)
    {
        using var encoded = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap(red, green, blue)));
        encoder.Save(encoded);
        encoded.Position = 0;

        writer.Write(name, encoded, null);
    }

    private static void WriteBytesEntry(IWriter writer, string name, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        writer.Write(name, stream, null);
    }

    private static BitmapSource CreateBitmap(byte red, byte green, byte blue)
    {
        const int width = 6;
        const int height = 4;
        const int stride = width * 4;
        var pixels = new byte[stride * height];

        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = blue;
            pixels[i + 1] = green;
            pixels[i + 2] = red;
            pixels[i + 3] = 0xFF;
        }

        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] CreatePngBytes(byte red, byte green, byte blue)
    {
        using var encoded = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CreateBitmap(red, green, blue)));
        encoder.Save(encoded);
        return encoded.ToArray();
    }

    private static void CorruptFirstZipEntryPayload(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 30);
        Assert.Equal(0x04034B50u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));

        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(26, 2));
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28, 2));
        var payloadOffset = 30 + nameLength + extraLength;
        Assert.InRange(payloadOffset, 0, bytes.Length - 1);
        bytes[payloadOffset + 8] ^= 0x5A;
        File.WriteAllBytes(path, bytes);
    }
}
