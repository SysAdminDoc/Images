using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

[Flags]
public enum MetadataStripCategory
{
    None = 0,
    Gps = 1 << 0,
    DeviceInfo = 1 << 1,
    Timestamps = 1 << 2,
    Software = 1 << 3,
    All = Gps | DeviceInfo | Timestamps | Software
}

public sealed record MetadataStripResult(int RemovedCount, IReadOnlyList<string> RemovedTagNames)
{
    public bool MotionVideoRemoved { get; init; }
    internal string Describe(string message, bool toast = false)
    {
        if (!MotionVideoRemoved)
            return message;
        if (RemovedTagNames is ["MotionPhoto:Video"])
            return Strings.MainMotionVideoRemoved;
        return message + (toast ? Environment.NewLine : " ") + Strings.MainMotionVideoRemoved;
    }

    public bool ReadFailed { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// In-place metadata editing operations. Lossless formats keep their pixel
/// data bit-identical, and a JPEG keeps its picture data byte for byte, gain
/// map included: only the segments in front of each picture change.
/// Every frame of an animation and every page of a TIFF is processed. A
/// file that can't be written back whole is refused, never flattened.
/// Writes are atomic: a temp file is produced alongside the source and
/// then swapped on success, so a crash mid-write leaves the original
/// file untouched.
/// GPS strips cover EXIF GPS tags, XMP GPS/location properties, and IPTC
/// location records; "All" removes every profile but the color one, and
/// comments and other text too.
/// </summary>
public static class MetadataEditService
{
    private const ushort LastGpsTag = 0x1F;

    private static readonly IptcTag[] IptcLocationTags =
    [
        IptcTag.City, IptcTag.SubLocation, IptcTag.ProvinceState,
        IptcTag.CountryCode, IptcTag.Country
    ];

    private static readonly HashSet<string> XmpLocationLocalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "City", "State", "Country", "CountryCode", "CountryName",
        "Location", "LocationShown", "LocationCreated", "ProvinceState", "Sublocation"
    };

    private static readonly HashSet<string> XmpLocationNamespaces = new(StringComparer.Ordinal)
    {
        "http://ns.adobe.com/photoshop/1.0/",
        "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/",
        "http://iptc.org/std/Iptc4xmpExt/2008-02-29/"
    };

    private static readonly HashSet<string> DeviceInfoTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "Make", "Model", "BodySerialNumber", "LensSerialNumber",
        "LensMake", "LensModel", "LensSpecification",
        "CameraOwnerName", "ImageUniqueID", "SerialNumber"
    };

