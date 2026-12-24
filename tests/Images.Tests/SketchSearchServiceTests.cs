using System.IO;
using ImageMagick;
using ImageMagick.Drawing;
using Images.Services;

namespace Images.Tests;

public sealed class SketchSearchServiceTests
{
    private static readonly (byte R, byte G, byte B) Blue = (40, 90, 200), Green = (60, 150, 60), Red = (210, 40, 40),
        White = (245, 245, 245), Yellow = (240, 210, 50), Black = (20, 20, 20), Orange = (235, 130, 30),
        Gray = (128, 128, 128), Purple = (130, 70, 170), Sky = (135, 190, 235), Brown = (120, 80, 45);

    // Ten two-color pictures: a background and one block of squares in another color.
    private static readonly ((byte R, byte G, byte B) Back, (byte R, byte G, byte B) Fore, int[] Cells)[] Cases =
    [
        (Blue, Green, [8, 9, 10, 11, 12, 13, 14, 15]),
        (Red, White, [2, 3, 6, 7, 10, 11, 14, 15]),
        (Yellow, Black, [0, 1, 4, 5, 8, 9, 12, 13]),
        (White, Red, [5, 6, 9, 10]),
        (Black, Orange, [0, 1, 2, 3, 4, 5, 6, 7]),
        (Green, Blue, [0, 1, 4, 5]),
        (Gray, Purple, [10, 11, 14, 15]),
        (Orange, Blue, [5, 6, 9, 10]),
        (Purple, Yellow, [8, 9, 10, 11, 12, 13, 14, 15]),
        (Sky, Brown, [12, 13, 14, 15]),
    ];

    [Fact]
    public void Rank_PutsThePictureASketchDescribesFirst()
    {
        using var temp = TestDirectory.Create();
        var paths = Cases.Select((c, i) => Write(temp.Path, $"case{i}.png", c.Back, c.Fore, c.Cells)).ToArray();
        Write(temp.Path, "plain-gray.png", Gray, Gray, []);
        Write(temp.Path, "plain-white.png", White, White, []);
        var catalog = new CatalogService(Path.Combine(temp.Path, "catalog.db"));
        catalog.Rebuild([temp.Path]);
        var grids = catalog.GetColorGrids();
        Assert.Equal(12, grids.Count);

        for (var i = 0; i < Cases.Length; i++)
        {
            // Paint the block and two background corners, the way someone would sketch it.
            var (back, fore, cells) = Cases[i];
            var sketch = new SketchColor?[SketchSearchService.CellCount];
            foreach (var cell in cells)
                sketch[cell] = new SketchColor(fore.R, fore.G, fore.B);
            foreach (var corner in new[] { 0, 3, 12, 15 }.Where(corner => !cells.Contains(corner)).Take(2))
                sketch[corner] = new SketchColor(back.R, back.G, back.B);

            var ranked = SketchSearchService.Rank(sketch, grids, limit: 10);

            Assert.Equal(Path.GetFullPath(paths[i]), ranked[0].Path);
            Assert.True(ranked[0].Similarity > 0.95, $"case {i}: {ranked[0].Similarity}");
        }

        Assert.Empty(SketchSearchService.Rank(new SketchColor?[SketchSearchService.CellCount], grids));
    }

    private static string Write(string folder, string name, (byte R, byte G, byte B) back, (byte R, byte G, byte B) fore, int[] cells)
    {
        // 80 x 60, so each square of the 4 x 4 grid is 20 x 15 pixels.
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColor.FromRgb(back.R, back.G, back.B), 80, 60) { Format = MagickFormat.Png };
        if (cells.Length > 0)
        {
            var (top, bottom) = (cells.Min() / 4, cells.Max() / 4);
            var (left, right) = (cells.Min(cell => cell % 4), cells.Max(cell => cell % 4));
            new Drawables()
                .FillColor(MagickColor.FromRgb(fore.R, fore.G, fore.B))
                .Rectangle(left * 20, top * 15, ((right + 1) * 20) - 1, ((bottom + 1) * 15) - 1)
                .Draw(image);
        }

        image.Write(path);
        return path;
    }
}
