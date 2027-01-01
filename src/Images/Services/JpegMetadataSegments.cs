using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Rewrites the metadata of a JPEG whose picture was cropped or turned without re-encoding. EXIF,
/// XMP, IPTC, color profile, comments and the tags of older cameras are kept and brought up to
/// date. Other segments hold or describe another picture (previews, multi-picture indexes, thermal
/// data, signed manifests), so they go. The picture data is copied byte for byte. Removing metadata
/// goes through here as well, so the picture is never encoded again.
/// </summary>
internal static class JpegMetadataSegments
{
    private const byte App0 = 0xE0;
    private const byte App1 = 0xE1;
    private const byte App2 = 0xE2;
    private const byte App3 = 0xE3;
    private const byte App12 = 0xEC;
    private const byte App13 = 0xED;
    private const byte App14 = 0xEE;
    private const byte App15 = 0xEF;
    private const byte StartOfScan = 0xDA;
    private const byte EndOfImage = 0xD9;
    private const byte Comment = 0xFE;
    private const int MaxPayloadBytes = ushort.MaxValue - 2;

    private static ReadOnlySpan<byte> Jfif => "JFIF\0"u8;
    private static ReadOnlySpan<byte> Exif => "Exif\0\0"u8;
    private static ReadOnlySpan<byte> Xmp => "http://ns.adobe.com/xap/1.0/\0"u8;
    private static ReadOnlySpan<byte> ExtendedXmp => "http://ns.adobe.com/xmp/extension/\0"u8;
    private static ReadOnlySpan<byte> ColorProfile => "ICC_PROFILE\0"u8;
    private static ReadOnlySpan<byte> Photoshop => "Photoshop 3.0\0"u8;
    private static ReadOnlySpan<byte> IsoGainMap => "urn:iso:std:iso:ts:21496:-1\0"u8;

    private sealed record Segment(byte Marker, byte[] Payload)
    {
        public bool Is(byte marker, ReadOnlySpan<byte> header) => Marker == marker && Payload.AsSpan().StartsWith(header);
    }

    /// <summary>The EXIF data (with its "Exif" header), the main XMP packet and the IPTC block of the JPEG at the stream's position.</summary>
    internal static (byte[]? Exif, byte[]? Xmp, byte[]? Iptc) ReadDescriptive(Stream source)
    {
        var segments = ReadSegmentsBeforePicture(source);
        var resources = segments.Where(segment => segment.Is(App13, Photoshop)).SelectMany(part => part.Payload.Skip(Photoshop.Length)).ToArray();
        return (
            segments.Find(segment => segment.Is(App1, Exif))?.Payload,
            segments.Find(segment => segment.Is(App1, Xmp))?.Payload[Xmp.Length..],
            EditedMetadata.FindPhotoshopResource(resources, IptcResource));
    }

    /// <summary>Reads the EXIF data of the JPEG at the stream's position, or null when it has none.</summary>
    internal static byte[]? ReadExif(Stream source)
        => ReadSegmentsBeforePicture(source).Find(segment => segment.Is(App1, Exif))?.Payload;

    /// <summary>
    /// True for a segment the codec passes on under a name like "app2" that a lossless edit would
    /// leave out.
    /// </summary>
    internal static bool DescribesAnotherPicture(string profileName, byte[] payload)
        => profileName.StartsWith("app", StringComparison.OrdinalIgnoreCase) &&
           int.TryParse(profileName.AsSpan(3), out var number) &&
           number is >= 0 and <= 15 &&
           !IsKept(new Segment((byte)(App0 + number), payload));

    // Long XMP continues in segments of its own. The codec keeps only the last of them, as "app1",
    // and writes that name back in pieces of the full segment size. So the pieces are cut to
    // exactly that size here, each with its header, and come out as proper segments again.

    internal static void RestoreExtendedXmp(Stream source, IMagickImage<float> image)
    {
        List<Segment> segments;
        try
        {
            segments = ReadSegmentsBeforePicture(source);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return;
        }

        var parts = segments.Where(segment => segment.Is(App1, ExtendedXmp)).GroupBy(ExtendedXmpName).FirstOrDefault();
        if (parts is not null)
            SetExtendedXmp(image, JoinExtendedXmp(parts), parts.Key);
    }

    /// <summary>Returns null when the picture has no long XMP.</summary>
    internal static byte[]? GetExtendedXmp(IMagickImage<float> image)
        => ReadCarriedParts(image) is { Count: > 0 } parts ? JoinExtendedXmp(parts) : null;

    /// <summary>Stores the long XMP and updates its name in the short one, or removes it when it's null.</summary>
    internal static void SetExtendedXmp(IMagickImage<float> image, byte[]? packet, string? currentName = null)
    {
        currentName ??= ReadCarriedParts(image).Select(ExtendedXmpName).FirstOrDefault();
        image.RemoveProfile("app1");
        if (packet is null)
            return;

        var name = Convert.ToHexString(MD5.HashData(packet));
        var parts = Split(App1, packet, offset => ExtendedXmpHeader(name, packet.Length, offset), ExtendedXmp.Length + 40);
        image.SetProfile(new ImageProfile("app1", parts.SelectMany(part => part.Payload).ToArray()));

        if (currentName is { Length: 32 } &&
            image.GetProfile("xmp")?.ToByteArray() is { } main &&
            main.AsSpan().IndexOf(Encoding.ASCII.GetBytes(currentName)) is var at and >= 0)
        {
            Encoding.ASCII.GetBytes(name).CopyTo(main, at);
            image.SetProfile(new ImageProfile("xmp", main));
        }
    }

    private static List<Segment> ReadCarriedParts(IMagickImage<float> image)
        => (image.GetProfile("app1")?.ToByteArray() ?? [])
            .Chunk(MaxPayloadBytes)
            .Select(payload => new Segment(App1, payload))
            .Where(segment => segment.Is(App1, ExtendedXmp))
            .ToList();