    private static readonly HashSet<string> TimestampTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "DateTime", "DateTimeOriginal", "DateTimeDigitized",
        "OffsetTime", "OffsetTimeOriginal", "OffsetTimeDigitized",
        "SubsecTime", "SubsecTimeOriginal", "SubsecTimeDigitized"
    };

    private static readonly HashSet<string> SoftwareTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "Software", "ProcessingSoftware", "HostComputer",
        "ImageDescription", "UserComment", "Comment", "Description"
    };

    // The TIFF codec keeps these next to the EXIF data and writes them back from here.
    private static readonly string[] TiffTextAttributes =
    [
        "tiff:artist", "tiff:copyright", "tiff:document", "tiff:hostcomputer", "tiff:make",
        "tiff:model", "tiff:software", "tiff:timestamp", "label"
    ];

    /// <summary>
    /// Removes all GPS EXIF values from <paramref name="path"/> and
    /// writes the result back in-place.  Returns the number of GPS
    /// fields that were removed; returns 0 if no GPS data was present.
    /// </summary>
    public static int StripGpsMetadata(string path, Action? beforeWrite = null)
    {
        var result = StripMetadata(path, MetadataStripCategory.Gps, beforeWrite);
        return result.RemovedCount;
    }

    /// <summary>
    /// Removes EXIF tags matching the specified categories from <paramref name="path"/>
    /// and writes the result back in-place. Returns details about what was removed.
    /// <paramref name="beforeWrite"/> runs only when there is something to write, right before the
    /// file changes. An exception from it leaves the file alone.
    /// </summary>
    public static MetadataStripResult StripMetadata(string path, MetadataStripCategory categories, Action? beforeWrite = null)
    {
        if (categories == MetadataStripCategory.None)
            return new MetadataStripResult(0, []);

        var layout = InPlaceImageFile.Inspect(path);
        if (InPlaceImageFile.GetBlockReason(path, layout) is { } reason)
        {
            // "Nothing to remove" is still a true answer for a file that can't be rewritten.
            var preview = PreviewStrip(path, categories);
            if (preview.ReadFailed)
                throw new InvalidOperationException(preview.ErrorMessage);
            return preview.RemovedCount == 0 ? preview : throw new InPlaceEditRefusedException(reason);
        }

        if (ReadJpeg(path) is { } jpeg)
        {
            using var stripped = new MemoryStream();
            if (StripJpeg(jpeg, categories, stripped) is { } jpegResult)
            {
                if (jpegResult.RemovedCount > 0)
                    ReplaceFile(path, stripped.WriteTo, beforeWrite);
                return jpegResult;
            }

            // V140-249: a JPEG is never flattened. Re-encoding one the rewriter can't take apart
            // would drop its gain map, second views and trailing data and cost quality.
            var preview = PreviewStrip(path, categories);
            if (preview.ReadFailed)
                throw new InvalidOperationException(preview.ErrorMessage);
            return preview.RemovedCount == 0 ? preview : throw new InPlaceEditRefusedException(Strings.MetadataStripJpegUnreadable);
        }

        using var frames = InPlaceImageFile.ReadFrames(path, layout);

        var result = StripCore(frames, categories);
        if (result.RemovedCount == 0)
            return result;

        foreach (var frame in frames)
            EditedMetadata.Refresh(frame);
        InPlaceImageFile.KeepCompression(frames);
        ReplaceFile(path, stream => InPlaceImageFile.Write(frames, stream), beforeWrite);
        return result;
    }

    /// <summary>Writes the file anew next to it and swaps it in, so a failure leaves the original.</summary>
    private static void ReplaceFile(string path, Action<Stream> write, Action? beforeWrite)
    {
        var dir = Path.GetDirectoryName(path) ?? Path.GetTempPath();
        var tmp = Path.Combine(dir, $".images-{Guid.NewGuid():N}{Path.GetExtension(path)}.tmp");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite))
                write(stream);
            beforeWrite?.Invoke();
            // V140-266: "Keep the original modified date" applies here as it does to edits.
            var keptDate = ModifiedDatePolicy.Capture(path);
            AtomicFileReplace.ReplaceExisting(tmp, path);
            ModifiedDatePolicy.Stamp(path, keptDate);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>The whole file when it's a JPEG, or null.</summary>
    private static byte[]? ReadJpeg(string path)
    {
        if (SupportedImageFormats.IsRawExtension(Path.GetExtension(path)))
            return null;

        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> start = stackalloc byte[3];
        if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length ||
            !start.SequenceEqual((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return null;

        var jpeg = new byte[stream.Length];
        stream.Position = 0;
        stream.ReadExactly(jpeg);
        return jpeg;
    }

    /// <summary>
    /// Removes the fields from a JPEG without decoding it. The picture isn't turned, so its
    /// orientation stays. Returns null for a file this can't take apart, which then goes the way
    /// every other format does.
    /// </summary>
    private static MetadataStripResult? StripJpeg(byte[] jpeg, MetadataStripCategory categories, Stream destination)
    {
        // The pictures of one file usually repeat the same tags. Each one counts once.
        var removed = new List<string>();
        try
        {
            var (removedVideo, cleanedVideo) = JpegMetadataSegments.StripMetadata(jpeg, destination, picture =>
                removed.AddRange(StripPicture(picture, categories).Except(removed).ToList()), categories);
            // The MP4 may be the only place that held the location.
            if (cleanedVideo)
                removed.Add("Video:Location");
            if (removedVideo && removed.Count == 0 && categories.HasFlag(MetadataStripCategory.Gps))
                removed.Add("MotionPhoto:Video");
            return new MetadataStripResult(removed.Count, removed) { MotionVideoRemoved = removedVideo && removed.Count > 0 };
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>What <see cref="StripCore(IMagickImage{float}, MetadataStripCategory)"/> does, for one picture of a JPEG.</summary>
    private static List<string> StripPicture(JpegMetadataSegments.PictureMetadata picture, MetadataStripCategory categories)
    {
        if (categories.HasFlag(MetadataStripCategory.All))
            return RemoveEverything(picture);

        var removed = new List<string>();
        var photoshopNames = new List<string>();
        if (picture.PhotoshopResources is { } resources)
            picture.PhotoshopResources = RemovePhotoshopExif(resources, categories, photoshopNames);

        if (picture.Exif is { } data)
        {
            var exif = CodecMetadata.CreateExif(data);
            var tags = FindTags(exif, categories);
            if (tags.Count > 0)
            {
                removed.AddRange(tags.Select(t => t.ToString()));
                foreach (var tag in tags)
                    exif.RemoveValue(tag);
                picture.Exif = exif.Values.Any() ? exif.ToByteArray() : null;
            }
        }

        removed.AddRange(photoshopNames.Except(removed).Select(name => $"Photoshop:{name}"));

        if (categories.HasFlag(MetadataStripCategory.Gps))
        {
            if (picture.Iptc is { } block)
            {
                var iptc = new IptcProfile(block);
                if (RemoveIptcLocation(iptc, removed))
                    picture.Iptc = iptc.ToByteArray() is { Length: > 0 } kept ? kept : null;
            }

            if (picture.ExtendedXmp is { } extended)
                picture.ExtendedXmp = StripLocationXmp(extended, removed);
            if (picture.Xmp is { } xmp)
                picture.Xmp = StripLocationXmp(xmp, removed);
        }

        if (picture.HasComment && ShouldRemoveTag("comment", categories))
        {
            picture.KeepComments = false;
            removed.Add("Text:comment");
        }

        return removed;
    }

    /// <summary>
    /// What <see cref="RemoveEverything(IMagickImage{float})"/> does, for one picture of a JPEG. The
    /// picture isn't turned, so the orientation stays, and a gain map keeps the description that
    /// makes it one. The main picture of a file with a gain map keeps the fields saying it has one.
    /// </summary>
    private static List<string> RemoveEverything(JpegMetadataSegments.PictureMetadata picture)
    {
        var removed = new List<string>();
        if (picture.Exif is { } data)
        {
            var exif = CodecMetadata.CreateExif(data);
            var orientation = EditedMetadata.ReadOrientation(data);
            var kept = orientation > 1 ? OrientationOnly(orientation) : null;
            removed.AddRange(exif.Values.Select(value => value.Tag).Concat(exif.InvalidTags)
                .Where(tag => kept is null || tag != ExifTag.Orientation)
                .Select(tag => tag.ToString())
                .Distinct());
            if (exif.ThumbnailLength > 0)
                removed.Add("Thumbnail");
            if (kept is null || !kept.AsSpan().SequenceEqual(data))
            {
                if (removed.Count == 0)
                    removed.Add("Profile:exif");
                picture.Exif = kept;
            }
        }

        if (picture.IsSecondary && picture.Xmp is { } description && JpegMetadataSegments.DescribesGainMap(description))
        {
            picture.Xmp = StripLocationXmp(description, removed);
        }
        else if (picture.GainMapLength is not null && picture.Xmp is { } packet)
        {
            picture.Xmp = KeepGainMapFields(packet, out var removedOthers);
            if (removedOthers)
                removed.Add("Profile:xmp");
        }
        else if (picture.Xmp is not null)
        {
            removed.Add("Profile:xmp");
            picture.Xmp = null;
        }

        if (picture.ExtendedXmp is not null)
        {
            if (!removed.Contains("Profile:xmp"))
                removed.Add("Profile:xmp");
            picture.ExtendedXmp = null;
        }

        if (picture.PhotoshopResources is not null)
        {
            if (picture.Iptc is not null)
                removed.Add("Profile:iptc");
            removed.Add("Profile:8bim");
            picture.PhotoshopResources = null;
        }

        if (picture.HasComment)
        {
            picture.KeepComments = false;
            removed.Add("Text:comment");
        }

        if (picture.OtherSegments.Count > 0)
        {
            picture.KeepOtherSegments = false;
            removed.AddRange(picture.OtherSegments.Select(name => $"Profile:{name}"));
        }

        return removed;
    }

    private static byte[] OrientationOnly(int orientation)
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)orientation);
        return exif.ToByteArray() ?? throw new InvalidDataException(Strings.MetadataEditOrientationWriteFailed);
    }

    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace GainMapFields = "http://ns.adobe.com/hdr-gain-map/1.0/";
    private static readonly XNamespace Container = "http://ns.google.com/photos/1.0/container/";
    private static readonly XNamespace ContainerItem = "http://ns.google.com/photos/1.0/container/item/";

    /// <summary>
    /// The main picture's XMP cut down to Adobe's hdrgm fields and the container directory listing
    /// the main picture and its gain map, which some readers check before they look for the gain
    /// map. The shared directory rewrite sets the final lengths after this pass. Returns the same
    /// array when there was nothing else to change, or null when the packet holds none of those fields.
    /// </summary>
    private static byte[]? KeepGainMapFields(byte[] packet, out bool removedOthers)
    {
        XDocument doc;
        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            doc = BoundedXmlReader.Load(stream);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            removedOthers = true;
            return null;
        }

        removedOthers = false;
        var rdf = doc.Root?.DescendantsAndSelf(Rdf + "RDF").FirstOrDefault();
        foreach (var node in rdf?.Elements().ToList() ?? [])
        {
            List<XObject> others = node.Name == Rdf + "Description"
                ? [.. node.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name != Rdf + "about" && !IsGainMapField(a.Name)),
                   .. node.Elements().Where(e => !IsGainMapField(e.Name))]
                : [node];
            foreach (var other in others)
            {
                if (other is XAttribute attribute)
                    attribute.Remove();
                else
                    ((XNode)other).Remove();
                removedOthers = true;
            }

            if (node.Parent is not null && !node.HasElements && !node.Attributes().Any(a => IsGainMapField(a.Name)))
                node.Remove();
        }

        if (rdf is null || !rdf.HasElements)
        {
            removedOthers = true;
            return null;
        }

        foreach (var item in rdf.Descendants(Container + "Item").ToList())
        {
            var semantic = (string?)item.Attribute(ContainerItem + "Semantic") ?? (string?)item.Element(ContainerItem + "Semantic");
            if (semantic is not ("Primary" or "GainMap"))
            {
                (item.Parent?.Name == Rdf + "li" ? item.Parent : item).Remove();
                removedOthers = true;
            }
        }

        if (!removedOthers)
            return packet;

        // Declarations of the namespaces that went.
        var used = doc.Descendants()
            .SelectMany(e => e.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => a.Name.Namespace).Append(e.Name.Namespace))
            .ToHashSet();
        foreach (var declaration in doc.Descendants().SelectMany(e => e.Attributes()).Where(a => a.IsNamespaceDeclaration && !used.Contains(XNamespace.Get(a.Value))).ToList())
            declaration.Remove();

        return SerializeXmp(doc);
    }

    private static bool IsGainMapField(XName name) => name.Namespace == GainMapFields || name == Container + "Directory";

    /// <summary>
    /// Removes metadata matching the specified categories from an in-memory image.
    /// Used by copy/export workflows so source files are not changed.
    /// </summary>
    public static MetadataStripResult StripMetadata(MagickImage image, MetadataStripCategory categories)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (categories == MetadataStripCategory.None)
            return new MetadataStripResult(0, []);

        return StripCore(image, categories);
    }

    /// <summary>
    /// Previews which metadata entries would be removed for the given categories without modifying the file.
    /// </summary>
    public static MetadataStripResult PreviewStrip(string path, MetadataStripCategory categories)
    {
        if (categories == MetadataStripCategory.None)
            return new MetadataStripResult(0, []);

        try
        {
            if (BackgroundDecodePolicy.GetHeldType(path) is not null)
                return PreviewDocument(path, categories);

            if (SupportedImageFormats.IsRawExtension(Path.GetExtension(path)) && CodecMetadata.ReadRawExif(path) is null)
                throw new NotSupportedException(Strings.MetadataEditRawCheckUnsupported);

            if (ReadJpeg(path) is { } jpeg && StripJpeg(jpeg, categories, Stream.Null) is { } jpegResult)
                return jpegResult;

            // StripCore mutates only the in-memory frames, which are discarded.
            using var frames = InPlaceImageFile.ReadFrames(path, InPlaceImageFile.Inspect(path));
            var result = StripCore(frames, categories);
            return categories.HasFlag(MetadataStripCategory.Gps) && HasMapPosition(path, frames[0].Format)
                ? new MetadataStripResult(result.RemovedCount + 1, [.. result.RemovedTagNames, "Tiff:MapPosition"])
                : result;
        }
        catch (Exception ex)
        {
            return new MetadataStripResult(0, [])
            {
                ReadFailed = true,
                ErrorMessage = ex.Message
            };
        }
    }

    private static bool HasMapPosition(string path, MagickFormat format)
    {
        if (format is not (MagickFormat.Tiff or MagickFormat.Tiff64))
            return false;

        using var stream = MagickSafeReader.OpenSharedRead(path);
        return TiffTags.HasMapPosition(stream);
    }

    /// <summary>
    /// Documents and archives are decoded only when someone opens them, so this looks at the raw
    /// bytes instead. A PDF or PostScript file keeps its XMP block as plain text.
    /// </summary>
    private static MetadataStripResult PreviewDocument(string path, MetadataStripCategory categories)
    {
        if (SupportedImageFormats.IsArchive(path))
            throw new NotSupportedException(Strings.MetadataEditArchiveNotChecked);

        return categories.HasFlag(MetadataStripCategory.Gps) && ContainsText(path, "GPSLatitude"u8)
            ? new MetadataStripResult(1, ["Xmp:GPSLatitude"])
            : new MetadataStripResult(0, []);
    }

    private static bool ContainsText(string path, ReadOnlySpan<byte> text)
    {
        var buffer = new byte[64 * 1024];
        var kept = 0;
        using var stream = MagickSafeReader.OpenSharedRead(path);
        while (stream.Read(buffer, kept, buffer.Length - kept) is > 0 and var read)
        {
            var filled = buffer.AsSpan(0, kept + read);
            if (filled.IndexOf(text) >= 0)
                return true;

            // Keep the tail, in case the text is split between two reads.
            kept = Math.Min(text.Length - 1, filled.Length);
            filled[^kept..].CopyTo(buffer);
        }

        return false;
    }

    private static MetadataStripResult StripCore(MagickImageCollection frames, MetadataStripCategory categories)
    {
        // Frames usually repeat the same tags. Each one counts once.
        var removedNames = new List<string>();
        foreach (var frame in frames)
            removedNames.AddRange(StripCore(frame, categories).RemovedTagNames.Except(removedNames).ToList());

        return new MetadataStripResult(removedNames.Count, removedNames);
    }

    private static MetadataStripResult StripCore(IMagickImage<float> image, MetadataStripCategory categories)
    {
        if (categories.HasFlag(MetadataStripCategory.All))
        {
            var everything = RemoveEverything(image);
            return new MetadataStripResult(everything.Count, everything);
        }

        var removedNames = new List<string>();

        // First, since setting this profile also replaces the ones stored inside it.
        var photoshopNames = StripPhotoshopExif(image, categories);

        var exif = image.GetExifProfile();
        if (exif is not null)
        {
            var tagsToRemove = FindTags(exif, categories);
            if (tagsToRemove.Count > 0)
            {
                removedNames.AddRange(tagsToRemove.Select(t => t.ToString()));
                foreach (var tag in tagsToRemove)
                    exif.RemoveValue(tag);
                // Setting an EXIF profile with nothing left in it keeps the old one, location and all.
                if (exif.Values.Any())
                    image.SetProfile(exif);
                else
                    image.RemoveProfile(exif.Name);

                // The TIFF reader keeps the description a second time, and the writer would use it.
                if (tagsToRemove.Contains(ExifTag.ImageDescription))
                    image.RemoveAttribute("comment");
            }
        }

        removedNames.AddRange(photoshopNames.Except(removedNames).Select(name => $"Photoshop:{name}"));

        if (categories.HasFlag(MetadataStripCategory.Gps))
            removedNames.AddRange(StripLocationData(image));

        foreach (var name in FindStoredText(image).Where(name => ShouldRemoveTag(name, categories) || IsLocationText(name, categories)))
        {
            image.RemoveAttribute(name);
            removedNames.Add($"Text:{name}");
        }

        // Some programs store the tags of a PNG only as text. That text is never written back, so it
        // just has to count as something to remove.
        if (removedNames.Count == 0 && image.Format == MagickFormat.Png)
            removedNames.AddRange(image.AttributeNames.Where(name => IsTagStoredAsText(name, categories)).Select(name => $"Text:{name}"));

        return new MetadataStripResult(removedNames.Count, removedNames);
    }

    private static List<ExifTag> FindTags(IExifProfile exif, MetadataStripCategory categories)
    {
        // Values of a type the library doesn't expect (signed GPS degrees) sit in its invalid list.
        // Writing the profile back leaves them out, so they only have to be counted here.
        var tags = exif.Values.Select(value => value.Tag).Concat(exif.InvalidTags).Where(tag => ShouldRemoveTag(tag, categories)).ToList();

        // Cameras write which GPS version they use even when they don't know where they are.
        return tags is [var only] && only == ExifTag.GPSVersionID ? [] : tags;
    }

    /// <summary>Photoshop keeps copies of the EXIF data in resources 1058 and 1059.</summary>
    private static List<string> StripPhotoshopExif(IMagickImage<float> image, MetadataStripCategory categories)
    {
        var names = new List<string>();
        if (image.GetProfile("8bim")?.ToByteArray() is not { } resources)
            return names;

        var kept = RemovePhotoshopExif(resources, categories, names);
        if (kept.Length == 0)
            image.RemoveProfile("8bim");
        else if (!ReferenceEquals(kept, resources))
            image.SetProfile(new ImageProfile("8bim", kept));
        return names;
    }

    /// <summary>Returns the same array when no copy of the EXIF data holds a tag to remove.</summary>
    private static byte[] RemovePhotoshopExif(byte[] resources, MetadataStripCategory categories, List<string> names)
    {
        var kept = EditedMetadata.RemovePhotoshopResources(resources, (id, content) =>
        {
            if (id is not (1058 or 1059))
                return false;

            var tags = FindTags(CodecMetadata.CreateExif(content), categories);
            names.AddRange(tags.Select(tag => tag.ToString()));
            return tags.Count > 0;
        });

        return kept.Length == resources.Length ? resources : kept;
    }

    private static bool IsTagStoredAsText(string attribute, MetadataStripCategory categories)
    {
        if (attribute.LastIndexOf(':') is not (var colon and > 0))
            return false;

        var name = attribute[(colon + 1)..];
        return ShouldRemoveTag(name, categories)
            ? name is not ("GPSInfo" or "GPSVersionID")
            : IsLocationText(name, categories);
    }

    private static bool IsLocationText(string name, MetadataStripCategory categories)
        => categories.HasFlag(MetadataStripCategory.Gps) && XmpLocationLocalNames.Contains(name);

    /// <summary>
    /// The comment of the file, and in a PNG every text entry. Names with a colon are the reader's
    /// own notes, and "signature" is a checksum it adds.
    /// </summary>
    internal static List<string> FindStoredText(IMagickImage<float> image)
        => image.AttributeNames
            .Where(name => image.Format == MagickFormat.Png
                ? !name.Contains(':') && name != "signature"
                : name.Equals("comment", StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>
    /// Leaves nothing but the picture and its color profile. Picking tags one by one would miss the
    /// author, the maker notes, the thumbnail and whatever a newer camera adds.
    /// </summary>
    private static List<string> RemoveEverything(IMagickImage<float> image)
    {
        var removed = new List<string>();
        if (image.GetExifProfile() is { } exif)
        {
            removed.AddRange(exif.Values.Select(value => value.Tag.ToString()).Distinct());
            if (exif.ThumbnailLength > 0)
                removed.Add("Thumbnail");
        }

        foreach (var name in image.ProfileNames.Where(name => name is not ("icc" or "icm")).ToList())
        {
            image.RemoveProfile(name);
            if (name != "exif" || removed.Count == 0)
                removed.Add($"Profile:{name}");
        }

        foreach (var name in FindStoredText(image))
        {
            image.RemoveAttribute(name);

            // A TIFF keeps its description as the comment too.
            if (!removed.Contains("ImageDescription"))
                removed.Add($"Text:{name}");
        }

        foreach (var name in TiffTextAttributes)
            image.RemoveAttribute(name);

        if (removed.Count == 0 && image.Format == MagickFormat.Png)
            removed.AddRange(image.AttributeNames.Where(name => name.StartsWith("exif:", StringComparison.OrdinalIgnoreCase)).Select(name => $"Text:{name}"));

        return removed;
    }

    /// <summary>
    /// Removes GPS/location data that lives outside EXIF: XMP GPS properties
    /// (exif namespace) plus photoshop/IPTC-XMP location fields, and IPTC
    /// City/Sublocation/Province/Country records. Non-location XMP content
    /// (ratings, labels, edit provenance) is preserved.
    /// </summary>
    private static List<string> StripLocationData(IMagickImage<float> image)
    {
        var removed = new List<string>();

        var iptc = image.GetIptcProfile();
        if (iptc is not null && RemoveIptcLocation(iptc, removed))
            image.SetProfile(iptc);

        if (JpegMetadataSegments.GetExtendedXmp(image) is { } extended)
        {
            var kept = StripLocationXmp(extended, removed);
            if (!ReferenceEquals(kept, extended))
                JpegMetadataSegments.SetExtendedXmp(image, kept);
        }

        if (image.GetProfile("xmp")?.ToByteArray() is { } xmp)
        {
            var kept = StripLocationXmp(xmp, removed);
            if (kept is null)
                image.RemoveProfile("xmp");
            else if (!ReferenceEquals(kept, xmp))
                image.SetProfile(new ImageProfile("xmp", kept));
        }

        return removed;
    }

    private static bool RemoveIptcLocation(IIptcProfile iptc, List<string> removed)
    {
        var touched = false;
        foreach (var tag in IptcLocationTags)
        {
            if (iptc.RemoveValue(tag))
            {
                removed.Add($"Iptc:{tag}");
                touched = true;
            }
        }

        return touched;
    }

    /// <summary>Returns the same array when the packet has no location, or null when it has to go.</summary>
    private static byte[]? StripLocationXmp(byte[] packet, List<string> removed)
    {
        XDocument doc;
        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            doc = BoundedXmlReader.Load(stream);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            // Unparseable XMP can't be selectively scrubbed; fail closed for
            // a privacy strip and drop the whole packet.
            removed.Add("Profile:xmp");
            return null;
        }

        return RemoveLocation(doc, removed) ? SerializeXmp(doc) : packet;
    }

    /// <summary>Removes location data from an XMP sidecar file. Throws when the file can't be read.</summary>
    internal static void StripSidecarLocation(string sidecarPath)
    {
        var document = BoundedXmlReader.Load(sidecarPath, LoadOptions.PreserveWhitespace);
        if (!RemoveLocation(document, []))
            return;

        var temporaryPath = sidecarPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            document.Save(temporaryPath);
            AtomicFileReplace.Replace(temporaryPath, sidecarPath);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static bool RemoveLocation(XDocument doc, List<string> removed)
    {
        var elements = doc.Descendants().Where(e => IsLocationName(e.Name)).ToList();
        var elementSet = new HashSet<XElement>(elements);
        var changed = false;
        foreach (var element in elements)
        {
            if (element.Ancestors().Any(elementSet.Contains))
                continue;
            removed.Add($"Xmp:{element.Name.LocalName}");
            element.Remove();
            changed = true;
        }

        var attributes = doc.Descendants()
            .SelectMany(e => e.Attributes())
            .Where(a => !a.IsNamespaceDeclaration && IsLocationName(a.Name))
            .ToList();
        foreach (var attribute in attributes)
        {
            removed.Add($"Xmp:{attribute.Name.LocalName}");
            attribute.Remove();
            changed = true;
        }

        return changed;
    }

    /// <summary>Writes an XMP packet the way image files store it: UTF-8 without a declaration.</summary>
    internal static byte[] SerializeXmp(XDocument document)
    {
        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            // The default turns the line breaks inside captions into Windows ones.
            NewLineHandling = NewLineHandling.Entitize
        };
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, settings))
            document.Save(writer);
        return buffer.ToArray();
    }

    private static bool IsLocationName(XName name) =>
        name.LocalName.StartsWith("GPS", StringComparison.OrdinalIgnoreCase) ||
        (XmpLocationNamespaces.Contains(name.NamespaceName) &&
         XmpLocationLocalNames.Contains(name.LocalName));

    // The library has no names for the newest GPS tags. No other tag it reads has a number that low.
    private static bool ShouldRemoveTag(ExifTag tag, MetadataStripCategory categories) =>
        ShouldRemoveTag(tag.ToString(), categories) ||
        (categories.HasFlag(MetadataStripCategory.Gps) && (ushort)tag <= LastGpsTag);

    private static bool ShouldRemoveTag(string tagName, MetadataStripCategory categories)
    {
        if (categories.HasFlag(MetadataStripCategory.Gps) &&
            tagName.StartsWith("Gps", StringComparison.OrdinalIgnoreCase))
            return true;

        if (categories.HasFlag(MetadataStripCategory.DeviceInfo) &&
            DeviceInfoTags.Contains(tagName))
            return true;

        if (categories.HasFlag(MetadataStripCategory.Timestamps) &&
            TimestampTags.Contains(tagName))
            return true;

        if (categories.HasFlag(MetadataStripCategory.Software) &&
            SoftwareTags.Contains(tagName))
            return true;

        return false;
    }

    /// <summary>
    /// Returns the human-readable label for a metadata strip category.
    /// </summary>
    public static string CategoryLabel(MetadataStripCategory category) => category switch
    {
        MetadataStripCategory.Gps => Strings.MetadataEditGpsLocation,
        MetadataStripCategory.DeviceInfo => Strings.Get("MainUiDeviceInfoMakeModelSerial"),
        MetadataStripCategory.Timestamps => Strings.Get("MainUiTimestamps"),
        MetadataStripCategory.Software => Strings.Get("MainUiSoftwareAndComments"),
        MetadataStripCategory.All => Strings.Get("MainUiAllMetadata"),
        _ => category.ToString()
    };
}
