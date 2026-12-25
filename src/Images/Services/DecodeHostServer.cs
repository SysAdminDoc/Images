using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ImageMagick;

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
    public static int Run(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        // Before any file is read: a decoder bug then runs at low integrity, where it can't write to
        // the user's files or open other programs' processes. Reading still works.
        if (!TryLowerIntegrity(out var error))
            Console.Error.WriteLine($"Could not lower the decoder's integrity level: {error}");

        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        while (DecodeHostProtocol.TryReadRequest(reader) is { } request)
        {
            var sentBigPicture = false;
            try
            {
                if (request.Kind == DecodeHostRequestKind.SlideInfo)
                {
                    DecodeHostProtocol.WriteText(writer, SlideHostReader.Describe(request.Path));
                }
                else if (request.Kind == DecodeHostRequestKind.View)
                {
                    sentBigPicture = WriteView(writer, request);
                }
                else
                {
                    var (width, height, pixels) = request.Kind switch
                    {
                        DecodeHostRequestKind.SlideRegion => SlideHostReader.ReadRegion(
                            request.Path, request.Region ?? throw new InvalidDataException("A slide request came without a region."), request.Profile),
                        DecodeHostRequestKind.SlideAssociated => SlideHostReader.ReadAssociated(
                            request.Path, request.Name ?? throw new InvalidDataException("An associated image request came without a name."), request.MaxSize, request.Profile),
                        _ => Decode(request),
                    };
                    DecodeHostProtocol.WritePixels(writer, width, height, pixels);
                }
            }
            catch (Exception ex)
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

    private static bool WriteView(BinaryWriter writer, DecodeHostRequest request)
    {
        var result = ViewDecoder.Decode(request.View ?? throw new InvalidDataException("A view request came without its details."));
        DecodeHostProtocol.WriteView(writer, result);
        return result.Frames.Sum(frame => (long)frame.Bgra.Length) >= BigPictureBytes;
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

        using var frames = MagickSafeReader.ReadCollection(request.Path, ThumbnailCache.ThumbnailReadSettings(request.Path, request.Frame, request.MaxSize));
        if (frames.Count == 0)
            throw new InvalidOperationException("No frame was decoded.");

        var frame = (MagickImage)frames[0];
        ThumbnailCache.ToneMapSceneLinear(frame, request.Path, request.MaxSize, request.ToneMap);
        ImageLoader.ConvertCameraAdobeRgbToSrgb(frame);
        return Shrink(frame, request.MaxSize);
    }

    private static (int Width, int Height, byte[] Pixels) Shrink(MagickImage image, int maxSize)
    {
        image.Resize(new MagickGeometry((uint)maxSize, (uint)maxSize) { Greater = true });
        // Pixels go out as red, green and blue, so CMYK, Lab and the like are converted the way the
        // WebP thumbnail encoder converts them. RGB and gray are sent as they are, as it leaves them.
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.RGB or ColorSpace.scRGB or ColorSpace.Gray or
            ColorSpace.LinearGray or ColorSpace.Adobe98 or ColorSpace.DisplayP3 or ColorSpace.ProPhoto or ColorSpace.Transparent))
            image.ColorSpace = ColorSpace.sRGB;

        using var pixels = image.GetPixels();
        var bgra = pixels.ToByteArray(PixelMapping.BGRA)
            ?? throw new InvalidDataException("The decoded frame has no pixels.");
        return ((int)image.Width, (int)image.Height, bgra);
    }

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

internal enum DecodeHostRequestKind : byte
{
    Decode = 0,
    SlideInfo = 1,
    SlideRegion = 2,
    SlideAssociated = 3,
    View = 4,
}

internal sealed record DecodeHostRequest(string Path, int MaxSize, int Frame)
{
    public DecodeHostRequestKind Kind { get; init; }

    public SlideRegion? Region { get; init; }

    /// <summary>The associated image a <see cref="DecodeHostRequestKind.SlideAssociated"/> request asks for.</summary>
    public string? Name { get; init; }

    /// <summary>The ICC profile a slide read is converted to, or null to leave its colours alone.</summary>
    public byte[]? Profile { get; init; }

    /// <summary>The viewer read a <see cref="DecodeHostRequestKind.View"/> request carries.</summary>
    public ViewDecodeRequest? View { get; init; }

    /// <summary>How a <see cref="DecodeHostRequestKind.Decode"/> request maps an EXR, Radiance HDR or PFM picture.</summary>
    public ToneMapChoice ToneMap { get; init; }

    public static DecodeHostRequest ForSlideInfo(string path) => new(path, 1, 0) { Kind = DecodeHostRequestKind.SlideInfo };

    public static DecodeHostRequest ForSlideRegion(string path, SlideRegion region, byte[]? profile = null)
        => new(path, Math.Max(region.OutputWidth, region.OutputHeight), 0) { Kind = DecodeHostRequestKind.SlideRegion, Region = region, Profile = profile };

    public static DecodeHostRequest ForSlideAssociated(string path, string name, int maxEdge, byte[]? profile = null)
        => new(path, maxEdge, 0) { Kind = DecodeHostRequestKind.SlideAssociated, Name = name, Profile = profile };

    public static DecodeHostRequest ForView(ViewDecodeRequest view)
        => new(view.Path ?? "", view.MaxEdge, view.PageIndex) { Kind = DecodeHostRequestKind.View, View = view };
}