    /// <summary>Updates the file in place, through a temporary file next to it.</summary>
    internal static void Refresh(string path, int width, int height, bool turnedUpright, RegionMap? regions = null,
        Attachments? attachments = null, bool isGainMap = false)
    {
        var rewrittenPath = path + ".metadata";
        try
        {
            using (var source = File.OpenRead(path))
            using (var destination = new FileStream(rewrittenPath, FileMode.CreateNew, FileAccess.Write))
                Refresh(source, destination, (uint)width, (uint)height, turnedUpright, regions, attachments, isGainMap);

            AtomicFileReplace.Replace(rewrittenPath, path);
        }
        finally
        {
            File.Delete(rewrittenPath);
        }
    }

    /// <summary>
    /// The size of the blocks that a lossless edit can't cut through: 8 pixels times the largest
    /// sampling factor, or 8 for a picture with a single component. A file that can't be read gets
    /// the most common size.
    /// </summary>
    internal static JpegMcuSize ReadMcuSize(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            var frame = ReadSegmentsBeforePicture(stream).Find(segment => IsFrameHeader(segment.Marker))?.Payload ?? [];

            // Bit depth, height, width and component count, then three bytes for every component.
            var components = frame.Length > 5 ? frame[5] : 0;
            if (components == 1)
                return new JpegMcuSize(8, 8);
            if (components > 1 && frame.Length >= 6 + components * 3)
            {
                var factors = Enumerable.Range(0, components).Select(i => frame[7 + i * 3]).ToList();
                var size = new JpegMcuSize(factors.Max(factor => factor >> 4) * 8, factors.Max(factor => factor & 15) * 8);
                if (size.IsValid)
                    return size;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // The edit itself reports what's wrong with the file.
        }

        return JpegMcuSize.Conservative420;
    }

    internal static void Refresh(Stream source, Stream destination, uint width, uint height, bool turnedUpright, RegionMap? regions = null,
        Attachments? attachments = null, bool isGainMap = false)
    {
        var segments = ReadSegmentsBeforePicture(source);
        var keepIso = isGainMap || attachments is { GainMap.IsEmpty: false };
        segments.RemoveAll(segment => !IsKept(segment) && !(keepIso && segment.Is(App2, IsoGainMap)));
        foreach (var segment in segments.Where(segment => segment.Marker is App0 or App3 or App12 or App13))
            EditedMetadata.ErasePictures(segment.Payload);
        RefreshExif(segments, width, height, turnedUpright);
        RefreshPhotoshop(segments);
        RefreshXmp(segments, width, height, turnedUpright, regions, attachments);

        if (attachments is { Index: { } index, GainMap.IsEmpty: false })
        {
            // The refreshed XMP can itself have changed size. Count SOI and SOS as well.
            var at = AfterLastApp1(segments);
            var tiff = 2 + segments.Take(at).Sum(segment => segment.Payload.Length + 4L) + 8;
            var size = 4 + SizeBehind(segments, -1) + index.Length + 4 + source.Length - source.Position;
            var updated = MultiPictureIndex.WriteEntries(index,
                [(checked((uint)size), 0u), ((uint)attachments.GainMap.Length, checked((uint)(size - tiff)))]);
            segments.Insert(at, new Segment(App2, updated));
        }

        WriteSegments(destination, segments);
        source.CopyTo(destination);
        if (attachments is not null)
        {
            destination.Write(attachments.GainMap.Span);
            destination.Write(attachments.Video.Span);
        }
    }

    /// <summary>
    /// Writes the JPEG with new descriptive metadata. <paramref name="editExif"/> gets the EXIF data
    /// with its header, <paramref name="editXmp"/> the main XMP packet and <paramref name="editIptc"/>
    /// the IPTC block (null when there is none); each returns the same array to keep it, or null to
    /// leave it out. Every other segment and the picture data are copied byte for byte. Returns
    /// false, writing nothing, when nothing changed.
    /// </summary>
    internal static bool RewriteMetadata(
        Stream source,
        Stream destination,
        Func<byte[]?, byte[]?>? editExif,
        Func<byte[]?, byte[]?>? editXmp,
        Func<byte[]?, byte[]?>? editIptc)
    {
        var segments = ReadSegmentsBeforePicture(source);
        var original = segments.ToList();
        var multiPicture = segments.FindIndex(segment => segment.Is(App2, "MPF\0"u8));

        if (editExif is not null)
        {
            var current = segments.Find(segment => segment.Is(App1, Exif));
            var edited = editExif(current?.Payload);
            if (!ReferenceEquals(edited, current?.Payload))
            {
                if (edited?.Length > MaxPayloadBytes)
                    throw new InvalidDataException("The EXIF data is too long for a JPEG segment.");
                // EXIF goes first, behind JFIF.
                Put(segments, current, edited is null ? null : new Segment(App1, edited), segments.FindLastIndex(segment => segment.Marker == App0) + 1);
            }
        }

        if (editXmp is not null)
        {
            var current = segments.Find(segment => segment.Is(App1, Xmp));
            var packet = current?.Payload[Xmp.Length..];
            var edited = editXmp(packet);
            if (!ReferenceEquals(edited, packet))
            {
                if (edited?.Length > MaxPayloadBytes - Xmp.Length)
                    throw new InvalidDataException("The XMP data is too long for a JPEG segment.");
                Put(segments, current, edited is null ? null : new Segment(App1, [.. Xmp, .. edited]), AfterExif(segments));
            }
        }

        if (editIptc is not null)
        {
            var parts = segments.Where(segment => segment.Is(App13, Photoshop)).ToList();
            var resources = parts.SelectMany(part => part.Payload.Skip(Photoshop.Length)).ToArray();
            var block = EditedMetadata.FindPhotoshopResource(resources, IptcResource);
            var edited = editIptc(block);
            if (!ReferenceEquals(edited, block))
            {
                resources = SetIptc(resources, edited);
                var replacement = resources.Length == 0 ? [] : Split(App13, resources, _ => Photoshop.ToArray(), Photoshop.Length);
                if (parts.Count > 0)
                    Replace(segments, parts, replacement);
                else
                    segments.InsertRange(AfterLastApp1(segments), replacement);
            }
        }

        if (segments.SequenceEqual(original))
            return false;

        if (multiPicture >= 0)
            KeepMultiPictureOffsets(original, segments);

        WriteSegments(destination, segments);
        source.CopyTo(destination);
        return true;
    }

