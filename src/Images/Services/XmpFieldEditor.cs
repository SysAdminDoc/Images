using System.Xml.Linq;

namespace Images.Services;

/// <summary>
/// Reads and writes the <see cref="MetadataField"/> values of an XMP packet or sidecar. Properties
/// may sit in any <c>rdf:Description</c>, as attributes or as elements, the way Lightroom and
/// digiKam each write them. Everything else in the packet is left as it is.
/// </summary>
internal static class XmpFieldEditor
{
    private static readonly XNamespace X = "adobe:ns:meta/";
    private static readonly XNamespace Rdf = MetadataFields.Rdf;
    private static readonly XName ContactInfo = MetadataFields.IptcCore + "CreatorContactInfo";

    // Keyword trees: Lightroom separates levels with '|', digiKam with '/'.
    private static readonly (XName Name, char Separator)[] KeywordTrees =
    [
        ((XNamespace)"http://ns.adobe.com/lightroom/1.0/" + "hierarchicalSubject", '|'),
        ((XNamespace)"http://www.digikam.org/ns/1.0/" + "TagsList", '/')
    ];

    // The location is these properties together; the first is the field's own name.
    private static readonly XName[] LocationNames =
    [
        MetadataFields.Exif + "GPSLatitude",
        MetadataFields.Exif + "GPSLongitude",
        MetadataFields.Exif + "GPSAltitude",
        MetadataFields.Exif + "GPSAltitudeRef",
        MetadataFields.Exif + "GPSVersionID"
    ];

    private static readonly Dictionary<string, string> Prefixes = new(StringComparer.Ordinal)
    {
        [MetadataFields.Dc.NamespaceName] = "dc",
        [MetadataFields.XmpRights.NamespaceName] = "xmpRights",
        [MetadataFields.Photoshop.NamespaceName] = "photoshop",
        [MetadataFields.IptcCore.NamespaceName] = "Iptc4xmpCore",
        [MetadataFields.Exif.NamespaceName] = "exif"
    };

