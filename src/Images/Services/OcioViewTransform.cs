using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Images.Services;

/// <summary>
/// The OpenColorIO view for scene-linear pictures (EXR, HDR, PFM). scripts/Prepare-OcioLuts.ps1
/// bakes it with the pinned ociobakelut.exe from a pinned built-in OCIO config into a 3D LUT whose
/// input is ACEScct. ACEScct is a log encoding, so one cube covers scene values from about 1/10000
/// of diffuse white up to 222 times it. The app moves its linear pixels into ACEScg with the matrix
/// the same config gives for the picture's space, encodes them as ACEScct, and looks them up; the
/// result is already encoded for the display. The manifest carries one matrix per scene space the
/// config knows (ACES2065-1, ACEScg, Rec.709, P3-D65, Rec.2020, AdobeRGB), each with the primaries
/// that identify it; any other primaries an EXR declares get a matrix worked out here.
/// </summary>
public sealed class OcioViewTransform
{
    public const string BundleFolder = @"Codecs\Ocio";
    public const string ManifestFileName = "ocio-view.json";
    public const string SrgbDisplay = "sRGB - Display";
    public const string DisplayP3Display = "Display P3 - Display";
    private const int MaxCubeSize = 129;

    private readonly float[] _table;
    private readonly float[] _sceneToAcesCg;
    private readonly IReadOnlyList<SceneSpace> _spaces;

    /// <summary>A scene space from the config: its name, the primaries that identify it, its matrix to ACEScg.</summary>
    internal sealed record SceneSpace(string Name, float[] Chromaticities, float[] ToAcesCg);

    private OcioViewTransform(int size, float[] table, float[] sceneToAcesCg, string view, IReadOnlyList<SceneSpace> spaces, string display)
    {
        Size = size;
        _table = table;
        _sceneToAcesCg = sceneToAcesCg;
        View = view;
        _spaces = spaces;
        Display = display;
    }

    /// <summary>The OCIO display the cube was baked for, such as "sRGB - Display".</summary>
    public string Display { get; }

    /// <summary>True when the cube's output is encoded for a Display P3 screen rather than sRGB.</summary>
    public bool OutputIsDisplayP3 => string.Equals(Display, DisplayP3Display, StringComparison.Ordinal);

    /// <summary>Points along each edge of the cube.</summary>
    public int Size { get; }

    /// <summary>The OCIO view the cube was baked for, as the status bar names it.</summary>
    public string View { get; }

    /// <summary>
    /// Reads the staged view from <paramref name="folder"/>, or returns null when nothing is staged.
    /// With <paramref name="display"/> given, reads the view baked for that OCIO display, or returns
    /// null when the bundle has none. A manifest whose cube is missing, altered or malformed throws,
    /// so a damaged bundle is reported rather than drawn wrongly.
    /// </summary>
    public static OcioViewTransform? TryLoad(string folder, string? display = null)
    {
        var manifestPath = Path.Combine(folder, ManifestFileName);
        if (!File.Exists(manifestPath))
            return null;

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        var inputSpace = root.GetProperty("inputSpace").GetString();
        if (!string.Equals(inputSpace, "ACEScct", StringComparison.Ordinal))
            throw new InvalidDataException($"The OCIO view LUT expects '{inputSpace}' input; only ACEScct is supported.");

        var matrix = ReadNumbers(root.GetProperty("sceneToInputMatrix"), 9, "The OCIO view manifest needs a 3 x 3 scene-to-ACEScg matrix.");
        var spaces = new List<SceneSpace>();
        // Older manifests carry only the Rec.709 matrix; their EXRs in other spaces get a worked-out one.
        if (root.TryGetProperty("sceneSpaces", out var listed))
        {
            foreach (var space in listed.EnumerateArray())
            {
                var name = space.GetProperty("space").GetString() ?? "";
                spaces.Add(new SceneSpace(
                    name,
                    ReadNumbers(space.GetProperty("chromaticities"), SceneChromaticities.Count, $"The OCIO view manifest's '{name}' needs eight chromaticities."),
                    ReadNumbers(space.GetProperty("toInputMatrix"), 9, $"The OCIO view manifest's '{name}' needs a 3 x 3 matrix to ACEScg.")));
            }
        }

        // The top level describes the first view; "views" lists every view baked, that one included.
        var entry = root;
        if (display is not null)
        {
            if (!root.TryGetProperty("views", out var views))
                return null;
            var match = views.EnumerateArray().Where(view => view.GetProperty("display").GetString() == display).ToArray();
            if (match.Length == 0)
                return null;
            entry = match[0];
        }

        var lutName = entry.GetProperty("lut").GetString() ?? "";
        if (lutName.Length == 0 || Path.GetFileName(lutName) != lutName)
            throw new InvalidDataException("The OCIO view manifest names no LUT file beside it.");

        var lutPath = Path.Combine(folder, lutName);
        var bytes = File.ReadAllBytes(lutPath);
        var expected = entry.GetProperty("lutSha256").GetString() ?? "";
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The OCIO view LUT does not match its pinned SHA-256 (got {actual}).");

        using var reader = new StreamReader(new MemoryStream(bytes));
        var (size, table) = ParseCube(reader);
        var viewName = entry.GetProperty("view").GetString() ?? "OCIO view";
        var displayName = entry.TryGetProperty("display", out var named) ? named.GetString() ?? SrgbDisplay : SrgbDisplay;
        return new OcioViewTransform(size, table, matrix, viewName, spaces, displayName);
    }