    /// <summary>
    /// The metadata of one picture in a JPEG, for <see cref="StripMetadata"/> to change. A part set to
    /// null is removed.
    /// </summary>
    internal sealed class PictureMetadata
    {
        /// <summary>True for a picture stored behind the main one: a gain map, a second view or a preview.</summary>
        public bool IsSecondary { get; init; }

        /// <summary>
        /// For the main picture of a file whose index lists a gain map behind it, the length that gain
        /// map has once its own metadata was changed; null otherwise.
        /// </summary>
        public long? GainMapLength { get; init; }

        /// <summary>The EXIF data, with its "Exif" header.</summary>
        public byte[]? Exif { get; set; }

        public byte[]? Xmp { get; set; }

        /// <summary>The long XMP packet that continues the main one.</summary>
        public byte[]? ExtendedXmp { get; set; }

        /// <summary>Photoshop's resources. A change to <see cref="Iptc"/> is written into them.</summary>
        public byte[]? PhotoshopResources { get; set; }

        /// <summary>The IPTC block among the Photoshop resources.</summary>
        public byte[]? Iptc { get; set; }

        public bool HasComment { get; init; }

        public bool KeepComments { get; set; } = true;

        /// <summary>
        /// Names like "app4" of the segments that are neither one of the parts above nor needed to show
        /// the picture: previews, maker data, thermal and depth data.
        /// </summary>
        public IReadOnlyList<string> OtherSegments { get; init; } = [];

        public bool KeepOtherSegments { get; set; } = true;
    }

    internal sealed record Attachments(byte[]? Index, ReadOnlyMemory<byte> GainMap,
        ReadOnlyMemory<byte> Video, bool HadGainMap, bool HadVideo);

    /// <summary>Split the private work copy so jpegtran only sees the picture it's transforming.</summary>
    internal static Attachments SplitForTransform(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        var segments = ReadSegmentsBeforePicture(file);
        var dataStart = (int)file.Position - 2;
        // Ordinary photos, including ones with captions, need no copy of the compressed data.
        file.Seek(-2, SeekOrigin.End);
        if (file.ReadByte() == 0xFF && file.ReadByte() == EndOfImage &&
            !segments.Any(segment => segment.Is(App2, "MPF\0"u8) || segment.Is(App2, IsoGainMap) ||
                segment.Is(App1, ExtendedXmp) || segment.Is(App1, Xmp) && JpegContainerXmp.HasFields(segment.Payload)))
            return new(null, default, default, false, false);

        if (file.Length > Array.MaxLength)
            throw new InvalidDataException("The JPEG is too large to separate its extra pictures safely.");
        var jpeg = new byte[file.Length];
        file.Position = 0;
        file.ReadExactly(jpeg);
        var main = new Picture(segments, dataStart, FindEndOfPicture(jpeg, dataStart + 2));
        var parts = ReadAttachments(jpeg, main);
        if (main.End < jpeg.Length)
            file.SetLength(main.End);
        return parts;
    }

    private static Attachments ReadAttachments(byte[] jpeg, Picture main)
    {
        var index = main.Segments.Find(segment => segment.Is(App2, "MPF\0"u8))?.Payload;
        var packets = main.Segments.Where(segment => segment.Is(App1, Xmp)).Select(segment => segment.Payload[Xmp.Length..])
            .Concat(main.Segments.Where(segment => segment.Is(App1, ExtendedXmp)).GroupBy(ExtendedXmpName)
                .Select(JoinExtendedXmp).OfType<byte[]>()).ToList();
        var directories = packets.Where(JpegContainerXmp.HasFields).Select(JpegContainerXmp.Read).ToList();
        var hasGainMap = directories.Any(d => d.GainMap) || packets.Any(packet => DescribesGainMap(packet)) ||
            main.Segments.Any(segment => segment.Is(App2, IsoGainMap));
        var end = main.End;
        ReadOnlyMemory<byte> gainMap = default;
        if (GainMapInspectionService.FindSecondaryJpeg(jpeg) is { } second && second.Start >= main.End)
        {
            end = second.Start + second.Length;
            var bytes = jpeg.AsMemory(second.Start, second.Length);
            hasGainMap |= bytes.Span.IndexOf(IsoGainMap) >= 0 || DescribesGainMap(bytes.Span);
            if (hasGainMap && index is not null && MultiPictureIndex.ReadEntries(index) is { Count: 2 })
                gainMap = bytes;
        }

        var motion = directories.Where(d => d.Motion).ToList();
        var tail = jpeg.AsSpan(end);
        // A signature without a directory can explain a loss, but never locates a video to copy.
        var hadVideo = tail.IndexOf("ftyp"u8) >= 4 || motion.Count > 0 && tail.IndexOfAnyExcept((byte)0) >= 0;
        ReadOnlyMemory<byte> video = default;
        if (motion is [var directory] && directory.VideoLength >= 12 && directory.VideoLength <= tail.Length &&
            directory.Padding <= jpeg.Length - main.End - directory.VideoLength)
        {
            var candidate = tail[^directory.VideoLength..];
            var size = BinaryPrimitives.ReadUInt32BigEndian(candidate);
            if (candidate[4..8].SequenceEqual("ftyp"u8) && size >= 12 && size <= candidate.Length)
                video = jpeg.AsMemory(jpeg.Length - candidate.Length);
        }
        return new(index, gainMap, video, hasGainMap, hadVideo);
    }