    /// <summary>An empty packet. One inside a JPEG is <paramref name="wrapped"/> in the xpacket markers; a sidecar isn't.</summary>
    internal static XDocument CreatePacket(bool wrapped)
    {
        var root = new XElement(
            X + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", X.NamespaceName),
            new XElement(
                Rdf + "RDF",
                new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName),
                new XElement(Rdf + "Description", new XAttribute(Rdf + "about", ""))));
        return wrapped
            ? new XDocument(
                new XProcessingInstruction("xpacket", "begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\""),
                root,
                new XProcessingInstruction("xpacket", "end=\"w\""))
            : new XDocument(root);
    }

    /// <summary>The fields that have a value.</summary>
    internal static Dictionary<MetadataField, string> Read(XDocument document)
    {
        var values = new Dictionary<MetadataField, string>();
        var descriptions = Descriptions(document).ToList();
        foreach (var info in MetadataFields.All)
        {
            var value = MetadataFields.Normalize(info.Field, ReadRaw(descriptions, info));
            if (value.Length > 0)
                values[info.Field] = value;
        }

        return values;
    }

    /// <summary>
    /// Sets each field to its value, or removes it when the value is empty. Returns false when the
    /// packet already said all of that.
    /// </summary>
    internal static bool Apply(XDocument document, IReadOnlyDictionary<MetadataField, string> changes)
    {
        var current = Read(document);
        var changed = false;
        foreach (var (field, raw) in changes)
        {
            var value = MetadataFields.Normalize(field, raw);
            if (current.GetValueOrDefault(field, "") == value)
                continue;

            var info = MetadataFields.Info(field);
            changed = true;
            if (info.Kind == XmpValueKind.Location)
            {
                SetLocation(document, value);
                continue;
            }

            if (field == MetadataField.Keywords)
                ForgetKeywords(document, MetadataFields.SplitList(info, current.GetValueOrDefault(field, "")).Except(MetadataFields.SplitList(info, value), StringComparer.OrdinalIgnoreCase).ToList());
            if (info.Kind == XmpValueKind.LanguageAlternative && value.Length > 0 && TrySetAlternative(document, info, value))
                continue;

            var home = Remove(document, info);
            if (info.Copy is { } copy)
                home = Remove(document, info with { XmpName = copy }) ?? home;
            if (value.Length > 0)
            {
                Add(home ?? FirstDescription(document), info, value);
                if (info.Copy is { } second)
                    Add(home ?? FirstDescription(document), info with { XmpName = second }, value);
            }
        }

        if (changed)
            RemoveEmptyContactInfo(document);
        return changed;
    }

    // Where XMP keeps the date a picture was digitized: xmp:CreateDate, and the older EXIF copy.
    private static readonly XName[] DigitizedDates =
    [
        (XNamespace)"http://ns.adobe.com/xap/1.0/" + "CreateDate",
        MetadataFields.Exif + "DateTimeDigitized"
    ];

    /// <summary>
    /// V140-189: moves the digitized dates the packet already has by <paramref name="shift"/>, so they
    /// stay in step with a shifted capture date. Returns false when there was nothing to move.
    /// </summary>
    internal static bool ShiftDigitizedDates(XDocument document, TimeSpan shift)
    {
        if (shift == TimeSpan.Zero)
            return false;

        static string? Moved(string text, TimeSpan shift)
            => CaptureDateText.TryParse(text, out var date) && CaptureTimeShift.TryAdd(date.Local, shift, out var moved)
                ? (date with { Local = moved }).ToXmp()
                : null;

        var changed = false;
        foreach (var description in Descriptions(document))
        {
            foreach (var name in DigitizedDates)
            {
                if (description.Attribute(name) is { } attribute && Moved(attribute.Value, shift) is { } text)
                {
                    attribute.Value = text;
                    changed = true;
                }

                foreach (var element in description.Elements(name).Where(element => !element.HasElements))
                {
                    if (Moved(element.Value, shift) is { } value)
                    {
                        element.Value = value;
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    private static IEnumerable<XElement> Descriptions(XDocument document)
        => document.Descendants(Rdf + "RDF").Elements(Rdf + "Description");

    private static XElement FirstDescription(XDocument document)
    {
        if (Descriptions(document).FirstOrDefault() is { } existing)
            return existing;

        var rdf = document.Descendants(Rdf + "RDF").FirstOrDefault();
        if (rdf is null)
        {
            rdf = new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf.NamespaceName));
            if (document.Root is null)
                document.Add(new XElement(X + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", X.NamespaceName), rdf));
            else
                document.Root.Add(rdf);
        }

        var description = new XElement(Rdf + "Description", new XAttribute(Rdf + "about", ""));
        rdf.Add(description);
        return description;
    }

    private static string? ReadRaw(IReadOnlyList<XElement> descriptions, MetadataFieldInfo info)
    {
        if (info.Kind == XmpValueKind.Location)
        {
            string? Part(XName name) => ReadRaw(descriptions, new MetadataFieldInfo(info.Field, name, XmpValueKind.Text));
            return GpsText.TryFromXmp(Part(LocationNames[0]), Part(LocationNames[1]), Part(LocationNames[2]), Part(LocationNames[3]), out var position)
                ? position.ToText()
                : null;
        }

        if (info.Copy is { } copy)
        {
            var first = ReadRaw(descriptions, info with { Copy = null });
            return string.IsNullOrWhiteSpace(first) ? ReadRaw(descriptions, info with { XmpName = copy, Copy = null }) : first;
        }

        if (info.Kind == XmpValueKind.ContactInfo)
        {
            return descriptions.Elements(ContactInfo)
                .SelectMany(contact => contact.Attributes(info.XmpName).Select(attribute => attribute.Value)
                    .Concat(contact.DescendantsAndSelf().Elements(info.XmpName).Select(element => element.Value))
                    .Concat(contact.Elements(Rdf + "Description").Attributes(info.XmpName).Select(attribute => attribute.Value)))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        }

        var attribute = descriptions.Attributes(info.XmpName).FirstOrDefault();
        if (attribute is not null)
            return attribute.Value;

        var property = descriptions.Elements(info.XmpName).FirstOrDefault();
        if (property is null)
            return null;

        var items = property.Elements().Where(container => container.Name.Namespace == Rdf).Elements(Rdf + "li").ToList();
        return info.Kind switch
        {
            _ when items.Count == 0 => property.Value,
            XmpValueKind.LanguageAlternative => (DefaultItem(items) ?? items[0]).Value,
            _ => MetadataFields.JoinList(info, items.Select(item => item.Value))
        };
    }

    private static XElement? DefaultItem(IEnumerable<XElement> items)
        => items.FirstOrDefault(item => string.Equals(item.Attribute(XNamespace.Xml + "lang")?.Value, "x-default", StringComparison.OrdinalIgnoreCase));

    /// <summary>Changes the default language of a list that has others too, and keeps the others.</summary>
    private static bool TrySetAlternative(XDocument document, MetadataFieldInfo info, string value)
    {
        var items = Descriptions(document).Elements(info.XmpName).Elements(Rdf + "Alt").Elements(Rdf + "li").ToList();
        if (items.Count == 0)
            return false;

        (DefaultItem(items) ?? items[0]).Value = value;
        Descriptions(document).Attributes(info.XmpName).Remove();
        return true;
    }

    /// <summary>Removes the property wherever it is, and returns the description that held it.</summary>
    private static XElement? Remove(XDocument document, MetadataFieldInfo info)
    {
        XElement? home = null;
        foreach (var description in Descriptions(document).ToList())
        {
            if (info.Kind == XmpValueKind.ContactInfo)
            {
                foreach (var contact in description.Elements(ContactInfo).ToList())
                {
                    home ??= description;
                    contact.Attributes(info.XmpName).Remove();
                    contact.DescendantsAndSelf().Elements(info.XmpName).ToList().Remove();
                    contact.Elements(Rdf + "Description").Attributes(info.XmpName).Remove();
                }

                continue;
            }

            if (description.Attribute(info.XmpName) is { } attribute)
            {
                home ??= description;
                attribute.Remove();
            }

            foreach (var element in description.Elements(info.XmpName).ToList())
            {
                home ??= description;
                element.Remove();
            }
        }

        return home;
    }

    private static void Add(XElement description, MetadataFieldInfo info, string value)
    {
        DeclarePrefix(description, info.XmpName.Namespace);
        switch (info.Kind)
        {
            case XmpValueKind.LanguageAlternative:
                description.Add(new XElement(info.XmpName,
                    new XElement(Rdf + "Alt",
                        new XElement(Rdf + "li", new XAttribute(XNamespace.Xml + "lang", "x-default"), value))));
                break;
            case XmpValueKind.OrderedList or XmpValueKind.UnorderedList:
                description.Add(new XElement(info.XmpName,
                    new XElement(Rdf + (info.Kind == XmpValueKind.OrderedList ? "Seq" : "Bag"), MetadataFields.SplitList(info, value).Select(item => new XElement(Rdf + "li", item)))));
                break;
            case XmpValueKind.ContactInfo:
                ContactTarget(description).Add(new XElement(info.XmpName, value));
                break;
            default:
                description.Add(new XElement(info.XmpName, value));
                break;
        }
    }

    /// <summary>
    /// The element that takes the contact details as children. A structure written with attributes
    /// gets them as children first, since one element can't use both forms.
    /// </summary>
    private static XElement ContactTarget(XElement description)
    {
        var contact = description.Element(ContactInfo);
        if (contact is null)
        {
            contact = new XElement(ContactInfo, new XAttribute(Rdf + "parseType", "Resource"));
            description.Add(contact);
            return contact;
        }

        if (contact.Element(Rdf + "Description") is { } nested)
            return nested;

        foreach (var attribute in contact.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.Namespace != Rdf).ToList())
        {
            attribute.Remove();
            contact.Add(new XElement(attribute.Name, attribute.Value));
        }

        if (contact.Attribute(Rdf + "parseType") is null)
            contact.Add(new XAttribute(Rdf + "parseType", "Resource"));
        return contact;
    }

    /// <summary>Replaces the position, written the way EXIF properties are kept in XMP, or removes it when <paramref name="value"/> is empty.</summary>
    private static void SetLocation(XDocument document, string value)
    {
        XElement? home = null;
        foreach (var name in LocationNames)
            home = Remove(document, new MetadataFieldInfo(MetadataField.Location, name, XmpValueKind.Text)) ?? home;

        if (!GpsText.TryParse(value, out var position))
            return;

        var description = home ?? FirstDescription(document);
        DeclarePrefix(description, MetadataFields.Exif);
        description.Add(new XElement(LocationNames[4], "2.3.0.0"));
        description.Add(new XElement(LocationNames[0], position.XmpLatitude));
        description.Add(new XElement(LocationNames[1], position.XmpLongitude));
        if (position.XmpAltitude is { } height)
        {
            description.Add(new XElement(LocationNames[3], height.Reference));
            description.Add(new XElement(LocationNames[2], height.Altitude));
        }
    }

    /// <summary>
    /// Takes removed keywords out of the keyword trees too, or Lightroom and digiKam would put
    /// them back from there.
    /// </summary>
    private static void ForgetKeywords(XDocument document, IReadOnlyCollection<string> removed)
    {
        if (removed.Count == 0)
            return;

        foreach (var (name, separator) in KeywordTrees)
        {
            foreach (var property in Descriptions(document).Elements(name).ToList())
            {
                property.Descendants(Rdf + "li")
                    .Where(item => removed.Contains(item.Value.Split(separator)[^1].Trim(), StringComparer.OrdinalIgnoreCase))
                    .Remove();
                if (!property.Descendants(Rdf + "li").Any())
                    property.Remove();
            }
        }
    }

    private static void RemoveEmptyContactInfo(XDocument document)
    {
        foreach (var contact in Descriptions(document).Elements(ContactInfo).ToList())
        {
            var hasValue = contact.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.Namespace != Rdf) ||
                           contact.Descendants().Any(element => !element.HasElements && !string.IsNullOrWhiteSpace(element.Value)) ||
                           contact.Elements(Rdf + "Description").Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name.Namespace != Rdf);
            if (!hasValue)
                contact.Remove();
        }
    }

    private static void DeclarePrefix(XElement element, XNamespace name)
    {
        if (element.GetPrefixOfNamespace(name) is not null || !Prefixes.TryGetValue(name.NamespaceName, out var prefix))
            return;

        if (element.GetNamespaceOfPrefix(prefix) is null)
            element.Add(new XAttribute(XNamespace.Xmlns + prefix, name.NamespaceName));
    }
}