/// <summary>
/// What crosses the pipe. A request is the path, the longest edge, the frame and its kind; a
/// thumbnail decode adds its tone map operator and view, a slide region adds its rectangle and
/// output size, an associated image its name, and both of those then carry a target colour profile
/// as its length (0 for none) and its bytes. A view request adds its read, the extension, whether
/// it's colour managed, the tone map operator and view, the display's label and profile, and the
/// file's bytes (length 0 for a read by path). A reply starts with a byte: 0 and then width,
/// height and the BGRA bytes; 1 and then the error's type and message; 2 and a slide's description;
/// or 3 and a view read's frames with what it found out about the picture.
/// </summary>
internal static class DecodeHostProtocol
{
    private const byte Pixels = 0;
    private const byte Error = 1;
    private const byte Text = 2;
    private const byte View = 3;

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
        if (request.Kind == DecodeHostRequestKind.Decode)
        {
            writer.Write((int)request.ToneMap.Operator);
            writer.Write((byte)request.ToneMap.View);
        }
        else if (request.Kind == DecodeHostRequestKind.SlideRegion)
        {
            var region = request.Region ?? throw new ArgumentException("A slide request needs a region.", nameof(request));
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
            writer.Write(request.Name ?? throw new ArgumentException("An associated image request needs a name.", nameof(request)));
            WriteProfile(writer, request.Profile);
        }
        else if (request.Kind == DecodeHostRequestKind.View)
        {
            var view = request.View ?? throw new ArgumentException("A view request needs its details.", nameof(request));
            writer.Write((byte)view.Mode);
            writer.Write(view.Extension);
            writer.Write(view.ColorManaged);
            writer.Write((int)view.ToneMapOperator);
            writer.Write((byte)view.ToneMapView);
            writer.Write(view.DestinationLabel);
            writer.Write(view.DocumentDpi);
            WriteProfile(writer, view.MonitorProfile);
            if (view.Bytes is { Length: > MaxViewBytes })
                throw new ArgumentException("The file is too big to send to the decoder.", nameof(request));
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
            throw new InvalidDataException($"A colour profile of {length} bytes is out of range.");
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
        SlideRegion? region = null;
        string? name = null;
        byte[]? profile = null;
        ToneMapChoice toneMapChoice = default;
        if (kind == DecodeHostRequestKind.Decode)
        {
            var toneMapOperator = (ToneMapOperator)reader.ReadInt32();
            toneMapChoice = new ToneMapChoice(toneMapOperator, (ToneMapView)reader.ReadByte());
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
                throw new InvalidDataException($"A page at {documentDpi} DPI is out of range.");
            var monitorProfile = ReadProfile(reader);
            var length = reader.ReadInt32();
            if (length is < 0 or > MaxViewBytes)
                throw new InvalidDataException($"A {length}-byte file is out of range.");
            var bytes = length == 0 ? null : ReadLarge(reader, length);
            if (bytes is not null && bytes.Length != length)
                throw new EndOfStreamException("The viewer stopped while sending the file.");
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
            Region = region,
            Name = name,
            Profile = profile,
            View = view,
            ToneMap = toneMapChoice,
        };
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

    public static void WriteText(BinaryWriter writer, string text)
    {
        writer.Write(Text);
        writer.Write(text);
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
    public static DecodeHostReply ReadReply(BinaryReader reader, int maxSize)
    {
        var status = reader.ReadByte();
        if (status == Error)
            return new DecodeHostReply(null, ReadShortString(reader), ReadShortString(reader));
        if (status == Text)
            return new DecodeHostReply(null, null, null) { Text = ReadShortString(reader) };
        if (status == View)
            return new DecodeHostReply(null, null, null) { View = ReadView(reader) };
        if (status != Pixels)
            throw new InvalidDataException($"The decoder sent an unknown reply ({status}).");

        var width = reader.ReadInt32();
        var height = reader.ReadInt32();
        var length = reader.ReadInt32();
        if (width < 1 || height < 1 || width > maxSize || height > maxSize || length != width * height * 4)
            throw new InvalidDataException($"The decoder sent {width} x {height} pixels in {length} bytes.");

        var pixels = ReadLarge(reader, length);
        if (pixels.Length != length)
            throw new EndOfStreamException("The decoder stopped while sending pixels.");

        return new DecodeHostReply(new DecodedPixels(width, height, pixels), null, null);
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
        var count = reader.ReadInt32();
        if (count < 0 || count > MagickSecurityPolicy.ListLengthLimit || pageCount < 1 || pageIndex < 0 || pageIndex >= pageCount)
            throw new InvalidDataException($"The decoder sent {count} frames for page {pageIndex} of {pageCount}.");
        if (!(dpiX is >= 0 and <= 100_000) || !(dpiY is >= 0 and <= 100_000))
            throw new InvalidDataException($"The decoder sent a resolution of {dpiX} x {dpiY}.");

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
                throw new InvalidDataException($"The decoder sent a {width} x {height} frame in {length} bytes.");

            var pixels = ReadLarge(reader, length);
            if (pixels.Length != length)
                throw new EndOfStreamException("The decoder stopped while sending pixels.");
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
        };
    }

    private static string ReadShortString(BinaryReader reader)
    {
        const int maxBytes = 64 * 1024;
        var length = reader.Read7BitEncodedInt();
        if (length is < 0 or > maxBytes)
            throw new InvalidDataException($"The decoder sent a {length}-byte message.");

        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException("The decoder stopped while sending its error.");
        return Encoding.UTF8.GetString(bytes);
    }
}

internal sealed record DecodeHostReply(DecodedPixels? Pixels, string? ErrorKind, string? ErrorMessage)
{
    public string? Text { get; init; }

    public ViewDecodeResult? View { get; init; }
}

/// <summary>Straight (not premultiplied) 8-bit BGRA, top row first.</summary>
public sealed record DecodedPixels(int Width, int Height, byte[] Bgra);