    /// <summary>
    /// Strip the indexed pictures first so the primary learns their final lengths. Only a video
    /// checked for location may follow them on a GPS strip. Other unlisted data stays out.
    /// </summary>
    internal static (bool RemovedVideo, bool CleanedVideo) StripMetadata(byte[] jpeg, Stream destination,
        Action<PictureMetadata> strip, MetadataStripCategory categories)
    {
        var main = ReadPicture(jpeg, 0, jpeg.Length, isSecondary: false);
        var parts = ReadAttachments(jpeg, main);
        var original = main.Segments.FindIndex(segment => segment.Is(App2, "MPF\0"u8));
        var entries = original >= 0 ? MultiPictureIndex.ReadEntries(main.Segments[original].Payload) : null;

        // Offsets count from the TIFF header inside the index segment.
        var tiff = original < 0 ? 0 : main.DataStart - SizeBehind(main.Segments, original) - main.Segments[original].Payload.Length + 4;
        var others = new SortedDictionary<long, (long End, byte[] Bytes)>();
        long? gainMapLength = null;
        foreach (var (size, offset) in entries?.Skip(1).Where(entry => entry.Offset != 0) ?? [])
        {
            var start = tiff + offset;
            if (start < main.End || start + size > jpeg.Length)
                throw new InvalidDataException("The file's list of extra pictures points outside it.");
            if (others.ContainsKey(start))
                continue;

            var picture = ReadPicture(jpeg, (int)start, (int)(start + size), isSecondary: true);
            using var bytes = new MemoryStream();
            WriteSegments(bytes, Strip(picture.Segments, isSecondary: true, gainMapLength: null, strip));
            bytes.Write(jpeg, picture.DataStart + 2, picture.End - picture.DataStart - 2);
            others[start] = (start + size, bytes.ToArray());
            if (gainMapLength is null && (picture.Segments.Any(segment => segment.Is(App2, IsoGainMap) ||
                segment.Is(App1, Xmp) && DescribesGainMap(segment.Payload)) ||
                parts.HadGainMap && entries?.Count == 2))
                gainMapLength = bytes.Length;
        }

        if (others.Zip(others.Skip(1)).Any(pair => pair.First.Value.End > pair.Second.Key))
            throw new InvalidDataException("The file's list of extra pictures has them overlap.");

        // The cleaner only takes out places. The MP4's other boxes name the camera, the dates and the
        // software, so any other strip leaves the video out.
        var video = categories == MetadataStripCategory.Gps ? MotionPhotoVideo.StripLocation(parts.Video) : default;
        var segments = Strip(main.Segments, isSecondary: false, gainMapLength, picture =>
        {
            strip(picture);
            picture.Xmp = JpegContainerXmp.Update(picture.Xmp, gainMapLength, video.Length);
            picture.ExtendedXmp = JpegContainerXmp.Update(picture.ExtendedXmp, gainMapLength, video.Length);
        });
        var index = segments.FindIndex(segment => segment.Is(App2, "MPF\0"u8));

        if (entries is not null)
        {
            var mainLength = 2 + segments.Sum(segment => segment.Payload.Length + 4L) + (main.End - main.DataStart);
            var newTiff = 2 + segments.Take(index).Sum(segment => segment.Payload.Length + 4L) + 4 + 4;
            var moved = new Dictionary<long, (long Start, int Length)>();
            var position = mainLength;
            foreach (var (start, other) in others)
            {
                moved[start] = (position, other.Bytes.Length);
                position += other.Bytes.Length;
            }

            var updated = entries.Select((entry, i) =>
                i == 0 ? ((uint)mainLength, 0u)
                : entry.Offset == 0 ? entry
                : ((uint)moved[tiff + entry.Offset].Length, (uint)(moved[tiff + entry.Offset].Start - newTiff))).ToList();
            segments[index] = segments[index] with { Payload = MultiPictureIndex.WriteEntries(segments[index].Payload, updated) };
        }

        WriteSegments(destination, segments);
        destination.Write(jpeg, main.DataStart + 2, main.End - main.DataStart - 2);
        foreach (var other in others.Values)
            destination.Write(other.Bytes);
        destination.Write(video.Span);
        return (parts.HadVideo && video.IsEmpty, !video.IsEmpty && video.Length != parts.Video.Length);
    }

