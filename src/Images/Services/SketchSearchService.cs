using System.IO;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>A color painted on one square of a sketch.</summary>
public readonly record struct SketchColor(byte R, byte G, byte B);

/// <summary>A catalogued picture and how far its color layout sits from the sketch.</summary>
public sealed record SketchMatch(string Path, double Distance, double Similarity);

/// <summary>
/// Sketch search (V40-23). The catalog keeps a 4x4 grid of each picture's average colors; a sketch
/// of a few painted squares ranks pictures by their mean Lab distance over the painted squares.
/// A color one square over still counts, at a small penalty, since nobody paints exactly.
/// </summary>
public static class SketchSearchService
{
    public const int GridSize = 4;
    public const int CellCount = GridSize * GridSize;
    public const int GridBytes = CellCount * 3;

    private const double NeighbourPenalty = 12;
    private const double FarApart = 100;

    /// <summary>The picture's 4x4 grid of average sRGB colors, row by row, or null when it can't be read.</summary>
    public static byte[]? TryComputeGrid(string path)
        => ViewDecoder.ReadBatch([new BrowseFile(path, BrowseRead.Grid)])[0].Grid;

    // The host sends the 4 by 4 grid, never the decoded source.
    internal static byte[]? ComputeGrid(string path)
    {
        try
        {
            using var image = MagickSafeReader.Read(path, new MagickReadSettings { Width = 64, Height = 64 });
            image.AutoOrient();
            if (image.HasAlpha)
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }

            image.Scale(new MagickGeometry(GridSize, GridSize) { IgnoreAspectRatio = true });
            using var pixels = image.GetPixels();
            var bytes = pixels.ToByteArray(PixelMapping.RGB);
            return bytes is { Length: GridBytes } ? bytes : null;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <param name="sketch">One entry per square, row by row; null squares can hold anything.</param>
    public static IReadOnlyList<SketchMatch> Rank(
        IReadOnlyList<SketchColor?> sketch,
        IEnumerable<(string Path, byte[] Grid)> grids,
        int limit = 50)
    {
        ArgumentNullException.ThrowIfNull(sketch);
        if (sketch.Count != CellCount)
            throw new ArgumentException(Strings.Format(nameof(Strings.SketchSearchSquareCountFormat), CellCount), nameof(sketch));

        var painted = new List<(int Index, Lab Color)>();
        for (var i = 0; i < CellCount; i++)
        {
            if (sketch[i] is { } color)
                painted.Add((i, ToLab(color.R, color.G, color.B)));
        }

        if (painted.Count == 0)
            return [];

        var matches = new List<SketchMatch>();
        var cells = new Lab[CellCount];
        foreach (var (path, grid) in grids)
        {
            if (grid is not { Length: GridBytes })
                continue;

            for (var i = 0; i < CellCount; i++)
                cells[i] = ToLab(grid[i * 3], grid[(i * 3) + 1], grid[(i * 3) + 2]);

            var total = 0d;
            foreach (var (index, color) in painted)
            {
                var best = Distance(color, cells[index]);
                foreach (var neighbour in Neighbours(index))
                    best = Math.Min(best, Distance(color, cells[neighbour]) + NeighbourPenalty);
                total += best;
            }

            var mean = total / painted.Count;
            matches.Add(new SketchMatch(path, mean, Math.Max(0, 1 - (mean / FarApart))));
        }

        return matches
            .OrderBy(match => match.Distance)
            .ThenBy(match => match.Path, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 500))
            .ToList();
    }

    private static IEnumerable<int> Neighbours(int index)
    {
        var (row, column) = (index / GridSize, index % GridSize);
        if (row > 0) yield return index - GridSize;
        if (row < GridSize - 1) yield return index + GridSize;
        if (column > 0) yield return index - 1;
        if (column < GridSize - 1) yield return index + 1;
    }

    private readonly record struct Lab(double L, double A, double B);

    private static double Distance(Lab a, Lab b)
        => Math.Sqrt(((a.L - b.L) * (a.L - b.L)) + ((a.A - b.A) * (a.A - b.A)) + ((a.B - b.B) * (a.B - b.B)));

    // sRGB to CIE Lab under D65.
    private static Lab ToLab(byte red, byte green, byte blue)
    {
        var r = Linear(red);
        var g = Linear(green);
        var b = Linear(blue);
        var x = F(((0.4124564 * r) + (0.3575761 * g) + (0.1804375 * b)) / 0.95047);
        var y = F((0.2126729 * r) + (0.7151522 * g) + (0.0721750 * b));
        var z = F(((0.0193339 * r) + (0.1191920 * g) + (0.9503041 * b)) / 1.08883);
        return new Lab((116 * y) - 16, 500 * (x - y), 200 * (y - z));

        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        static double F(double t) => t > 216d / 24389 ? Math.Cbrt(t) : ((24389d / 27 * t) + 16) / 116;
    }
}
