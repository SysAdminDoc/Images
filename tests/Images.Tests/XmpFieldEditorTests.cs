using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

public sealed class XmpFieldEditorTests
{
    private const string Open =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">";

    private const string Close = "</rdf:RDF></x:xmpmeta>";

    private static readonly XNamespace Rdf = MetadataFields.Rdf;

    [Fact]
    public void Read_FindsValuesWrittenAsAttributesOrElements()
    {
        // Lightroom puts simple values and the contact structure in attributes, digiKam uses elements.
        var document = XDocument.Parse(Open +
            "<rdf:Description rdf:about=\"\" xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\" xmlns:xmpRights=\"http://ns.adobe.com/xap/1.0/rights/\" " +
            "xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\" photoshop:Credit=\"Lima Photo\" xmpRights:Marked=\"true\">" +
            "<Iptc4xmpCore:CreatorContactInfo Iptc4xmpCore:CiEmailWork=\"ana@example.org\" Iptc4xmpCore:CiAdrCity=\"Portland\" />" +
            "</rdf:Description>" +
            "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">" +
            "<dc:creator><rdf:Seq><rdf:li>Ana Lima</rdf:li><rdf:li>Ben Ross</rdf:li></rdf:Seq></dc:creator>" +
            "<dc:rights><rdf:Alt><rdf:li xml:lang=\"de\">© Ana Lima, alle Rechte</rdf:li><rdf:li xml:lang=\"x-default\">© Ana Lima</rdf:li></rdf:Alt></dc:rights>" +
            "</rdf:Description>" + Close);

        Assert.Equal(
            new Dictionary<MetadataField, string>
            {
                [MetadataField.Credit] = "Lima Photo",
                [MetadataField.CopyrightStatus] = MetadataFields.Copyrighted,
                [MetadataField.ContactEmail] = "ana@example.org",
                [MetadataField.ContactCity] = "Portland",
                [MetadataField.Creator] = "Ana Lima; Ben Ross",
                [MetadataField.Copyright] = "© Ana Lima"
            },
            XmpFieldEditor.Read(document));
    }

    [Fact]
    public void Apply_ChangesTheDefaultLanguage_AndKeepsTheOthers()
    {
        var document = XDocument.Parse(Open +
            "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:Rating=\"4\">" +
            "<dc:rights><rdf:Alt><rdf:li xml:lang=\"x-default\">Old</rdf:li><rdf:li xml:lang=\"de\">Alt</rdf:li></rdf:Alt></dc:rights>" +
            "</rdf:Description>" + Close);

        Assert.True(XmpFieldEditor.Apply(document, new Dictionary<MetadataField, string> { [MetadataField.Copyright] = "New" }));

        var items = document.Descendants(Rdf + "li").ToList();
        Assert.Equal(["New", "Alt"], items.Select(item => item.Value));
        Assert.Equal("4", document.Descendants(Rdf + "Description").Attributes().Single(attribute => attribute.Name.LocalName == "Rating").Value);
        Assert.False(XmpFieldEditor.Apply(document, new Dictionary<MetadataField, string> { [MetadataField.Copyright] = "New" }));
    }

    [Fact]
    public void Apply_ContactWrittenAsAttributes_KeepsItsOtherDetails()
    {
        var document = XDocument.Parse(Open +
            "<rdf:Description rdf:about=\"\" xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\">" +
            "<Iptc4xmpCore:CreatorContactInfo Iptc4xmpCore:CiEmailWork=\"ana@example.org\" />" +
            "</rdf:Description>" + Close);

        XmpFieldEditor.Apply(document, new Dictionary<MetadataField, string> { [MetadataField.ContactCity] = "Portland" });

        var values = XmpFieldEditor.Read(XDocument.Parse(document.ToString()));
        Assert.Equal("ana@example.org", values[MetadataField.ContactEmail]);
        Assert.Equal("Portland", values[MetadataField.ContactCity]);
        Assert.Single(document.Descendants(MetadataFields.IptcCore + "CreatorContactInfo"));
    }

    [Fact]
    public void Apply_EveryFieldEmptied_LeavesNoEmptyContactStructure()
    {
        var document = XmpFieldEditor.CreatePacket(wrapped: false);
        XmpFieldEditor.Apply(document, MetadataWriteServiceTests.Everything);
        Assert.Equal(MetadataWriteServiceTests.Everything, XmpFieldEditor.Read(XDocument.Parse(document.ToString())));

        XmpFieldEditor.Apply(document, MetadataWriteServiceTests.Everything.ToDictionary(value => value.Key, _ => ""));

        Assert.Empty(XmpFieldEditor.Read(document));
        Assert.Empty(document.Descendants(Rdf + "Description").Elements());
    }
}