    /// <summary>A view built from a cube in memory, for tests and tools.</summary>
    internal static OcioViewTransform FromCube(TextReader cube, float[] sceneToAcesCg, string view, IReadOnlyList<SceneSpace>? spaces = null, string display = SrgbDisplay)
    {
        var (size, table) = ParseCube(cube);
        return new OcioViewTransform(size, table, (float[])sceneToAcesCg.Clone(), view, spaces ?? [], display);
    }

    /// <summary>
    /// The matrix from a picture with these primaries to ACEScg: the config's own for a space the
    /// manifest lists, else one worked out with Bradford adaptation, else the Rec.709 matrix for a
    /// picture that declares none or numbers that describe no RGB space.
    /// </summary>
    internal float[] MatrixFor(IReadOnlyList<float>? chromaticities)
    {
        if (chromaticities is null || SceneChromaticities.Same(chromaticities, SceneChromaticities.Rec709))
            return _sceneToAcesCg;
        foreach (var space in _spaces)
        {
            if (SceneChromaticities.Same(chromaticities, space.Chromaticities))
                return space.ToAcesCg;
        }
        return SceneChromaticities.Conversion(chromaticities, SceneChromaticities.AcesCg) ?? _sceneToAcesCg;
    }

    private static float[] ReadNumbers(JsonElement array, int count, string error)
    {
        var values = array.EnumerateArray().Select(value => value.GetSingle()).ToArray();
        if (values.Length != count || values.Any(value => !float.IsFinite(value)))
            throw new InvalidDataException(error);
        return values;
    }