    /// <summary>
    /// Whether a JPEG holds an HDR gain map or a motion video beside its picture, which a re-encode
    /// can't carry. False for anything else, or a file this can't take apart.
    /// </summary>
    internal static (bool GainMap, bool Video) ReadExtraParts(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            Span<byte> start = stackalloc byte[3];
            if (stream.Length > Array.MaxLength || stream.ReadAtLeast(start, 3, throwOnEndOfStream: false) < 3 ||
                !start.SequenceEqual((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
                return default;

            var jpeg = new byte[stream.Length];
            stream.Position = 0;
            stream.ReadExactly(jpeg);
            var parts = ReadAttachments(jpeg, ReadPicture(jpeg, 0, jpeg.Length, isSecondary: false));
            return (parts.HadGainMap, parts.HadVideo);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>
    /// True when something other than padding follows the main picture's end marker: a gain map, a
    /// second view or a motion photo's video. Throws <see cref="InvalidDataException"/> or
    /// <see cref="EndOfStreamException"/> for a file this can't take apart.
    /// </summary>
    internal static bool HasDataAfterPicture(byte[] jpeg)
        => jpeg.AsSpan(ReadPicture(jpeg, 0, jpeg.Length, isSecondary: false).End).IndexOfAnyExcept((byte)0) >= 0;

    /// <summary>The segments ahead of a picture, where its picture data starts (the start-of-scan marker) and where it ends.</summary>
    private sealed record Picture(List<Segment> Segments, int DataStart, int End);

    /// <summary>The main picture ends at its end marker; a picture the index lists ends where the index says.</summary>
    private static Picture ReadPicture(byte[] jpeg, int start, int end, bool isSecondary)
    {
        using var stream = new MemoryStream(jpeg, start, end - start, writable: false);
        var segments = ReadSegmentsBeforePicture(stream);
        var dataStart = start + (int)stream.Position - 2;
        return new Picture(segments, dataStart, isSecondary ? end : FindEndOfPicture(jpeg.AsSpan(0, end), dataStart + 2));
    }

    /// <summary>
    /// Right behind the end marker of the picture data that starts at <paramref name="at"/> (right
    /// behind its start-of-scan marker), or the end of the data when it has none.
    /// </summary>
    private static int FindEndOfPicture(ReadOnlySpan<byte> data, int at)
    {
        // Each turn skips a segment (a scan header, or tables between the scans of a progressive
        // picture) and the coded data behind it, up to the next marker.
        while (at + 2 <= data.Length)
        {
            at += Math.Max(2, (int)BinaryPrimitives.ReadUInt16BigEndian(data[at..]));
            while (true)
            {
                var next = at < data.Length ? data[at..].IndexOf((byte)0xFF) : -1;
                if (next < 0)
                    return data.Length;
                at += next + 1;
                while (at < data.Length && data[at] == 0xFF)
                    at++;
                if (at >= data.Length)
                    return data.Length;

                var marker = data[at++];
                if (marker == EndOfImage)
                    return at;
                // A zero stands for a coded 0xFF, and restart markers have no length.
                if (marker is not (0x00 or 0x01 or >= 0xD0 and <= 0xD7))
                    break;
            }
        }

        return data.Length;
    }

    // An HDR photo's gain map is a picture of its own, and this XMP tells readers how to apply it.
    internal static bool DescribesGainMap(ReadOnlySpan<byte> xmp)
        => xmp.IndexOf("http://ns.adobe.com/hdr-gain-map/"u8) >= 0 ||
           xmp.IndexOf("http://ns.apple.com/HDRGainMap/"u8) >= 0;

    private static List<Segment> Strip(List<Segment> original, bool isSecondary, long? gainMapLength, Action<PictureMetadata> strip)
    {
        var segments = original.ToList();
        var exif = segments.Find(segment => segment.Is(App1, Exif));
        var xmp = segments.Find(segment => segment.Is(App1, Xmp));
        // V140-349: an editor may add a second standard packet behind the first; each one is stripped.
        var moreXmp = segments.Where(segment => segment.Is(App1, Xmp) && !ReferenceEquals(segment, xmp)).ToList();
        var extendedParts = segments.Where(segment => segment.Is(App1, ExtendedXmp)).GroupBy(ExtendedXmpName).FirstOrDefault()?.ToList() ?? [];
        var extended = extendedParts.Count == 0 ? null : JoinExtendedXmp(extendedParts);
        if (extended is null)
            extendedParts = [];
        var photoshop = segments.Where(segment => segment.Is(App13, Photoshop)).ToList();
        var resources = photoshop.Count == 0 ? null : photoshop.SelectMany(part => part.Payload.Skip(Photoshop.Length)).ToArray();
        var fields = new HashSet<Segment>([.. photoshop, .. extendedParts, .. moreXmp, .. new[] { exif, xmp }.OfType<Segment>()], ReferenceEqualityComparer.Instance);
        var others = segments.Where(segment => segment.Marker is >= App0 and <= App15 && !fields.Contains(segment) && !IsPictureStructure(segment)).ToList();

        var picture = new PictureMetadata
        {
            IsSecondary = isSecondary,
            GainMapLength = gainMapLength,
            Exif = exif?.Payload,
            Xmp = xmp?.Payload[Xmp.Length..],
            ExtendedXmp = extended,
            PhotoshopResources = resources,
            Iptc = resources is null ? null : EditedMetadata.FindPhotoshopResource(resources, IptcResource),
            HasComment = segments.Any(segment => segment.Marker == Comment),
            OtherSegments = others.Select(segment => $"app{segment.Marker - App0}").Distinct().ToList()
        };
        var (originalXmp, originalIptc) = (picture.Xmp, picture.Iptc);
        strip(picture);

        if (!ReferenceEquals(picture.Exif, exif?.Payload))
        {
            if (picture.Exif?.Length > MaxPayloadBytes)
                throw new InvalidDataException("The EXIF data is too long for a JPEG segment.");
            Put(segments, exif, picture.Exif is null ? null : new Segment(App1, picture.Exif), segments.FindLastIndex(segment => segment.Marker == App0) + 1);
        }

        var packet = picture.Xmp;
        if (!ReferenceEquals(picture.ExtendedXmp, extended))
        {
            var replacement = new List<Segment>();
            if (picture.ExtendedXmp is { } longPacket)
            {
                // The long packet goes by the MD5 of its content, and the main one names it.
                var name = Convert.ToHexString(MD5.HashData(longPacket));
                replacement = Split(App1, longPacket, offset => ExtendedXmpHeader(name, longPacket.Length, offset), ExtendedXmp.Length + 40);
                var oldName = Encoding.ASCII.GetBytes(ExtendedXmpName(extendedParts[0]));
                if (packet is not null && packet.AsSpan().IndexOf(oldName) is var at and >= 0)
                {
                    packet = packet.ToArray();
                    Encoding.ASCII.GetBytes(name).CopyTo(packet, at);
                }
            }

            Replace(segments, extendedParts, replacement);
        }

        if (!ReferenceEquals(packet, originalXmp))
        {
            if (packet?.Length > MaxPayloadBytes - Xmp.Length)
                throw new InvalidDataException("The XMP data is too long for a JPEG segment.");
            Put(segments, xmp, packet is null ? null : new Segment(App1, [.. Xmp, .. packet]), AfterExif(segments));
        }

        foreach (var extra in moreXmp)
        {
            var part = new PictureMetadata
            {
                IsSecondary = isSecondary,
                GainMapLength = gainMapLength,
                Xmp = extra.Payload[Xmp.Length..],
                HasComment = picture.HasComment
            };
            var before = part.Xmp;
            strip(part);
            if (ReferenceEquals(part.Xmp, before))
                continue;
            if (part.Xmp?.Length > MaxPayloadBytes - Xmp.Length)
                throw new InvalidDataException("The XMP data is too long for a JPEG segment.");
            Replace(segments, [extra], part.Xmp is null ? [] : [new Segment(App1, [.. Xmp, .. part.Xmp])]);
        }

        var kept = picture.PhotoshopResources;
        if (kept is not null && !ReferenceEquals(picture.Iptc, originalIptc))
            kept = SetIptc(kept, picture.Iptc);
        if (!ReferenceEquals(kept, resources))
            Replace(segments, photoshop, kept is not { Length: > 0 } ? [] : Split(App13, kept, _ => Photoshop.ToArray(), Photoshop.Length));

        if (!picture.KeepComments)
            segments.RemoveAll(segment => segment.Marker == Comment);
        if (!picture.KeepOtherSegments)
        {
            var unwanted = others.ToHashSet(ReferenceEqualityComparer.Instance);
            segments.RemoveAll(unwanted.Contains);
        }

        return segments;
    }

    /// <summary>
    /// Segments the picture needs to be shown as it is: tables and frame headers, JFIF, Adobe's color
    /// transform, the color profile, the index of the other pictures and the ISO gain map numbers.
    /// </summary>
    private static bool IsPictureStructure(Segment segment) => segment.Marker switch
    {
        App0 => segment.Is(App0, Jfif),
        App2 => segment.Is(App2, ColorProfile) || segment.Is(App2, "MPF\0"u8) || segment.Is(App2, IsoGainMap),
        App14 => true,
        >= App0 and <= App15 => false,
        _ => true
    };

    /// <summary>Puts the IPTC block among Photoshop's resources, or removes it when it's null.</summary>
    private static byte[] SetIptc(byte[] resources, byte[]? block)
    {
        resources = EditedMetadata.SetPhotoshopResource(resources, IptcResource, block);
        // Photoshop keeps a checksum of the block to notice other programs changing it.
        if (EditedMetadata.FindPhotoshopResource(resources, IptcDigestResource) is not null)
            resources = EditedMetadata.SetPhotoshopResource(resources, IptcDigestResource, block is null ? null : MD5.HashData(block));
        return resources;
    }

    private const int IptcResource = 1028;
    private const int IptcDigestResource = 1061;

    private static void WriteSegments(Stream destination, List<Segment> segments)
    {
        destination.Write([0xFF, 0xD8]);
        Span<byte> header = stackalloc byte[4];
        foreach (var segment in segments)
        {
            header[0] = 0xFF;
            header[1] = segment.Marker;
            BinaryPrimitives.WriteUInt16BigEndian(header[2..], checked((ushort)(segment.Payload.Length + 2)));
            destination.Write(header);
            destination.Write(segment.Payload);
        }

        destination.Write([0xFF, StartOfScan]);
    }

    /// <summary>Replaces <paramref name="old"/>, or inserts the new segment at <paramref name="at"/> when there was none.</summary>
    private static void Put(List<Segment> segments, Segment? old, Segment? replacement, int at)
    {
        if (old is not null)
            Replace(segments, [old], replacement is null ? [] : [replacement]);
        else if (replacement is not null)
            segments.Insert(at, replacement);
    }

    // JFIF comes first and EXIF right behind it.
    private static int AfterExif(List<Segment> segments)
    {
        var exif = segments.FindLastIndex(segment => segment.Is(App1, Exif) || segment.Is(App0, Jfif));
        return exif + 1;
    }

    private static int AfterLastApp1(List<Segment> segments)
        => Math.Max(AfterExif(segments), segments.FindLastIndex(segment => segment.Marker == App1) + 1);

    /// <summary>
    /// A multi-picture file (MPO, Ultra HDR and other gain-map photos) finds its other pictures by
    /// their distance from its own segment, and records how long the main picture is. New segments
    /// go in front of it, which doesn't change that distance; a segment behind it that changed size
    /// moves the pictures, so the distances are corrected. Any segment that changed size changes
    /// the main picture's length.
    /// </summary>
    private static void KeepMultiPictureOffsets(List<Segment> original, List<Segment> segments)
    {
        var before = original.FindIndex(segment => segment.Is(App2, "MPF\0"u8));
        var after = segments.FindIndex(segment => segment.Is(App2, "MPF\0"u8));
        if (before < 0 || after < 0)
            return;

        var shift = SizeBehind(segments, after) - SizeBehind(original, before);
        var growth = SizeBehind(segments, -1) - SizeBehind(original, -1);
        if (shift != 0 || growth != 0)
            segments[after] = segments[after] with { Payload = MultiPictureIndex.Shift(segments[after].Payload, shift, growth) };
    }

    private static long SizeBehind(List<Segment> segments, int index)
        => segments.Skip(index + 1).Sum(segment => segment.Payload.Length + 4L);

    /// <summary>Leaves the stream right behind the marker that starts the picture data.</summary>
    private static List<Segment> ReadSegmentsBeforePicture(Stream source)
    {
        var segments = new List<Segment>();
        Span<byte> two = stackalloc byte[2];
        source.ReadExactly(two);
        if (two[0] != 0xFF || two[1] != 0xD8)
            throw new InvalidDataException("The file doesn't start like a JPEG.");

        while (true)
        {
            source.ReadExactly(two);
            if (two[0] != 0xFF)
                throw new InvalidDataException("The JPEG has a damaged segment.");
            while (two[1] == 0xFF)
                source.ReadExactly(two[1..]);

            var marker = two[1];
            if (marker == StartOfScan)
                return segments;

            source.ReadExactly(two);
            var length = BinaryPrimitives.ReadUInt16BigEndian(two);
            if (length < 2)
                throw new InvalidDataException("The JPEG has a damaged segment.");

            var payload = new byte[length - 2];
            source.ReadExactly(payload);
            segments.Add(new Segment(marker, payload));
        }
    }

    // C4, C8 and CC mean something else.
    private static bool IsFrameHeader(byte marker) => marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);

    private static bool IsKept(Segment segment) => segment.Marker switch
    {
        App0 => segment.Is(App0, Jfif) || IsCanonTags(segment),
        App1 => segment.Is(App1, Exif) || segment.Is(App1, Xmp) || segment.Is(App1, ExtendedXmp),
        App2 => segment.Is(App2, ColorProfile),
        App3 => segment.Is(App3, "Meta\0\0"u8) || segment.Is(App3, "META\0\0"u8), // Kodak
        App12 or App13 or App14 => true,
        > App2 and <= App15 => false,
        _ => true
    };

    // Early PowerShots stored their tags the way their RAW files do.
    private static bool IsCanonTags(Segment segment)
        => segment.Payload.Length > 14 && segment.Payload.AsSpan(6, 8).SequenceEqual("HEAPJPGM"u8);

    private static void RefreshExif(List<Segment> segments, uint width, uint height, bool turnedUpright)
    {
        var parts = segments.Where(segment => segment.Is(App1, Exif)).ToList();
        while (parts.Count > 0)
        {
            // Long EXIF data continues in the next segments, which then don't start with "II" or "MM".
            var next = parts.FindIndex(1, part => part.Payload.AsSpan(Exif.Length) is var data && (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)));
            var group = parts[..(next < 0 ? parts.Count : next)];
            parts.RemoveRange(0, group.Count);

            var exif = group.SelectMany(part => part.Payload.Skip(Exif.Length)).ToArray();
            EditedMetadata.RefreshExif(exif, width, height, turnedUpright);

            var position = 0;
            foreach (var part in group)
            {
                var data = part.Payload.AsSpan(Exif.Length);
                exif.AsSpan(position, data.Length).CopyTo(data);
                position += data.Length;
            }
        }
    }

    private static void RefreshPhotoshop(List<Segment> segments)
    {
        var parts = segments.Where(segment => segment.Is(App13, Photoshop)).ToList();
        if (parts.Count == 0)
            return;

        var resources = parts.SelectMany(part => part.Payload.Skip(Photoshop.Length)).ToArray();
        var kept = EditedMetadata.RemovePhotoshopThumbnails(resources);
        if (!ReferenceEquals(kept, resources))
            Replace(segments, parts, Split(App13, kept, _ => Photoshop.ToArray(), Photoshop.Length));
    }

    private static void RefreshXmp(List<Segment> segments, uint width, uint height, bool turnedUpright, RegionMap? regions, Attachments? attachments)
    {
        byte[]? UpdateDirectory(byte[]? result)
        {
            return attachments is null ? result : JpegContainerXmp.Update(result,
                attachments.GainMap.IsEmpty ? null : attachments.GainMap.Length, attachments.Video.Length);
        }

        var newNames = new Dictionary<string, string>();
        foreach (var parts in segments.Where(segment => segment.Is(App1, ExtendedXmp)).GroupBy(ExtendedXmpName).ToList())
        {
            var packet = JoinExtendedXmp(parts);
            var refreshed = packet is null ? null : UpdateDirectory(EditedMetadata.RefreshXmp(packet, width, height, turnedUpright, regions));
            if (refreshed is null)
            {
                Replace(segments, parts, []);
            }
            else if (!ReferenceEquals(refreshed, packet))
            {
                // The long packet goes by the MD5 of its content.
                var name = Convert.ToHexString(MD5.HashData(refreshed));
                newNames[parts.Key] = name;
                Replace(segments, parts, Split(App1, refreshed, offset => ExtendedXmpHeader(name, refreshed.Length, offset), ExtendedXmp.Length + 40));
            }
        }

        foreach (var segment in segments.Where(segment => segment.Is(App1, Xmp)).ToList())
        {
            var packet = segment.Payload[Xmp.Length..];
            foreach (var (oldName, newName) in newNames)
            {
                if (packet.AsSpan().IndexOf(Encoding.ASCII.GetBytes(oldName)) is var at and >= 0)
                    Encoding.ASCII.GetBytes(newName).CopyTo(packet, at);
            }

            var refreshed = EditedMetadata.RefreshXmp(packet, width, height, turnedUpright, regions);
            if (refreshed?.Length > MaxPayloadBytes - Xmp.Length)
                refreshed = EditedMetadata.ContainsEncodedPicture(packet) ? null : packet;
            refreshed = UpdateDirectory(refreshed);
            if (refreshed?.Length > MaxPayloadBytes - Xmp.Length)
                throw new InvalidDataException("The updated directory is too long for a JPEG segment.");
            Replace(segments, [segment], refreshed is null ? [] : [new Segment(App1, [.. Xmp, .. refreshed])]);
        }
    }

    private static string ExtendedXmpName(Segment segment)
        => segment.Payload.Length < ExtendedXmp.Length + 40
            ? ""
            : Encoding.ASCII.GetString(segment.Payload, ExtendedXmp.Length, 32);

    /// <summary>Name (32 characters), full length (4) and offset of this piece (4).</summary>
    private static byte[] ExtendedXmpHeader(string name, int length, int offset)
    {
        var header = new byte[ExtendedXmp.Length + 40];
        ExtendedXmp.CopyTo(header);
        Encoding.ASCII.GetBytes(name).CopyTo(header, ExtendedXmp.Length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(ExtendedXmp.Length + 32), length);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(ExtendedXmp.Length + 36), offset);
        return header;
    }

    /// <summary>Returns null when pieces are missing or damaged.</summary>
    private static byte[]? JoinExtendedXmp(IEnumerable<Segment> parts)
    {
        using var packet = new MemoryStream();
        var pieces = parts
            .Where(part => part.Payload.Length >= ExtendedXmp.Length + 40)
            .Select(part => (
                Length: BinaryPrimitives.ReadUInt32BigEndian(part.Payload.AsSpan(ExtendedXmp.Length + 32)),
                Offset: BinaryPrimitives.ReadUInt32BigEndian(part.Payload.AsSpan(ExtendedXmp.Length + 36)),
                part.Payload))
            .OrderBy(piece => piece.Offset)
            .ToList();
        foreach (var piece in pieces)
        {
            if (piece.Offset != packet.Length)
                return null;
            packet.Write(piece.Payload, ExtendedXmp.Length + 40, piece.Payload.Length - ExtendedXmp.Length - 40);
        }

        return pieces.Count > 0 && pieces[0].Length == packet.Length ? packet.ToArray() : null;
    }

    private static List<Segment> Split(byte marker, byte[] data, Func<int, byte[]> createHeader, int headerLength)
    {
        var parts = new List<Segment>();
        for (var offset = 0; offset < data.Length; offset += MaxPayloadBytes - headerLength)
        {
            var length = Math.Min(data.Length - offset, MaxPayloadBytes - headerLength);
            parts.Add(new Segment(marker, [.. createHeader(offset), .. data.AsSpan(offset, length)]));
        }

        return parts;
    }

    /// <summary>The index of a multi-picture file: "MPF\0", a TIFF header, and a directory listing each picture.</summary>
    private static class MultiPictureIndex
    {
        private const ushort EntriesTag = 0xB002;
        private const int EntrySize = 16;

        /// <summary>
        /// Moves every other picture by <paramref name="shift"/> bytes and makes this picture, the
        /// first one listed, <paramref name="growth"/> bytes longer. This picture stays at 0.
        /// </summary>
        internal static byte[] Shift(byte[] payload, long shift, long growth)
        {
            var copy = payload.ToArray();
            var tiff = copy.AsSpan(4);
            var little = tiff.StartsWith("II*\0"u8);
            if (tiff.Length < 8 || (!little && !tiff.StartsWith("MM\0*"u8)))
                return payload;

            var directory = Read32(tiff, 4, little);
            if (directory > tiff.Length - 2)
                return payload;

            var count = Read16(tiff, (int)directory, little);
            for (var i = 0; i < count; i++)
            {
                var entry = (int)directory + 2 + i * 12;
                if (entry + 12 > tiff.Length || Read16(tiff, entry, little) != EntriesTag)
                    continue;

                var length = Read32(tiff, entry + 4, little);
                var start = Read32(tiff, entry + 8, little);
                for (long at = start + 8; at + 4 <= start + length && at + 4 <= tiff.Length; at += EntrySize)
                {
                    var offset = Read32(tiff, (int)at, little);
                    if (offset == 0)
                    {
                        // A size of 0 means the writer didn't record it, and one the change can't
                        // fit was wrong already; both are left alone.
                        var size = Read32(tiff, (int)at - 4, little);
                        if (at == start + 8 && size != 0 && size + growth is > 0 and <= uint.MaxValue)
                            Write32(tiff, (int)at - 4, (uint)(size + growth), little);
                        continue;
                    }

                    var moved = offset + shift;
                    if (moved is < 0 or > uint.MaxValue)
                        throw new InvalidDataException("The file's list of extra pictures points past what a JPEG can hold.");
                    Write32(tiff, (int)at, (uint)moved, little);
                }
            }

            return copy;
        }

        /// <summary>The size and offset of every picture the index lists, or null when it lists none it can read.</summary>
        internal static List<(uint Size, uint Offset)>? ReadEntries(byte[] payload)
        {
            if (FindEntries(payload) is not var (start, count, little))
                return null;

            var tiff = payload.AsSpan(4);
            var entries = new List<(uint Size, uint Offset)>(count);
            for (var at = start; at < start + count * EntrySize; at += EntrySize)
                entries.Add((Read32(tiff, at + 4, little), Read32(tiff, at + 8, little)));
            return entries;
        }

        /// <summary>Writes new sizes and offsets in place of the ones <see cref="ReadEntries"/> read.</summary>
        internal static byte[] WriteEntries(byte[] payload, IReadOnlyList<(uint Size, uint Offset)> entries)
        {
            var copy = payload.ToArray();
            var (start, _, little) = FindEntries(copy) ?? throw new InvalidDataException("The file's list of extra pictures can't be read.");
            var tiff = copy.AsSpan(4);
            for (var i = 0; i < entries.Count; i++)
            {
                Write32(tiff, start + i * EntrySize + 4, entries[i].Size, little);
                Write32(tiff, start + i * EntrySize + 8, entries[i].Offset, little);
            }

            return copy;
        }

        /// <summary>Where the list of pictures starts behind the TIFF header, how many it holds and its byte order.</summary>
        private static (int Start, int Count, bool Little)? FindEntries(byte[] payload)
        {
            var tiff = payload.AsSpan(4);
            var little = tiff.StartsWith("II*\0"u8);
            if (tiff.Length < 8 || (!little && !tiff.StartsWith("MM\0*"u8)))
                return null;

            var directory = Read32(tiff, 4, little);
            if (directory > tiff.Length - 2)
                return null;

            var count = Read16(tiff, (int)directory, little);
            for (var i = 0; i < count; i++)
            {
                var entry = (int)directory + 2 + i * 12;
                if (entry + 12 > tiff.Length)
                    return null;
                if (Read16(tiff, entry, little) != EntriesTag)
                    continue;

                var start = Read32(tiff, entry + 8, little);
                var pictures = Read32(tiff, entry + 4, little) / EntrySize;
                return pictures > 0 && start + pictures * (long)EntrySize <= tiff.Length ? ((int)start, (int)pictures, little) : null;
            }

            return null;
        }

        private static ushort Read16(Span<byte> data, int at, bool little)
            => little ? BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

        private static uint Read32(Span<byte> data, int at, bool little)
            => little ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

        private static void Write32(Span<byte> data, int at, uint value, bool little)
        {
            if (little)
                BinaryPrimitives.WriteUInt32LittleEndian(data[at..], value);
            else
                BinaryPrimitives.WriteUInt32BigEndian(data[at..], value);
        }
    }

    private static void Replace(List<Segment> segments, IEnumerable<Segment> old, List<Segment> replacement)
    {
        var stale = old.ToHashSet(ReferenceEqualityComparer.Instance);
        var at = segments.FindIndex(stale.Contains);
        segments.RemoveAll(stale.Contains);
        segments.InsertRange(at, replacement);
    }
}
