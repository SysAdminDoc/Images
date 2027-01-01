using System.IO;
using System.Xml;
using System.Xml.Linq;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Loads user-controlled XML/XMP with explicit resource and entity-expansion limits. Sidecars are
/// discovered beside arbitrary images, so opening a folder must never parse an unbounded document.
/// </summary>
internal static class BoundedXmlReader
{
    internal const long MaxDocumentBytes = 16L * 1024 * 1024;
    private const long MaxDocumentCharacters = 16L * 1024 * 1024;

    /// <summary>Real XMP nests about 15 levels, and a pantry of ingredients a few dozen.</summary>
    internal const int MaxDepth = 128;

    internal static XDocument Load(string path, LoadOptions options = LoadOptions.None)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException(Strings.BoundedXmlPathRequired, nameof(path));

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Load(stream, options);
    }

    internal static XDocument Load(Stream stream, LoadOptions options = LoadOptions.None)
    {
        if (stream.Length > MaxDocumentBytes)
            throw new InvalidDataException(Strings.Format(nameof(Strings.BoundedXmlSizeLimitFormat), MaxDocumentBytes));

        // XElement.Value and friends walk children by recursion, and a stack overflow can't be
        // caught, so the nesting is measured before any tree exists. XMP is small, the second read
        // costs little.
        var start = stream.Position;
        using (var probe = XmlReader.Create(stream, CreateSettings()))
        {
            while (probe.Read())
            {
                if (probe.Depth > MaxDepth)
                    throw new XmlException(Strings.Format(nameof(Strings.BoundedXmlDepthLimitFormat), MaxDepth));
            }
        }

        stream.Position = start;
        using var reader = XmlReader.Create(stream, CreateSettings());
        return XDocument.Load(reader, options);
    }

    private static XmlReaderSettings CreateSettings() => new()
    {
        CloseInput = false,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxDocumentCharacters,
        MaxCharactersFromEntities = 1
    };
}