    /// <summary>
    /// Reads a 3D .cube (IRIDAS or Resolve): LUT_3D_SIZE, an optional 0-1 domain, then one
    /// "r g b" line per entry with red changing fastest. A 1D shaper section is refused.
    /// </summary>
    internal static (int Size, float[] Table) ParseCube(TextReader reader)
    {
        var size = 0;
        float[]? table = null;
        var count = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] == '#')
                continue;

            var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0])
            {
                case "TITLE":
                    continue;
                case "LUT_3D_SIZE":
                    if (size != 0 || parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
                        size < 2 || size > MaxCubeSize)
                        throw new InvalidDataException("The cube's LUT_3D_SIZE is missing or out of range.");
                    table = new float[size * size * size * 3];
                    continue;
                case "LUT_1D_SIZE":
                case "LUT_1D_INPUT_RANGE":
                    throw new InvalidDataException("The cube has a 1D shaper; bake it without --shaperspace.");
                case "DOMAIN_MIN" or "DOMAIN_MAX" or "LUT_3D_INPUT_RANGE":
                    RequireUnitDomain(parts);
                    continue;
            }

            if (table is null || parts.Length != 3)
                throw new InvalidDataException($"Unexpected line in the cube: '{text}'.");
            if (count == table.Length)
                throw new InvalidDataException("The cube has more entries than LUT_3D_SIZE allows.");
            for (var channel = 0; channel < 3; channel++)
            {
                if (!float.TryParse(parts[channel], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value))
                    throw new InvalidDataException($"The cube has an entry that is not a number: '{text}'.");
                table[count++] = value;
            }
        }

        if (table is null || count != table.Length)
            throw new InvalidDataException($"The cube has {count / 3} entries; LUT_3D_SIZE {size} needs {size * size * size}.");
        return (size, table);
    }

    /// <summary>ACEScct, the ACES log encoding (S-2016-001), of one linear ACEScg value.</summary>
    internal static float ToAcesCct(float linear)
        => linear <= 0.0078125f
            ? 10.5402377416545f * linear + 0.0729055341958355f
            : (MathF.Log2(linear) + 9.72f) / 17.52f;

    /// <summary>Maps one linear Rec.709 pixel to display-encoded sRGB through the view.</summary>
    public void Map(ref float red, ref float green, ref float blue) => Map(ref red, ref green, ref blue, _sceneToAcesCg);

    /// <summary>Maps one linear pixel through the view, entering ACEScg with <paramref name="sceneToAcesCg"/>.</summary>
    internal void Map(ref float red, ref float green, ref float blue, float[] sceneToAcesCg)
    {
        var m = sceneToAcesCg;
        var r = ToAcesCct(m[0] * red + m[1] * green + m[2] * blue);
        var g = ToAcesCct(m[3] * red + m[4] * green + m[5] * blue);
        var b = ToAcesCct(m[6] * red + m[7] * green + m[8] * blue);
        Lookup(r, g, b, out red, out green, out blue);
    }

    /// <summary>Tetrahedral lookup of an ACEScct triple, clamped to the cube.</summary>
    internal void Lookup(float r, float g, float b, out float outR, out float outG, out float outB)
    {
        var last = Size - 1;
        var fr = Position(r, last, out var r0);
        var fg = Position(g, last, out var g0);
        var fb = Position(b, last, out var b0);

        var c000 = Index(r0, g0, b0);
        var c111 = Index(r0 + 1, g0 + 1, b0 + 1);
        int c1, c2;
        float w0, w1, w2, w3;
        if (fr > fg)
        {
            if (fg > fb) { c1 = Index(r0 + 1, g0, b0); c2 = Index(r0 + 1, g0 + 1, b0); w0 = 1 - fr; w1 = fr - fg; w2 = fg - fb; w3 = fb; }
            else if (fr > fb) { c1 = Index(r0 + 1, g0, b0); c2 = Index(r0 + 1, g0, b0 + 1); w0 = 1 - fr; w1 = fr - fb; w2 = fb - fg; w3 = fg; }
            else { c1 = Index(r0, g0, b0 + 1); c2 = Index(r0 + 1, g0, b0 + 1); w0 = 1 - fb; w1 = fb - fr; w2 = fr - fg; w3 = fg; }
        }
        else
        {
            if (fb > fg) { c1 = Index(r0, g0, b0 + 1); c2 = Index(r0, g0 + 1, b0 + 1); w0 = 1 - fb; w1 = fb - fg; w2 = fg - fr; w3 = fr; }
            else if (fb > fr) { c1 = Index(r0, g0 + 1, b0); c2 = Index(r0, g0 + 1, b0 + 1); w0 = 1 - fg; w1 = fg - fb; w2 = fb - fr; w3 = fr; }
            else { c1 = Index(r0, g0 + 1, b0); c2 = Index(r0 + 1, g0 + 1, b0); w0 = 1 - fg; w1 = fg - fr; w2 = fr - fb; w3 = fb; }
        }

        var t = _table;
        outR = w0 * t[c000] + w1 * t[c1] + w2 * t[c2] + w3 * t[c111];
        outG = w0 * t[c000 + 1] + w1 * t[c1 + 1] + w2 * t[c2 + 1] + w3 * t[c111 + 1];
        outB = w0 * t[c000 + 2] + w1 * t[c1 + 2] + w2 * t[c2 + 2] + w3 * t[c111 + 2];
    }

    private static float Position(float value, int last, out int lower)
    {
        var scaled = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) * last : 0f;
        lower = Math.Min((int)scaled, last - 1);
        return scaled - lower;
    }

    private int Index(int r, int g, int b) => ((b * Size + g) * Size + r) * 3;

    private static void RequireUnitDomain(string[] parts)
    {
        var values = parts.Skip(1).Select(part => float.Parse(part, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        var expected = parts[0] switch
        {
            "DOMAIN_MIN" => new[] { 0f, 0f, 0f },
            "DOMAIN_MAX" => new[] { 1f, 1f, 1f },
            _ => new[] { 0f, 1f },
        };
        if (!values.SequenceEqual(expected))
            throw new InvalidDataException($"The cube's {parts[0]} must be the 0-1 range.");
    }
}
