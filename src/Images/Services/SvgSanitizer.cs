using System.Buffers;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Rebuilds an SVG without anything that makes the renderer open another file. ImageMagick follows
/// the reference in an &lt;image&gt; element to local paths and network shares, and a PDF or EPS
/// target would then run through Ghostscript, so an SVG could do that just by sitting in a folder.
/// Embedded PNG, JPEG, GIF, WebP and BMP pictures stay. ImageMagick only ever parses the document
/// written here, so the two XML parsers can't disagree about what a file says.
/// </summary>
internal static partial class SvgSanitizer
{
    private const long MaxDocumentCharacters = 256L * 1024 * 1024;
    private const long MaxEntityCharacters = 10L * 1024 * 1024;

    private static readonly SearchValues<char> Base64Characters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/= \t\r\n");

    static SvgSanitizer()
        => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // windows-1252 and similar declarations

    public static MemoryStream Sanitize(Stream source)
    {
        var output = new MemoryStream();
        try
        {
            using (var reader = CreateReader(source))
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                CloseOutput = false,
                NewLineHandling = NewLineHandling.Entitize
            }))
            {
                Copy(reader, writer);
            }

            output.Position = 0;
            return output;
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            output.Dispose();
            throw new MagickCorruptImageErrorException(Strings.Format(nameof(Strings.SvgParseFailedFormat), ex.Message));
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static XmlReader CreateReader(Stream source)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentCharacters,
            MaxCharactersFromEntities = MaxEntityCharacters
        };
        var context = new XmlParserContext(null, new LenientNamespaceManager(), null, XmlSpace.None);
        return XmlReader.Create(source, settings, context);
    }

    private static void Copy(XmlReader reader, XmlWriter writer)
    {
        var inStyle = false;
        reader.Read();
        while (!reader.EOF)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (IsNamed(reader, "image"))
                    {
                        if (FindEmbeddedPicture(reader) is { } picture)
                            WriteImage(reader, writer, picture);
                        reader.Skip();
                        continue;
                    }

                    inStyle = IsNamed(reader, "style") && !reader.IsEmptyElement;
                    WriteElement(reader, writer);
                    break;

                case XmlNodeType.EndElement:
                    inStyle = false;
                    writer.WriteFullEndElement();
                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                    writer.WriteString(inStyle ? RemoveNetworkPaths(reader.Value) : reader.Value);
                    break;

                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    writer.WriteWhitespace(reader.Value);
                    break;
            }

            reader.Read();
        }
    }

    private static void WriteElement(XmlReader reader, XmlWriter writer)
    {
        writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
        var isEmpty = reader.IsEmptyElement;
        WriteAttributes(reader, writer, keepInternalReferences: true);
        if (isEmpty)
            writer.WriteEndElement();
    }

    /// <summary>
    /// ImageMagick remembers the last href it saw anywhere and opens it when an &lt;image&gt; ends,
    /// and to Windows "#/../a.png" is a path to a.png. So a picture is written with one plain href
    /// that holds its data, and without children that could bring another.
    /// </summary>
    private static void WriteImage(XmlReader reader, XmlWriter writer, string picture)
    {
        writer.WriteStartElement(reader.Prefix, reader.LocalName, reader.NamespaceURI);
        WriteAttributes(reader, writer, keepInternalReferences: false);
        writer.WriteAttributeString("href", picture);
        writer.WriteEndElement();
    }

    private static void WriteAttributes(XmlReader reader, XmlWriter writer, bool keepInternalReferences)
    {
        while (reader.MoveToNextAttribute())
        {
            if (reader.Prefix == "xmlns" || (reader.Prefix.Length == 0 && reader.LocalName == "xmlns"))
            {
                writer.WriteAttributeString(reader.Prefix, reader.LocalName, null, reader.Value);
                continue;
            }

            if (IsNamed(reader, "href"))
            {
                if (keepInternalReferences && reader.Value.StartsWith('#'))
                    writer.WriteAttributeString(reader.Prefix, reader.LocalName, reader.NamespaceURI, reader.Value);
                continue;
            }

            writer.WriteAttributeString(
                reader.Prefix, reader.LocalName, reader.NamespaceURI, RemoveNetworkPaths(reader.Value));
        }

        reader.MoveToElement();
    }

    private static string? FindEmbeddedPicture(XmlReader reader)
    {
        string? picture = null;
        while (reader.MoveToNextAttribute())
        {
            if (IsNamed(reader, "href") && IsEmbeddedPicture(reader.Value))
                picture = reader.Value;
        }

        reader.MoveToElement();
        return picture;
    }

    // ImageMagick matches SVG names without regard to case.
    private static bool IsNamed(XmlReader reader, string name)
        => reader.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static bool IsEmbeddedPicture(string value)
    {
        var header = EmbeddedPictureHeader().Match(value);
        return header.Success && !value.AsSpan(header.Length).ContainsAnyExcept(Base64Characters);
    }

    /// <summary>
    /// No attribute besides href is known to open a file. This keeps it that way for network
    /// shares, where even checking whether a file exists contacts the server.
    /// </summary>
    private static string RemoveNetworkPaths(string value)
        => RepeatedSlashes().Replace(value, "/");

    [GeneratedRegex(@"\Adata:image/(?:png|jpe?g|gif|webp|bmp)(?:;[\w.=-]+)*;base64,", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedPictureHeader();

    [GeneratedRegex(@"(?<!https?:)[\\/]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedSlashes();

    /// <summary>
    /// Snippets copied out of web pages often use xlink:href without declaring the prefix.
    /// </summary>
    private sealed class LenientNamespaceManager() : XmlNamespaceManager(new NameTable())
    {
        public override string? LookupNamespace(string prefix)
            => base.LookupNamespace(prefix) ?? "urn:undeclared:" + prefix;
    }
}
