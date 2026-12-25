using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Controls;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class C2paAiDisclosureTests
{
    // Shapes from the C2PA July 2026 guidance on synthetic content, sections 4.7 and 4.8.3.
    private const string Manifest = """
        {
          "active_manifest": "urn:c2pa:ai",
          "manifests": {
            "urn:c2pa:ai": {
              "claim_generator": "ExampleGenAI Studio",
              "assertions": [
                { "label": "c2pa.ai-disclosure", "data": {
                    "modelType": "c2pa.types.model.huggingface.transformers",
                    "modelName": "ExampleDiffusion v4",
                    "modelIdentifier": "https://example.org/models/examplediffusion-v4",
                    "contentProfile": { "humanOversightLevel": "prompt_guided" },
                    "scientificDomain": ["cs.AI", "cs.CV"] } },
                { "label": "c2pa.actions.v2", "data": { "actions": [
                    { "action": "c2pa.opened" },
                    { "action": "c2pa.edited", "changes": [ {
                        "region": [ { "type": "spatial", "shape": { "type": "rectangle", "unit": "pixel",
                          "origin": { "x": 320.0, "y": 85.0 }, "width": 415.0, "height": 390.0 } },
                          { "type": "temporal", "time": { "start": "0" } } ],
                        "name": "AI-Modified Region" } ] } ] } },
                { "label": "c2pa.ingredient.v3", "data": { "metadata": { "regionOfInterest": {
                    "region": [ { "type": "spatial", "shape": { "type": "polygon", "unit": "percent",
                      "vertices": [ { "x": 42.0, "y": 18.0 }, { "x": 67.0, "y": 15.0 }, { "x": 78.0, "y": 44.0 } ] } } ],
                    "name": "AI-Generated Vehicle" } } } }
              ]
            }
          }
        }
        """;

    [Fact]
    public void ParseManifestJson_ReadsTheAiDisclosureAndSpatialRegions_AndPlainManifestsHaveNeither()
    {
        var claim = Assert.Single(C2paManifestService.ParseManifestJson(Manifest).Claims);

        var disclosure = Assert.IsType<C2paAiDisclosure>(claim.AiDisclosure);
        Assert.Equal(
            ("c2pa.types.model.huggingface.transformers", "ExampleDiffusion v4", "https://example.org/models/examplediffusion-v4", "prompt_guided"),
            (disclosure.ModelType, disclosure.ModelName, disclosure.ModelIdentifier, disclosure.HumanOversightLevel));
        Assert.Equal(["cs.AI", "cs.CV"], disclosure.ScientificDomains);
        Assert.Equal(2, claim.Regions.Count);
        var rectangle = claim.Regions[0].Outline(1000, 500);
        AssertNear(new Point(0.32, 0.17), rectangle[0]);
        AssertNear(new Point(0.735, 0.95), rectangle[2]);
        Assert.Equal("AI-Generated Vehicle", claim.Regions[1].Name);
        AssertNear(new Point(0.78, 0.44), claim.Regions[1].Outline(1, 1)[2]);

        var plain = Assert.Single(C2paManifestService.ParseManifestJson("""
            { "active_manifest": "a", "manifests": { "a": { "assertions": [
              { "label": "c2pa.actions", "data": { "actions": [ { "action": "c2pa.created" } ] } } ] } } }
            """).Claims);
        Assert.Null(plain.AiDisclosure);
        Assert.Empty(plain.Regions);
    }

    [Fact]
    public void Overlay_PlacesAnOutlineThroughTheCanvasFit()
    {
        WindowThread.Run(() =>
        {
            var pixels = new byte[200 * 100 * 4];
            var canvas = new ZoomPanImage { Source = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Bgra32, null, pixels, 200 * 4) };
            var overlay = new C2paRegionOverlay
            {
                Target = canvas,
                Outlines = [new C2paRegionOutline("Changed", [new(0.25, 0.25), new(0.75, 0.25), new(0.75, 0.75), new(0.25, 0.75)])],
            };
            var grid = new Grid();
            grid.Children.Add(canvas);
            grid.Children.Add(overlay);
            var window = new Window { Width = 420, Height = 320, Content = grid };
            WindowThread.Arrange(window);

            var (name, points) = Assert.Single(overlay.PlacedOutlines());
            Assert.Equal("Changed", name);
            var (width, height) = (points[1].X - points[0].X, points[2].Y - points[1].Y);
            Assert.True(width > 0 && height > 0);
            Assert.Equal(2.0, width / height, 3);
            var center = new Point((points[0].X + points[2].X) / 2, (points[0].Y + points[2].Y) / 2);
            Assert.Equal(canvas.ActualWidth / 2, center.X, 1);
            Assert.Equal(canvas.ActualHeight / 2, center.Y, 1);
            window.Close();
        });
    }

    private static void AssertNear(Point expected, Point actual)
    {
        Assert.Equal(expected.X, actual.X, 9);
        Assert.Equal(expected.Y, actual.Y, 9);
    }
}
