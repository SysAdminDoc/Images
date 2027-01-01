using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;

namespace Images.Services;

/// <summary>The directory describes bytes after the primary JPEG, in file order.</summary>
internal static class JpegContainerXmp
{
    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Camera = "http://ns.google.com/photos/1.0/camera/";
    private static readonly XNamespace Container = "http://ns.google.com/photos/1.0/container/";
    private static readonly XNamespace Item = "http://ns.google.com/photos/1.0/container/item/";

    internal readonly record struct Directory(bool GainMap, bool Motion, int VideoLength, int Padding);

    internal static bool HasFields(byte[] packet)
        => packet.AsSpan().IndexOf("ns.google.com/photos/1.0/container/"u8) >= 0 ||
           packet.AsSpan().IndexOf("ns.google.com/photos/1.0/camera/"u8) >= 0 ||
           JpegMetadataSegments.DescribesGainMap(packet);

    // The video is the last item. MicroVideoOffset and a camera flag alone are not locators.
    internal static Directory Read(byte[] packet)
    {
        var doc = Load(packet);
        if (doc is null)
            return default;

        var items = doc.Descendants(Container + "Directory").Descendants(Container + "Item").ToList();
        var gainMap = items.Any(item => Field(item, "Semantic") == "GainMap");
        var motion = items.Any(IsVideo);
        if (!motion || items.Count < 2 || Field(items[0], "Semantic") != "Primary" ||
            items.Take(items.Count - 1).Any(IsVideo) ||
            Field(items[^1], "Semantic") != "MotionPhoto" || Field(items[^1], "Mime") != "video/mp4" ||
            !int.TryParse(Field(items[^1], "Length"), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            !int.TryParse(Field(items[0], "Padding") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var padding))
            return new(gainMap, motion, 0, 0);

        return new(gainMap, true, length, padding);
    }

    private static bool IsVideo(XElement item) => Field(item, "Semantic") == "MotionPhoto" ||
        Field(item, "Mime")?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

    private static string? Field(XElement item, string name)
        => (string?)item.Attribute(Item + name) ?? (string?)item.Element(Item + name);

    private static XDocument? Load(byte[] packet)
    {
        try
        {
            using var stream = new MemoryStream(packet, 0, packet.AsSpan().TrimEnd((byte)0).Length);
            return BoundedXmlReader.Load(stream);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            return null;
        }
    }

    internal static byte[]? Update(byte[]? packet, long? gainMapLength, int videoLength)
    {
        if (packet is null || !HasFields(packet))
            return packet;
        var doc = Load(packet);
        if (doc is null)
            return null;

        var changed = false;
        doc.Changed += (_, _) => changed = true;
        var flag = Camera + "MotionPhoto";
        var flagValue = videoLength == 0 ? "0" : "1";
        var hasFlag = doc.Descendants().Attributes(flag).Any() || doc.Descendants(flag).Any();
        foreach (var item in doc.Descendants(Container + "Item").ToList())
        {
            var semantic = Field(item, "Semantic");
            if (IsVideo(item) && !hasFlag)
            {
                item.Ancestors(Rdf + "Description").LastOrDefault()?.SetAttributeValue(flag, flagValue);
                hasFlag = true;
            }
            // Only these are written after the picture. Any other item would point at bytes that aren't there.
            var kept = IsVideo(item) ? videoLength > 0
                : semantic == "GainMap" ? gainMapLength is not null
                : semantic == "Primary";
            if (!kept)
            {
                (item.Ancestors().TakeWhile(parent => parent.Name != Container + "Directory")
                    .FirstOrDefault(parent => parent.Name == Rdf + "li") ?? item).Remove();
                continue;
            }

            // The writer packs items back to back. The primary's length is implicit.
            if (Field(item, "Padding") is not null)
                Set(item, "Padding", 0);
            if (semantic == "Primary" && Field(item, "Length") is not null)
                Set(item, "Length", 0);
            else if (semantic == "GainMap" && gainMapLength is { } size)
                Set(item, "Length", size);
            else if (IsVideo(item))
                Set(item, "Length", videoLength);
        }

        bool Remove(XName name) =>
            name.Namespace == Camera && (name.LocalName.StartsWith("MicroVideo", StringComparison.Ordinal) ||
                videoLength == 0 && name.LocalName is "MotionPhotoPresentationTimestampUs" or "MotionPhotoVersion") ||
            gainMapLength is null && IsGainMap(name.NamespaceName);

        foreach (var attribute in doc.Descendants().Attributes().ToList())
        {
            if (Remove(attribute.Name) || gainMapLength is null && attribute.IsNamespaceDeclaration && IsGainMap(attribute.Value))
                attribute.Remove();
            else if (attribute.Name == flag)
                SetValue(attribute, flagValue);
        }
        foreach (var element in doc.Descendants().ToList())
        {
            if (Remove(element.Name))
                element.Remove();
            else if (element.Name == flag)
                SetValue(element, flagValue);
        }

        return changed ? MetadataEditService.SerializeXmp(doc) : packet;
    }

    private static bool IsGainMap(string ns) => ns.StartsWith("http://ns.adobe.com/hdr-gain-map/", StringComparison.Ordinal) ||
        ns.StartsWith("http://ns.apple.com/HDRGainMap/", StringComparison.Ordinal);

    private static void Set(XElement item, string name, long value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (item.Attribute(Item + name) is { } attribute)
            SetValue(attribute, text);
        else if (item.Element(Item + name) is { } element)
            SetValue(element, text);
        else
            item.SetAttributeValue(Item + name, text);
    }

    private static void SetValue(XObject field, string text)
    {
        if (field is XAttribute attribute && attribute.Value != text)
            attribute.Value = text;
        else if (field is XElement element && element.Value != text)
            element.Value = text;
    }
}
