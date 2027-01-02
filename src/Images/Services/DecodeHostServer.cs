using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ImageMagick;
using Images.Localization;
using Microsoft.Win32.SafeHandles;

namespace Images.Services;

/// <summary>
/// The child side of <see cref="DecodeHostPool"/>, run by Images.DecodeHost.exe. It answers one
/// request at a time until the parent closes the pipe: the parent sends a path, the longest edge it
/// wants and a frame number; this sends back that frame as straight BGRA pixels, or the error.
/// With the OpenSlide Lab Pack staged it also describes whole-slide images and reads their tiles.
/// It also runs the viewer's own reads (<see cref="ViewDecoder"/>), so opening a picture with
/// ImageMagick or Ghostscript happens here too.
/// </summary>
public static class DecodeHostServer
{
    /// <summary>The exit code of a decoder that couldn't lower its integrity, and so read nothing.</summary>
    public const int IntegrityNotLowered = 3;

    public static int Run(Stream input, Stream output) => Run(input, output, LowerIntegrity);

    /// <param name="lowerIntegrity">Lowers this process to low integrity; returns null, or why it couldn't.</param>
    internal static int Run(Stream input, Stream output, Func<string?> lowerIntegrity)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(lowerIntegrity);

        // Before any file is read: a decoder bug then runs at low integrity, where it can't write to
        // the user's files or open other programs' processes. Reading still works. V140-272: a
        // decoder that can't get there reads nothing. It says why and ends before the first request,
        // and the parent, which waits for its hello, never sends it a file.
        if (lowerIntegrity() is { } error)
        {
            Console.Error.WriteLine($"Could not lower the decoder's integrity level: {error}");
            return IntegrityNotLowered;
        }

        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        DecodeHostProtocol.WriteHello(writer);
        writer.Flush();
        while (DecodeHostProtocol.TryReadRequest(reader) is { } request)
        {
            var sentBigPicture = false;
            // V140-273: in the offline AppContainer this child can't open the user's files, so the
            // viewer opens the request's file and puts a read-only handle to it here. It's closed
            // once the reply is sent, whatever the request did with it.
            using var handed = HandedFile.Use(request);
            try
            {
                // V140-251: a read nobody asked for, such as an Explorer thumbnail, never reaches
                // Ghostscript or a held decoder, whatever the file is called. The check reads the
                // first bytes the way ImageMagick picks its decoder, before any decoder runs.
                if (request.Background && BackgroundDecodePolicy.GetHeldType(request.Path) is { } held)
                    throw new BackgroundDecodeRefusedException(held);

                if (request.Files is not null || request.Kind.IsArchive())
                {
                    // Use the viewer's language, including an override selected after startup.
                    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(request.Culture);
                    Strings.Culture = CultureInfo.GetCultureInfo(request.Language);
                }

                if (request.Files is { } files)
                {
                    DecodeHostProtocol.WriteHeaders(writer, files);
                }
                else if (request.Kind.IsArchive())
                {
                    sentBigPicture = WriteArchive(writer, request);
                }
                else if (request.Kind == DecodeHostRequestKind.SlideInfo)
                {
                    DecodeHostProtocol.WriteText(writer, SlideHostReader.Describe(request.Path));
                }
                else if (request.Kind == DecodeHostRequestKind.View)
                {
                    sentBigPicture = WriteView(writer, request);
                }
                else if (request.Kind == DecodeHostRequestKind.Pyramid)
                {
                    WritePyramid(writer, request);
                    sentBigPicture = true;
                }
                else if (request.Kind is DecodeHostRequestKind.Source or DecodeHostRequestKind.RawAsShot or DecodeHostRequestKind.RawAuto)
                {
                    WriteSource(writer, request);
                    sentBigPicture = true;
                }
                else
                {
                    var (width, height, pixels) = request.Kind switch
                    {
                        DecodeHostRequestKind.SlideRegion => SlideHostReader.ReadRegion(
                            request.Path, request.Region ?? throw new InvalidDataException(Strings.DecodeHostSlideRequestCameWithoutRegion), request.Profile),
                        DecodeHostRequestKind.SlideAssociated => SlideHostReader.ReadAssociated(
                            request.Path, request.Name ?? throw new InvalidDataException(Strings.DecodeHostAssociatedImageRequestCameWithoutName), request.MaxSize, request.Profile),
                        _ => Decode(request),
                    };
                    DecodeHostProtocol.WritePixels(writer, width, height, pixels);
                }
            }
            catch (ArchiveBudgetExceededException ex) when (request.Kind.IsArchive())
            {
                DecodeHostProtocol.WriteArchiveBudgetError(writer, ex);
            }
            catch (ArchiveBookService.ArchivePasswordRequiredException ex) when (request.Kind.IsArchive())
            {
                DecodeHostProtocol.WriteError(writer, nameof(ArchiveBookService.ArchivePasswordRequiredException), ex.EntryName);
            }
            // A partial batch can't be followed by an error frame. End the pipe instead.
            catch (Exception ex) when (request.Files is null)
            {
                DecodeHostProtocol.WriteError(writer, ex.GetType().Name, ex.Message);
            }

            writer.Flush();

            // The child for opening pictures waits minutes for the next one. Without this it would
            // sit on the last picture's pixels the whole time.
            if (sentBigPicture)
                GC.Collect();
        }

