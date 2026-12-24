using System.Globalization;
using System.IO;
using System.Xml.Linq;
using Images.Localization;

namespace Images.Services;

/// <summary>A sidecar that was changed or created for the file to keep. No backup means it didn't exist before.</summary>
public sealed record SidecarChange(string SidecarPath, string? BackupPath);

/// <summary>Gives the file to keep the rating and the keywords of a duplicate that is about to go.</summary>
internal static class SidecarInheritance
{
    private static readonly XNamespace NsRdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace NsXmp = "http://ns.adobe.com/xap/1.0/";

    /// <summary>
    /// Returns null when the kept file already has everything. Nothing is taken away from its sidecar,
    /// and the sidecar is copied before it changes.
    /// </summary>
    public static SidecarChange? Apply(string keepPath, DuplicateMetadata kept, DuplicateMetadata removed, Func<string?> getBackupFolder)
    {
        var betterRating = removed.Rating > (kept.Rating ?? 0) ? removed.Rating : null;
        var newKeywords = removed.Keywords
            .Select(list => (list.Key, Values: list.Value
                .Except(kept.Keywords.GetValueOrDefault(list.Key) ?? [], StringComparer.OrdinalIgnoreCase)
                .ToArray()))
            .Where(list => list.Values.Length > 0)
            .ToArray();
        if (betterRating is null && newKeywords.Length == 0)
            return null;

        var existing = DuplicateFileFactsReader.FindSidecars(keepPath).FirstOrDefault();
        var sidecarPath = existing ?? keepPath + ".xmp";
        var document = existing is null ? TagGraphService.CreateEmptySidecar() : BoundedXmlReader.Load(existing);
        var description = GetOrAddDescription(document);
        if (existing is null)
        {
            // Programs read the sidecar before the photo, so a new one also carries what the photo holds.
            betterRating ??= kept.Rating;
            foreach (var (property, values) in kept.Keywords)
                AddKeywords(description, property, values);
        }

        if (betterRating is { } rating)
        {
            XmpRating.RemoveAll(document);
            DeclarePrefix(description, "xmp", NsXmp);
            description.SetAttributeValue(NsXmp + "Rating", rating.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var (property, values) in newKeywords)
            AddKeywords(description, property, values);

        var backupPath = existing is null ? null : Backup(existing, getBackupFolder());
        SidecarWriter.SaveAtomically(document, sidecarPath);
        return new SidecarChange(sidecarPath, backupPath);
    }

    /// <summary>Puts the sidecar back when the duplicate turned out to stay.</summary>
    public static bool TryUndo(SidecarChange change)
    {
        try
        {
            if (change.BackupPath is null)
                File.Delete(change.SidecarPath);
            else
                File.Copy(change.BackupPath, change.SidecarPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Backup(string sidecarPath, string? folder)
    {
        if (folder is null)
            throw new IOException(Strings.DuplicateCleanupQuarantineUnavailable);

        var backupPath = Path.Combine(folder, $"before-{Guid.NewGuid():N}-{Path.GetFileName(sidecarPath)}");
        File.Copy(sidecarPath, backupPath);
        return backupPath;
    }

    private static XElement GetOrAddDescription(XDocument document)
    {
        var rdf = document.Descendants(NsRdf + "RDF").FirstOrDefault();
        if (rdf is null)
        {
            rdf = new XElement(NsRdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", NsRdf.NamespaceName));
            document.Root!.Add(rdf);
        }

        var description = rdf.Element(NsRdf + "Description");
        if (description is null)
        {
            description = new XElement(NsRdf + "Description");
            rdf.Add(description);
        }

        return description;
    }

    private static void AddKeywords(XElement description, XName property, IEnumerable<string> values)
    {
        var list = description.Parent!.Elements(NsRdf + "Description").Elements(property).FirstOrDefault();
        if (list is null)
        {
            DeclarePrefix(
                description,
                property == DuplicateFileFactsReader.FlatKeywords ? "dc" : property.LocalName == "TagsList" ? "digiKam" : "lr",
                property.Namespace);
            list = new XElement(property);
            description.Add(list);
        }

        var items = list.Element(NsRdf + "Bag") ?? list.Element(NsRdf + "Seq");
        if (items is null)
        {
            items = new XElement(NsRdf + (property.LocalName == "TagsList" ? "Seq" : "Bag"));
            list.Add(items);
        }

        var known = items.Elements(NsRdf + "li").Select(item => item.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (known.Add(value))
                items.Add(new XElement(NsRdf + "li", value));
        }
    }

    private static void DeclarePrefix(XElement element, string prefix, XNamespace name)
    {
        if (element.GetPrefixOfNamespace(name) is null && element.GetNamespaceOfPrefix(prefix) is null)
            element.Add(new XAttribute(XNamespace.Xmlns + prefix, name.NamespaceName));
    }
}