        return 0;
    }

    private const long BigPictureBytes = 16L * 1024 * 1024;

    private static bool WriteArchive(BinaryWriter writer, DecodeHostRequest request)
    {
        if (request.FileHandle == 0)
            throw new InvalidDataException(Strings.DecodeHostArchiveRequestNeedsFileHandle);

        if (request.Kind == DecodeHostRequestKind.ArchiveNames)
        {
            DecodeHostProtocol.WriteArchiveNames(writer, ArchiveBookService.ListPageNamesLocal(request.Path, request.Password));
            return false;
        }

        var pages = ArchiveBookService.ReadPagesLocal(request.Path, request.Frame, request.Password,
            spread: request.Kind == DecodeHostRequestKind.ArchiveSpread);
        DecodeHostProtocol.WriteArchivePages(writer, pages);
        return pages.Pages.Sum(page => (long)page.Bytes.Length) >= BigPictureBytes;
    }

    private static bool WriteView(BinaryWriter writer, DecodeHostRequest request)
    {
        var result = ViewDecoder.Decode(request.View ?? throw new InvalidDataException(Strings.DecodeHostViewRequestCameWithoutItsDetails));
        DecodeHostProtocol.WriteView(writer, result);
        return result.Frames.Sum(frame => (long)frame.Bgra.Length) >= BigPictureBytes;
    }

    /// <summary>
    /// V140-139: reads a picture too large to open whole, maps it like the viewer would, and sends
    /// its layout and then each tile's pixels as <see cref="TileService.CutTiles"/> cuts them. The
    /// viewer writes the tile cache, which this low-integrity child can't.
    /// </summary>
    private static void WritePyramid(BinaryWriter writer, DecodeHostRequest request)
    {
        using var source = MagickSafeReader.Read(
            request.Path,
            new MagickReadSettings { FrameIndex = (uint)Math.Max(0, request.Frame), FrameCount = 1 });
        var toneMapped = ToneMapService.ApplyIfNeeded(
            source, Path.GetExtension(request.Path), request.ToneMap, pngColor: PngColorChunks.ForFile(request.Path));
        var (width, height) = ((int)source.Width, (int)source.Height);
        DecodeHostProtocol.WritePyramidLayout(writer, new PyramidLayout(width, height, TileService.MaxLevelFor(width, height), toneMapped));
        var tiles = TileService.CutTiles(source, request.MaxSize, request.Overlap, (key, tile) =>
        {
            var (tileWidth, tileHeight, pixels) = ToBgra(tile);
            DecodeHostProtocol.WriteTile(writer, key, tileWidth, tileHeight, pixels);
        }, CancellationToken.None);
        DecodeHostProtocol.WritePyramidEnd(writer, tiles);
    }

    /// <summary>
    /// Reads a whole picture for a batch, saved edits or RAW development and sends it as
    /// MIFF, which keeps its bit depth, colours and metadata. The viewer reads back only that format.
    /// </summary>
    private static void WriteSource(BinaryWriter writer, DecodeHostRequest request)
    {
        using var image = request.Kind switch
        {
            DecodeHostRequestKind.RawAsShot => MagickSafeReader.ReadRawForDevelop(request.Path, RawWhiteBalance.AsShot),
            DecodeHostRequestKind.RawAuto => MagickSafeReader.ReadRawForDevelop(request.Path, RawWhiteBalance.Auto),
            _ => BatchProcessorService.ReadSource(request.Path),
        };
        DecodeHostProtocol.WriteSource(writer, image.Format, image.ToByteArray(MagickFormat.Miff));
    }

    /// <summary>Reads one frame the way a thumbnail has always read it, then shrinks it to the size asked for.</summary>
    internal static (int Width, int Height, byte[] Pixels) Decode(DecodeHostRequest request)
    {
        // A RAW file's own preview is enough for a thumbnail and skips decoding the sensor data.
        if (request.Frame == 0 && RawEmbeddedPreview.TryRead(request.Path, request.MaxSize) is { } preview)
        {
            using (preview)
                return Shrink(preview, request.MaxSize);
        }

        using var frames = MagickSafeReader.ReadCollection(request.Path, ThumbnailReadSettings(request.Path, request.Frame, request.MaxSize));
        if (frames.Count == 0)
            throw new InvalidOperationException(Strings.DecodeHostNoFrameWasDecoded);

        var frame = (MagickImage)frames[0];
        ThumbnailCache.ToneMapSceneLinear(frame, request.Path, request.MaxSize, request.ToneMap);
        ImageLoader.ConvertCameraAdobeRgbToSrgb(frame);
        return Shrink(frame, request.MaxSize);
    }

    /// <summary>
    /// How a thumbnail reads its frame, in the decode host. A JPEG is decoded at a reduced
    /// scale (libjpeg's DCT scaling) no smaller than twice <paramref name="maxEdge"/>, which the final
    /// resize then shrinks; other coders ignore the hint. It cut thumbnail CPU time by more than half
    /// in the benchmark in docs/perf.md. A JPEG smaller than the hint on either side gets no hint:
    /// ImageMagick's scale then works out to zero, and libjpeg decodes it at twice its size instead.
    /// </summary>
    internal static MagickReadSettings ThumbnailReadSettings(string path, int frame, int maxEdge)
    {
        var settings = new MagickReadSettings
        {
            FrameIndex = (uint)frame,
            FrameCount = 1,
            BackgroundColor = MagickColors.White
        };
        var hint = 2L * Math.Max(1, maxEdge);
        if (IsJpegAtLeast(path, hint))
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{hint}x{hint}");
        return settings;
    }

    private static bool IsJpegAtLeast(string path, long edge)
    {
        try
        {
            Span<byte> head = stackalloc byte[3];
            using (var stream = MagickSafeReader.OpenSharedRead(path))
            {
                if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length ||
                    head[0] != 0xFF || head[1] != 0xD8 || head[2] != 0xFF)
                    return false;
            }

            using var header = MagickSafeReader.Ping(path);
            return header.Width >= edge && header.Height >= edge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException)
        {
            // The read that follows reports the problem; it just goes without the hint.
            return false;
        }
    }

    private static (int Width, int Height, byte[] Pixels) Shrink(MagickImage image, int maxSize)
    {
        image.Resize(new MagickGeometry((uint)maxSize, (uint)maxSize) { Greater = true });
        return ToBgra(image);
    }

    private static (int Width, int Height, byte[] Pixels) ToBgra(MagickImage image)
    {
        // Pixels go out as red, green and blue, so CMYK, Lab and the like are converted the way the
        // WebP thumbnail encoder converts them. RGB and gray are sent as they are, as it leaves them.
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.scRGB or ColorSpace.Gray or
            ColorSpace.LinearGray or ColorSpace.Adobe98 or ColorSpace.DisplayP3 or ColorSpace.ProPhoto or ColorSpace.Transparent))
            image.ColorSpace = ColorSpace.sRGB;

        using var pixels = image.GetPixels();
        var bgra = pixels.ToByteArray(PixelMapping.BGRA)
            ?? throw new InvalidDataException(Strings.DecodeHostDecodedFrameHasNoPixels);
        return ((int)image.Width, (int)image.Height, bgra);
    }

    private static string? LowerIntegrity()
        => TryLowerIntegrity(out var error) ? null : error ?? Strings.DecodeHostUnknownError;

    private static bool TryLowerIntegrity(out string? error)
    {
        const uint TokenAdjustDefault = 0x0080;
        const uint TokenQuery = 0x0008;
        const int TokenIntegrityLevel = 25;
        const uint SeGroupIntegrity = 0x00000020;

        error = null;
        IntPtr sid = IntPtr.Zero;
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustDefault | TokenQuery, out var token))
        {
            error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }

        try
        {
            if (!ConvertStringSidToSid("S-1-16-4096", out sid))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            var label = new TokenMandatoryLabel { Sid = sid, Attributes = SeGroupIntegrity };
            var size = (uint)(Marshal.SizeOf<TokenMandatoryLabel>() + GetLengthSid(sid));
            if (!SetTokenInformation(token, TokenIntegrityLevel, ref label, size))
            {
                error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            return true;
        }
        finally
        {
            if (sid != IntPtr.Zero)
                LocalFree(sid);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSidToSid(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern uint GetLengthSid(IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(IntPtr token, int informationClass, ref TokenMandatoryLabel information, uint length);
}

/// <summary>
/// V140-273: the current file, including one item of a batch, as a handle the viewer opened and put into
/// this child. A decode host in the offline AppContainer can't open the user's files by name, so every
/// read of that path (<see cref="MagickSafeReader.OpenSharedRead"/>) gets a stream of its own over
/// the handle instead. Nothing else of the user's can be opened.
/// </summary>
internal static class HandedFile
{
    private const uint DuplicateSameAccess = 0x2;
    private static Handed? _current;

    private sealed record Handed(string Path, SafeFileHandle Handle);

    /// <summary>Hands <paramref name="request"/>'s file to the reads until disposed, which closes the handle.</summary>
    public static IDisposable? Use(DecodeHostRequest request)
        => Use(request.Path, request.FileHandle);

    internal static IDisposable? Use(string path, long fileHandle)
    {
        if (fileHandle == 0)
            return null;

        var handed = new Handed(path, new SafeFileHandle((IntPtr)fileHandle, ownsHandle: true));
        Volatile.Write(ref _current, handed);
        return new Scope(handed);
    }

    /// <summary>A stream of its own, from the start, over the handed file; null when <paramref name="path"/> isn't it.</summary>
    public static FileStream? TryOpen(string path)
    {
        if (Volatile.Read(ref _current) is not { } current || !string.Equals(current.Path, path, StringComparison.OrdinalIgnoreCase))
            return null;

        // Each stream gets its own handle, so closing one leaves the others and the request's open.
        if (!DuplicateHandle(GetCurrentProcess(), current.Handle, GetCurrentProcess(), out var copy, 0, false, DuplicateSameAccess))
            throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);

        var stream = new FileStream(copy, FileAccess.Read);
        // A copy shares the file position, which an earlier stream's reads moved.
        stream.Position = 0;
        return stream;
    }

    private sealed class Scope(Handed handed) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.CompareExchange(ref _current, null, handed);
            handed.Handle.Dispose();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess, out SafeFileHandle target, uint access, bool inherit, uint options);
}

internal enum DecodeHostRequestKind : byte
{
    Decode = 0,
    SlideInfo = 1,
    SlideRegion = 2,
    SlideAssociated = 3,
    View = 4,
    Pyramid = 5,
    Source = 6,
    // Same request and reply as Source, with LibRaw's develop settings.
    RawAsShot = 7,
    RawAuto = 8,
    Headers = 9,
    ArchiveNames = 10,
    ArchivePage = 11,
    ArchiveSpread = 12,
}

/// <summary>A whole picture read in the child for a batch: its format and the picture as MIFF bytes.</summary>
internal sealed record SourceReply(MagickFormat Format, byte[] Miff);

/// <summary>A tile pyramid's shape, which the child sends before its first tile.</summary>
internal sealed record PyramidLayout(int Width, int Height, int MaxLevel, bool ToneMapped);

/// <summary>How a pyramid reply ended: the tile count, or the error the child sent instead.</summary>
internal sealed record PyramidReply(int Tiles, string? ErrorKind = null, string? ErrorMessage = null);

internal sealed record DecodeHostRequest(string Path, int MaxSize, int Frame)
{
    public DecodeHostRequestKind Kind { get; init; }

    /// <summary>
    /// V140-273: the value, in the child, of a read-only handle to <see cref="Path"/> that the viewer
    /// opened and put there; 0 for none. The child reads the file through it (<see cref="HandedFile"/>).
    /// </summary>
    public long FileHandle { get; init; }

    public BrowseFile[]? Files { get; init; }
    public string Culture { get; init; } = "";
    public string Language { get; init; } = "";

    // Keep this out of the record's generated ToString().
    internal string? Password { get; init; }

    /// <summary>
    /// OpenSlide opens a slide by its name and reads the files beside it (a MIRAX slide is a folder
    /// of them), so a slide request gets no handle and its child runs outside the AppContainer.
    /// </summary>
    public bool OpensByName => Kind is DecodeHostRequestKind.SlideInfo or DecodeHostRequestKind.SlideRegion or DecodeHostRequestKind.SlideAssociated;

    /// <summary>
    /// A read nobody asked for (an Explorer thumbnail, a watch folder): the host refuses a file
    /// <see cref="BackgroundDecodePolicy"/> holds before any decoder sees it.
    /// </summary>
    public bool Background { get; init; }

    public SlideRegion? Region { get; init; }

    /// <summary>The associated image a <see cref="DecodeHostRequestKind.SlideAssociated"/> request asks for.</summary>
    public string? Name { get; init; }

    /// <summary>The ICC profile a slide read is converted to, or null to leave its colours alone.</summary>
    public byte[]? Profile { get; init; }

    /// <summary>The viewer read a <see cref="DecodeHostRequestKind.View"/> request carries.</summary>
    public ViewDecodeRequest? View { get; init; }

    /// <summary>How a <see cref="DecodeHostRequestKind.Decode"/> request maps an EXR, Radiance HDR or PFM picture, and a pyramid any HDR one.</summary>
    public ToneMapChoice ToneMap { get; init; }

    /// <summary>The pixels a <see cref="DecodeHostRequestKind.Pyramid"/> tile shares with each neighbour; its size is <see cref="MaxSize"/>.</summary>
    public int Overlap { get; init; }

    public static DecodeHostRequest ForPyramid(string path, int pageIndex, int tileSize, int overlap, ToneMapChoice toneMap)
        => new(path, tileSize, pageIndex) { Kind = DecodeHostRequestKind.Pyramid, Overlap = overlap, ToneMap = toneMap };

    public static DecodeHostRequest ForSlideInfo(string path) => new(path, 1, 0) { Kind = DecodeHostRequestKind.SlideInfo };

    public static DecodeHostRequest ForSlideRegion(string path, SlideRegion region, byte[]? profile = null)
        => new(path, Math.Max(region.OutputWidth, region.OutputHeight), 0) { Kind = DecodeHostRequestKind.SlideRegion, Region = region, Profile = profile };

    public static DecodeHostRequest ForSlideAssociated(string path, string name, int maxEdge, byte[]? profile = null)
        => new(path, maxEdge, 0) { Kind = DecodeHostRequestKind.SlideAssociated, Name = name, Profile = profile };

    public static DecodeHostRequest ForView(ViewDecodeRequest view)
        => new(view.Path ?? "", view.MaxEdge, view.PageIndex) { Kind = DecodeHostRequestKind.View, View = view };

    public static DecodeHostRequest ForSource(string path, bool background)
        => new(path, 0, 0) { Kind = DecodeHostRequestKind.Source, Background = background };
}

/// <summary>
/// What crosses the pipe. The decoder speaks first, once it runs at low integrity: the four bytes
/// "IMDH" and the protocol <see cref="Version"/>. A request is the path, the longest edge, the
/// frame, its kind, whether it's a background read (one byte, 1 for <see cref="DecodeHostRequest.Background"/>)
/// and the handle to the file the viewer put in the child (eight bytes, 0 for none); a
/// thumbnail decode adds its tone map operator and view, a slide region adds its rectangle and
/// output size, an associated image its name, and both of those then carry a target colour profile
/// as its length (0 for none) and its bytes. A view request adds its read, the extension, whether
/// it's colour managed, the tone map operator and view, the display's label and profile, and the
/// file's bytes (length 0 for a read by path). A reply starts with a byte: 0 and then width,
/// height and the BGRA bytes; 1 and then the error's type and message; 2 and a slide's description;
/// 3 and a view read's frames with what it found out about the picture; 7 and a whole picture as
/// MIFF (a source request); 8 and a bounded list of folder facts, in request order. Archive
/// requests use the frame as the page index and add the culture, language and optional password.
/// Replies carry names (9), one or two pages (10), or the exceeded archive budget (11).
/// </summary>
internal static class DecodeHostProtocol
{
    private const byte Pixels = 0;
    private const byte Error = 1;
    private const byte Text = 2;
    private const byte View = 3;
    private const byte PyramidStart = 4;
    private const byte PyramidTile = 5;
    private const byte PyramidEnd = 6;
    private const byte Source = 7;
    private const byte Headers = 8;
    private const byte ArchiveNames = 9;
    private const byte ArchivePages = 10;
    private const byte ArchiveBudgetError = 11;
    public const int MaxBatch = 32;

    /// <summary>
    /// V140-272: this protocol's version. A decoder from another build may speak another one, and
    /// the parent refuses it rather than misread its replies. Version 2 (V140-273) added the file handle.
    /// Version 3 adds EXIF to view headers and batches of paths, read modes and read-only handles.
    /// Version 4 adds archive listings, pages and spreads.
    /// </summary>
    public const byte Version = 4;

    internal static bool IsArchive(this DecodeHostRequestKind kind)
        => kind is DecodeHostRequestKind.ArchiveNames or DecodeHostRequestKind.ArchivePage or DecodeHostRequestKind.ArchiveSpread;

    private static ReadOnlySpan<byte> HelloMark => "IMDH"u8;

    public static void WriteHello(BinaryWriter writer)
    {
        writer.Write(HelloMark);
        writer.Write(Version);
    }

    /// <summary>Reads a decoder's hello and returns the protocol version it speaks.</summary>
    public static byte ReadHello(BinaryReader reader)
    {
        var mark = reader.ReadBytes(HelloMark.Length);
        if (mark.Length < HelloMark.Length)
            throw new EndOfStreamException(Strings.DecodeHostDecoderEndedBeforeItSaidHello);
        if (!HelloMark.SequenceEqual(mark))
            throw new InvalidDataException(Strings.DecodeHostDecodersFirstBytesArentItsHello);
        return reader.ReadByte();
    }

    /// <summary>The largest file a view request carries; bigger ones are read by path.</summary>
    public const int MaxViewBytes = 1024 * 1024 * 1024;

    /// <summary>The largest ICC profile that crosses the pipe or is read from a slide.</summary>
    public const int MaxProfileBytes = 16 * 1024 * 1024;

    public static void WriteRequest(BinaryWriter writer, DecodeHostRequest request)
    {
        writer.Write(request.Path);
        writer.Write(request.MaxSize);
        writer.Write(request.Frame);
        writer.Write((byte)request.Kind);
        writer.Write(request.Background);
        writer.Write(request.FileHandle);
        if (request.Kind == DecodeHostRequestKind.Headers || request.Kind.IsArchive())
        {
            writer.Write(CultureInfo.CurrentCulture.Name);
            writer.Write((Strings.Culture ?? CultureInfo.CurrentUICulture).Name);
        }
        if (request.Kind == DecodeHostRequestKind.Headers)
        {
            if (request.Files is not { Length: > 0 and <= MaxBatch } files)
                throw new InvalidDataException(Strings.DecodeHostInvalidHeaderBatchSize);
            writer.Write(files.Length);
            foreach (var file in files)
            {
                writer.Write(file.Path);
                writer.Write((byte)file.Read);
                writer.Write(file.FileHandle);
            }
        }
        else if (request.Kind.IsArchive())
        {
            writer.Write(request.Password is not null);
            if (request.Password is not null)
                writer.Write(request.Password);
        }
        else if (request.Kind is DecodeHostRequestKind.Decode or DecodeHostRequestKind.Pyramid)
        {
            writer.Write((int)request.ToneMap.Operator);
            writer.Write((byte)request.ToneMap.View);
            if (request.Kind == DecodeHostRequestKind.Pyramid)
                writer.Write(request.Overlap);
        }
        else if (request.Kind == DecodeHostRequestKind.SlideRegion)
        {
            var region = request.Region ?? throw new ArgumentException(Strings.DecodeHostSlideRequestNeedsRegion, nameof(request));
            writer.Write(region.X);
            writer.Write(region.Y);
            writer.Write(region.Width);
            writer.Write(region.Height);
            writer.Write(region.OutputWidth);
            writer.Write(region.OutputHeight);
            WriteProfile(writer, request.Profile);
        }
        else if (request.Kind == DecodeHostRequestKind.SlideAssociated)
        {
            writer.Write(request.Name ?? throw new ArgumentException(Strings.DecodeHostAssociatedImageRequestNeedsName, nameof(request)));
            WriteProfile(writer, request.Profile);
        }
        else if (request.Kind == DecodeHostRequestKind.View)
        {
            var view = request.View ?? throw new ArgumentException(Strings.DecodeHostViewRequestNeedsItsDetails, nameof(request));
            writer.Write((byte)view.Mode);
            writer.Write(view.Extension);
            writer.Write(view.ColorManaged);
            writer.Write((int)view.ToneMapOperator);
            writer.Write((byte)view.ToneMapView);
            writer.Write(view.DestinationLabel);
            writer.Write(view.DocumentDpi);
            WriteProfile(writer, view.MonitorProfile);
            if (view.Bytes is { Length: > MaxViewBytes })
                throw new ArgumentException(Strings.DecodeHostFileIsTooBigToSend, nameof(request));
            writer.Write(view.Bytes?.Length ?? 0);
            if (view.Bytes is not null)
                WriteLarge(writer, view.Bytes);
        }

        writer.Flush();
    }

    private static void WriteProfile(BinaryWriter writer, byte[]? profile)
    {
        writer.Write(profile?.Length ?? 0);
        if (profile is not null)
            writer.Write(profile);
    }

    private static byte[]? ReadProfile(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxProfileBytes)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostColourProfileOfBytesIsOutFormat), length));
        return length == 0 ? null : reader.ReadBytes(length);
    }

    /// <summary>Null once the parent has closed the pipe.</summary>
    public static DecodeHostRequest? TryReadRequest(BinaryReader reader)
    {
        string path;
        try
        {
            path = reader.ReadString();
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        var maxSize = reader.ReadInt32();
        var frame = reader.ReadInt32();
        var kind = (DecodeHostRequestKind)reader.ReadByte();
        var background = reader.ReadBoolean();
        var fileHandle = reader.ReadInt64();
        SlideRegion? region = null;
        string? name = null;
        byte[]? profile = null;
        ToneMapChoice toneMapChoice = default;
        var overlap = 0;
        BrowseFile[]? files = null;
        string culture = "", language = "";
        string? password = null;
        if (kind == DecodeHostRequestKind.Headers || kind.IsArchive())
        {
            culture = reader.ReadString();
            language = reader.ReadString();
        }
        if (kind == DecodeHostRequestKind.Headers)
        {
            var count = reader.ReadInt32();
            if (count is < 1 or > MaxBatch)
                throw new InvalidDataException(Strings.DecodeHostInvalidHeaderBatchSize);
            files = new BrowseFile[count];
            for (var i = 0; i < count; i++)
            {
                var file = new BrowseFile(reader.ReadString(), (BrowseRead)reader.ReadByte(), reader.ReadInt64());
                if (!Enum.IsDefined(file.Read))
                    throw new InvalidDataException(Strings.DecodeHostUnknownFolderRead);
                files[i] = file;
            }
        }
        else if (kind.IsArchive())
        {
            password = reader.ReadBoolean() ? reader.ReadString() : null;
        }
        else if (kind is DecodeHostRequestKind.Decode or DecodeHostRequestKind.Pyramid)
        {
            var toneMapOperator = (ToneMapOperator)reader.ReadInt32();
            toneMapChoice = new ToneMapChoice(toneMapOperator, (ToneMapView)reader.ReadByte());
            if (kind == DecodeHostRequestKind.Pyramid)
            {
                overlap = reader.ReadInt32();
                if (overlap is < 0 or > 64 || maxSize is < 16 or > DecodeHostPool.MaxEdge)
                    throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostPyramidOfPixelTilesOverlappingByFormat), maxSize, overlap));
            }
        }
        else if (kind == DecodeHostRequestKind.SlideRegion)
        {
            region = new SlideRegion(reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32());
            profile = ReadProfile(reader);
        }
        else if (kind == DecodeHostRequestKind.SlideAssociated)
        {
            name = reader.ReadString();
            profile = ReadProfile(reader);
        }

        ViewDecodeRequest? view = null;
        if (kind == DecodeHostRequestKind.View)
        {
            var mode = (ViewDecodeMode)reader.ReadByte();
            var extension = reader.ReadString();
            var colorManaged = reader.ReadBoolean();
            var toneMap = (ToneMapOperator)reader.ReadInt32();
            var toneMapView = (ToneMapView)reader.ReadByte();
            var label = reader.ReadString();
            var documentDpi = reader.ReadDouble();
            if (!double.IsFinite(documentDpi) || documentDpi is < 1 or > ViewDecoder.MaxDocumentDpi)
                throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostPageAtDpiIsOutOfFormat), documentDpi));
            var monitorProfile = ReadProfile(reader);
            var length = reader.ReadInt32();
            if (length is < 0 or > MaxViewBytes)
                throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostByteFileIsOutOfRangeFormat), length));
            var bytes = length == 0 ? null : ReadLarge(reader, length);
            if (bytes is not null && bytes.Length != length)
                throw new EndOfStreamException(Strings.DecodeHostViewerStoppedWhileSendingFile);
            view = new ViewDecodeRequest(mode, extension)
            {
                Path = path.Length == 0 ? null : path,
                Bytes = bytes,
                PageIndex = frame,
                MaxEdge = maxSize,
                ColorManaged = colorManaged,
                ToneMapOperator = toneMap,
                ToneMapView = toneMapView,
                MonitorProfile = monitorProfile,
                DestinationLabel = label,
                DocumentDpi = documentDpi,
            };
        }

        return new DecodeHostRequest(path, maxSize, frame)
        {
            Kind = kind,
            Password = password,
            Background = background,
            FileHandle = fileHandle,
            Files = files,
            Culture = culture,
            Language = language,
            Region = region,
            Name = name,
            Profile = profile,
            View = view,
            ToneMap = toneMapChoice,
            Overlap = overlap,
        };
    }

    public static void WritePyramidLayout(BinaryWriter writer, PyramidLayout layout)
    {
        writer.Write(PyramidStart);
        writer.Write(layout.Width);
        writer.Write(layout.Height);
        writer.Write(layout.MaxLevel);
        writer.Write(layout.ToneMapped);
    }

    public static void WriteTile(BinaryWriter writer, TileKey key, int width, int height, byte[] pixels)
    {
        writer.Write(PyramidTile);
        writer.Write(key.Level);
        writer.Write(key.Column);
        writer.Write(key.Row);
        writer.Write(width);
        writer.Write(height);
        writer.Write(pixels.Length);
        WriteLarge(writer, pixels);
    }

    public static void WritePyramidEnd(BinaryWriter writer, int tiles)
    {
        writer.Write(PyramidEnd);
        writer.Write(tiles);
    }

    /// <summary>
    /// Reads a pyramid reply: the layout, then tiles until the end or an error. Every tile is checked
    /// against the layout before <paramref name="onTile"/> sees it: a level, column and row the
    /// picture has, exactly the size that tile is cut at, and each tile once. A child that misbehaves
    /// can't make the viewer write anything else.
    /// </summary>
    public static PyramidReply ReadPyramid(
        BinaryReader reader,
        int tileSize,
        int overlap,
        Action<PyramidLayout> onLayout,
        Action<TileKey, DecodedPixels> onTile)
    {
        TilePyramidInfo? shape = null;
        var seen = new HashSet<TileKey>();
        while (true)
        {
            var status = reader.ReadByte();
            if (status == Error)
                return new PyramidReply(seen.Count, ReadShortString(reader), ReadShortString(reader));

            if (status == PyramidStart && shape is null)
            {
                var layout = new PyramidLayout(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadBoolean());
                if (layout.Width < 1 || layout.Height < 1 ||
                    layout.Width > MagickSecurityPolicy.DimensionLimitPixels || layout.Height > MagickSecurityPolicy.DimensionLimitPixels ||
                    layout.MaxLevel != TileService.MaxLevelFor(layout.Width, layout.Height))
                    throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentPyramidWithLevelsFormat), layout.Width, layout.Height, layout.MaxLevel));
                shape = new TilePyramidInfo("", "", layout.Width, layout.Height, tileSize, overlap, layout.MaxLevel, 0);
                onLayout(layout);
            }
            else if (status == PyramidTile && shape is not null)
            {
                var key = new TileKey(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                var width = reader.ReadInt32();
                var height = reader.ReadInt32();
                var length = reader.ReadInt32();
                var inGrid = key.Level >= 0 && key.Level <= shape.MaxLevel &&
                             TileService.GetLevelDimensions(shape, key.Level) is var (columns, rows) &&
                             key.Column >= 0 && key.Column < columns && key.Row >= 0 && key.Row < rows;
                var bounds = inGrid ? TileService.GetTileBounds(shape, key) : default;
                if (!inGrid || width != bounds.Width || height != bounds.Height || length != (long)width * height * 4 || !seen.Add(key))
                    throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentTileAsInBytesFormat), key.Level, key.Column, key.Row, width, height, length));

                var pixels = ReadLarge(reader, length);
                if (pixels.Length != length)
                    throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingTile);
                onTile(key, new DecodedPixels(width, height, pixels));
            }
            else if (status == PyramidEnd && shape is not null)
            {
                var tiles = reader.ReadInt32();
                if (tiles != seen.Count)
                    throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentTilesAndCountedFormat), seen.Count, tiles));
                return new PyramidReply(tiles);
            }
            else
            {
                throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentReplyInTilePyramidFormat), status));
            }
        }
    }

    public static void WritePixels(BinaryWriter writer, int width, int height, byte[] pixels)
    {
        writer.Write(Pixels);
        writer.Write(width);
        writer.Write(height);
        writer.Write(pixels.Length);
        WriteLarge(writer, pixels);
    }

    // A pipe copies each write and each read through a kernel buffer of the same size. One call for
    // a 96 MB picture makes that buffer 96 MB on both ends; pieces this small stay in the CPU cache.
    private const int PipeChunkBytes = 256 * 1024;

    private static void WriteLarge(BinaryWriter writer, byte[] bytes)
    {
        for (var offset = 0; offset < bytes.Length; offset += PipeChunkBytes)
            writer.Write(bytes, offset, Math.Min(PipeChunkBytes, bytes.Length - offset));
    }

    /// <summary>Shorter than <paramref name="length"/> when the other end stopped early.</summary>
    private static byte[] ReadLarge(BinaryReader reader, int length)
    {
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var offset = 0;
        while (offset < length)
        {
            var read = reader.Read(bytes, offset, Math.Min(PipeChunkBytes, length - offset));
            if (read == 0)
                return bytes[..offset];
            offset += read;
        }

        return bytes;
    }

    // Bound each reply before allocating. The selected picture's details can include long
    // descriptions and several text fields of up to 256 KB each.
    private const int MaxFactBytes = 256 * 1024;
    private static int FactLimit(BrowseRead read) => read == BrowseRead.Details ? 4 * 1024 * 1024 : MaxFactBytes;
    private static readonly JsonSerializerOptions FactOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    // V140-244: a view read's header and its EXIF cross in binary. Any JSON there runs cold in a
    // fresh child on every launch: about 30 ms in the decoder and as much here, even generated,
    // all before the first picture shows.
    private static void WriteHeader(BinaryWriter writer, PictureHeader header)
    {
        writer.Write(header.Width);
        writer.Write(header.Height);
        writer.Write((int)header.Orientation);
        writer.Write((int)header.Format);

        var exif = header.Exif;
        var text = Encoding.UTF8.GetByteCount(exif.CameraMake ?? "") + Encoding.UTF8.GetByteCount(exif.CameraModel ?? "") +
            Encoding.UTF8.GetByteCount(exif.LensModel ?? "");
        if (text > MaxFactBytes)
            exif = CatalogExifFacts.Empty;
        WriteOptional(writer, exif.Latitude);
        WriteOptional(writer, exif.Longitude);
        writer.Write(exif.CapturedUtc.HasValue);
        if (exif.CapturedUtc is { } captured)
        {
            // The time crosses on the camera's clock, so the offset it was written in comes through (V140-383).
            if (exif.CapturedOffsetMinutes is { } minutes)
                captured = captured.ToOffset(TimeSpan.FromMinutes(minutes));
            writer.Write(captured.Ticks);
            writer.Write((short)captured.Offset.TotalMinutes);
        }
        WriteOptional(writer, exif.CameraMake);
        WriteOptional(writer, exif.CameraModel);
        WriteOptional(writer, exif.LensModel);
        writer.Write(exif.Iso.HasValue);
        if (exif.Iso is { } iso)
            writer.Write(iso);
        WriteOptional(writer, exif.FocalLengthMm);
        WriteOptional(writer, exif.FNumber);
        WriteOptional(writer, exif.ExposureSeconds);
    }

    private static void WriteOptional(BinaryWriter writer, double? value)
    {
        writer.Write(value.HasValue);
        if (value is { } number)
            writer.Write(number);
    }

    private static void WriteOptional(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null)
            writer.Write(value);
    }

    private static PictureHeader ReadHeader(BinaryReader reader)
    {
        var header = new PictureHeader(reader.ReadInt32(), reader.ReadInt32(), (Orientation)reader.ReadInt32(), (MagickFormat)reader.ReadInt32());
        CheckHeader(header);

        var remaining = MaxFactBytes;
        var latitude = ReadOptionalDouble(reader);
        var longitude = ReadOptionalDouble(reader);
        DateTimeOffset? captured = null;
        if (reader.ReadBoolean())
        {
            var ticks = reader.ReadInt64();
            var offset = TimeSpan.FromMinutes(reader.ReadInt16());
            try
            {
                captured = new DateTimeOffset(ticks, offset);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException(Strings.DecodeHostDecoderSentInvalidPictureHeader, ex);
            }
        }
        var make = reader.ReadBoolean() ? ReadBoundedString(reader, ref remaining) : null;
        var model = reader.ReadBoolean() ? ReadBoundedString(reader, ref remaining) : null;
        var lens = reader.ReadBoolean() ? ReadBoundedString(reader, ref remaining) : null;
        int? iso = reader.ReadBoolean() ? reader.ReadInt32() : null;
        return header with
        {
            Exif = new CatalogExifFacts(latitude, longitude, null, make, model, lens, iso,
                ReadOptionalDouble(reader), ReadOptionalDouble(reader), ReadOptionalDouble(reader)).WithCaptured(captured),
        };
    }

    private static double? ReadOptionalDouble(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadDouble() : null;

    public static void WriteHeaders(BinaryWriter writer, BrowseFile[] files)
    {
        writer.Write(Headers);
        writer.Write(files.Length);
        foreach (var file in files)
        {
            // A zero handle means the parent couldn't open this file. Never open it by name.
            using var handed = HandedFile.Use(file.Path, file.FileHandle);
            var facts = handed is null ? BrowseFacts.Unreadable : ViewDecoder.ReadBrowseFile(file);
            var packet = JsonSerializer.SerializeToUtf8Bytes(facts, FactOptions);
            if (packet.Length > FactLimit(file.Read))
                packet = JsonSerializer.SerializeToUtf8Bytes(BrowseFacts.Unreadable, FactOptions);
            writer.Write(packet.Length);
            writer.Write(packet);
            writer.Flush();
        }
    }

    private static T ReadFacts<T>(BinaryReader reader, int limit = MaxFactBytes) where T : class
    {
        var length = reader.ReadInt32();
        if (length < 1 || length > limit)
            throw new InvalidDataException(Strings.DecodeHostInvalidPictureFactsLength);
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingPictureFacts);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, FactOptions)
                ?? throw new InvalidDataException(Strings.DecodeHostMissingPictureFacts);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException(Strings.DecodeHostInvalidPictureFacts, ex);
        }
    }

    private static void CheckHeader(PictureHeader header)
    {
        if (header.Width < 0 || header.Height < 0 || !Enum.IsDefined(header.Orientation) || !Enum.IsDefined(header.Format))
            throw new InvalidDataException(Strings.DecodeHostDecoderSentInvalidPictureHeader);
    }

    public static void WriteView(BinaryWriter writer, ViewDecodeResult result)
    {
        writer.Write(View);
        writer.Write(result.ToneMapped);
        writer.Write(result.ColorTarget ?? "");
        writer.Write(result.PageIndex);
        writer.Write(result.PageCount);
        writer.Write(result.LoopCount);
        writer.Write(result.UnplayedFrameCount);
        writer.Write(result.DpiX);
        writer.Write(result.DpiY);
        writer.Write(result.Header is not null);
        if (result.Header is { } header)
            WriteHeader(writer, header);
        writer.Write(result.Frames.Count);
        foreach (var frame in result.Frames)
        {
            writer.Write(frame.Width);
            writer.Write(frame.Height);
            writer.Write(frame.DelayMs);
            writer.Write(frame.Bgra.Length);
            WriteLarge(writer, frame.Bgra);
        }
    }

    public static void WriteSource(BinaryWriter writer, MagickFormat format, byte[] miff)
    {
        if (miff.Length > MaxViewBytes)
            throw new InvalidOperationException(Strings.DecodeHostPictureIsTooBigToSend);
        writer.Write(Source);
        writer.Write((int)format);
        writer.Write(miff.Length);
        WriteLarge(writer, miff);
    }

    public static void WriteText(BinaryWriter writer, string text)
    {
        writer.Write(Text);
        writer.Write(text);
    }

    public static void WriteArchiveNames(BinaryWriter writer, IReadOnlyList<string> names)
    {
        writer.Write(ArchiveNames);
        writer.Write(names.Count);
        foreach (var name in names)
            writer.Write(name);
    }

    public static void WriteArchivePages(BinaryWriter writer, ArchiveBookService.ArchiveSpread spread)
    {
        writer.Write(ArchivePages);
        writer.Write(spread.PageCount);
        writer.Write(spread.PageIndex);
        writer.Write(spread.PageSpan);
        foreach (var page in spread.Pages)
        {
            writer.Write(page.EntryName);
            writer.Write(page.IsCover);
            writer.Write(page.Bytes.Length);
            WriteLarge(writer, page.Bytes);
        }
    }

    public static void WriteArchiveBudgetError(BinaryWriter writer, ArchiveBudgetExceededException error)
    {
        writer.Write(ArchiveBudgetError);
        writer.Write((int)error.Budget);
        writer.Write(error.Message);
    }

    public static void WriteError(BinaryWriter writer, string kind, string message)
    {
        writer.Write(Error);
        writer.Write(kind.Length > 200 ? kind[..200] : kind);
        writer.Write(message.Length > 4000 ? message[..4000] : message);
    }

    /// <summary>
    /// Reads a reply and checks it against the request, so a child that misbehaves can't make the
    /// parent allocate more than the pixels it asked for.
    /// </summary>
    public static DecodeHostReply ReadReply(BinaryReader reader, int maxSize, BrowseFile[]? files = null,
        Action<BrowseFacts>? onHeader = null, DecodeHostRequestKind kind = DecodeHostRequestKind.Decode)
    {
        var status = reader.ReadByte();
        if (files is not null)
        {
            if (status != Headers || files.Length is < 1 or > MaxBatch || reader.ReadInt32() != files.Length || onHeader is null)
                throw new InvalidDataException(Strings.DecodeHostDecoderSentWrongHeaderBatch);
            foreach (var file in files)
            {
                var facts = ReadFacts<BrowseFacts>(reader, FactLimit(file.Read));
                if (facts.Header is { } header)
                    CheckHeader(header);
                if (facts.Grid is { Length: not SketchSearchService.GridBytes } ||
                    facts.Luminance is { Length: not PerceptualHashService.SampleCount } ||
                    facts.People?.Any(person => person is null) == true || facts.Duplicate?.IsValid == false ||
                    facts.Color?.Rows.Any(row => row is null) == true ||
                    facts.Details?.Rows.Any(row => row is null) == true ||
                    facts.Details?.GenerationRows.Any(row => row is null) == true ||
                    facts.Embedded?.Any(pair => !Enum.IsDefined(pair.Key) || pair.Value is null) == true)
                    throw new InvalidDataException(Strings.DecodeHostDecoderSentInvalidFolderFacts);
                onHeader(facts);
            }
            return new DecodeHostReply(null, null, null);
        }
        if (status == Error)
            return new DecodeHostReply(null, ReadShortString(reader), ReadShortString(reader));
        if (kind.IsArchive())
            return ReadArchiveReply(reader, status, kind);
        if (status == Text)
            return new DecodeHostReply(null, null, null) { Text = ReadShortString(reader) };
        if (status == View)
            return new DecodeHostReply(null, null, null) { View = ReadView(reader) };
        if (status == Source)
            return new DecodeHostReply(null, null, null) { Source = ReadSource(reader) };
        if (status != Pixels)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentUnknownReplyFormat), status));

        var width = reader.ReadInt32();
        var height = reader.ReadInt32();
        var length = reader.ReadInt32();
        if (width < 1 || height < 1 || width > maxSize || height > maxSize || length != width * height * 4)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentPixelsInBytesFormat), width, height, length));

        var pixels = ReadLarge(reader, length);
        if (pixels.Length != length)
            throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingPixels);

        return new DecodeHostReply(new DecodedPixels(width, height, pixels), null, null);
    }

    private static DecodeHostReply ReadArchiveReply(BinaryReader reader, byte status, DecodeHostRequestKind kind)
    {
        if (status == ArchiveBudgetError)
        {
            var budget = (ArchiveBudgetKind)reader.ReadInt32();
            if (!Enum.IsDefined(budget))
                throw new InvalidDataException(Strings.DecodeHostUnknownArchiveBudget);
            return new DecodeHostReply(null, nameof(ArchiveBudgetExceededException), ReadShortString(reader)) { ArchiveBudget = budget };
        }

        var remaining = (int)ArchiveBudgetPolicy.MaxEntryNameBytes;
        if (kind == DecodeHostRequestKind.ArchiveNames)
        {
            if (status != ArchiveNames)
                throw new InvalidDataException(Strings.DecodeHostExpectedArchiveListing);
            var count = reader.ReadInt32();
            if (count is < 0 or > ArchiveBudgetPolicy.MaxEntryCount)
                throw new InvalidDataException(Strings.DecodeHostInvalidArchiveNameCount);
            var names = new string[count];
            for (var i = 0; i < count; i++)
                names[i] = ReadBoundedString(reader, ref remaining);
            return new DecodeHostReply(null, null, null) { ArchiveNames = names };
        }

        if (status != ArchivePages)
            throw new InvalidDataException(Strings.DecodeHostExpectedArchivePages);
        var total = reader.ReadInt32();
        var start = reader.ReadInt32();
        var span = reader.ReadInt32();
        if (total is < 1 or > ArchiveBudgetPolicy.MaxEntryCount || span is < 1 or > 2 ||
            start < 0 || start > total - span || (kind == DecodeHostRequestKind.ArchivePage && span != 1))
            throw new InvalidDataException(Strings.DecodeHostInvalidArchivePageRange);

        var pages = new ArchiveBookService.ArchivePage[span];
        for (var i = 0; i < span; i++)
        {
            var name = ReadBoundedString(reader, ref remaining);
            var cover = reader.ReadBoolean();
            var length = reader.ReadInt32();
            if (length is < 1 or > ArchiveBookService.MaxArchivePageBytes)
                throw new InvalidDataException(Strings.DecodeHostInvalidArchivePageSize);
            var bytes = ReadLarge(reader, length);
            if (bytes.Length != length)
                throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingArchivePage);
            pages[i] = new ArchiveBookService.ArchivePage(name, bytes, start + i, total, cover);
        }
        return new DecodeHostReply(null, null, null) { ArchivePages = new ArchiveBookService.ArchiveSpread(pages, start, total) };
    }

    // Checked like pixels: within the sizes the viewer renders, and no more in all than ImageMagick
    // may hold, so a child that misbehaves can't make the viewer allocate without bound.
    private static ViewDecodeResult ReadView(BinaryReader reader)
    {
        var toneMapped = reader.ReadBoolean();
        var colorTarget = ReadShortString(reader);
        var pageIndex = reader.ReadInt32();
        var pageCount = reader.ReadInt32();
        var loopCount = reader.ReadInt32();
        var unplayed = reader.ReadInt32();
        var dpiX = reader.ReadDouble();
        var dpiY = reader.ReadDouble();
        var header = reader.ReadBoolean() ? ReadHeader(reader) : null;
        var count = reader.ReadInt32();
        if (count < 0 || count > MagickSecurityPolicy.ListLengthLimit || pageCount < 1 || pageIndex < 0 || pageIndex >= pageCount)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentFramesForPageOfFormat), count, pageIndex, pageCount));
        if (!(dpiX is >= 0 and <= 100_000) || !(dpiY is >= 0 and <= 100_000))
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentResolutionOfFormat), dpiX, dpiY));

        var frames = new List<ViewFrame>(count);
        var total = 0L;
        for (var index = 0; index < count; index++)
        {
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            var delay = reader.ReadInt32();
            var length = reader.ReadInt32();
            total += length;
            if (width < 1 || height < 1 || width > MagickSecurityPolicy.RenderDimensionLimitPixels ||
                height > MagickSecurityPolicy.RenderDimensionLimitPixels || length != (long)width * height * 4 ||
                delay < 0 || total > (long)MagickSecurityPolicy.MemoryLimitBytes)
                throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentFrameInBytesFormat), width, height, length));

            var pixels = ReadLarge(reader, length);
            if (pixels.Length != length)
                throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingPixels);
            frames.Add(new ViewFrame(width, height, pixels, delay));
        }

        return new ViewDecodeResult(frames)
        {
            ToneMapped = toneMapped,
            ColorTarget = colorTarget.Length == 0 ? null : colorTarget,
            PageIndex = pageIndex,
            PageCount = pageCount,
            LoopCount = loopCount,
            UnplayedFrameCount = unplayed,
            DpiX = dpiX,
            DpiY = dpiY,
            Header = header,
        };
    }

    private static SourceReply ReadSource(BinaryReader reader)
    {
        var format = (MagickFormat)reader.ReadInt32();
        var length = reader.ReadInt32();
        if (!Enum.IsDefined(format) || length is < 1 or > MaxViewBytes)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentBytePictureInFormatFormat), length, (int)format));

        var miff = ReadLarge(reader, length);
        if (miff.Length != length)
            throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingPicture);
        return new SourceReply(format, miff);
    }

    private static string ReadShortString(BinaryReader reader)
    {
        var remaining = 64 * 1024;
        return ReadBoundedString(reader, ref remaining);
    }

    private static string ReadBoundedString(BinaryReader reader, ref int remaining)
    {
        var length = reader.Read7BitEncodedInt();
        if (length < 0 || length > remaining)
            throw new InvalidDataException(Strings.Format(nameof(Strings.DecodeHostDecoderSentByteMessageFormat), length));

        remaining -= length;
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException(Strings.DecodeHostDecoderStoppedWhileSendingText);
        return Encoding.UTF8.GetString(bytes);
    }
}

internal sealed record DecodeHostReply(DecodedPixels? Pixels, string? ErrorKind, string? ErrorMessage)
{
    public string? Text { get; init; }

    public ViewDecodeResult? View { get; init; }

    public SourceReply? Source { get; init; }

    public string[]? ArchiveNames { get; init; }

    public ArchiveBookService.ArchiveSpread? ArchivePages { get; init; }

    public ArchiveBudgetKind? ArchiveBudget { get; init; }
}

/// <summary>Straight (not premultiplied) 8-bit BGRA, top row first.</summary>
public sealed record DecodedPixels(int Width, int Height, byte[] Bgra);
