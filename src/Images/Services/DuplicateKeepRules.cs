using System.IO;

namespace Images.Services;

public enum DuplicateKeepRuleKind
{
    Folder,
    FileSize,
    Resolution,
    CaptureDate,
    Format
}

/// <summary>One line of the keep rules: what is compared, which way, and whether it is used.</summary>
public sealed record DuplicateKeepRule(DuplicateKeepRuleKind Kind, string Choice, bool IsEnabled);

/// <summary>
/// The ordered rules that pick the file to keep from a group of duplicates. The first rule that tells
/// two files apart decides. The name settles what is left, so the order never depends on the scan.
/// </summary>
public static class DuplicateKeepRules
{
    public const string Reference = "reference";
    public const string Largest = "largest";
    public const string Smallest = "smallest";
    public const string Oldest = "oldest";
    public const string Newest = "newest";

    private static readonly string[] Formats = ["RAW", "TIFF", "PNG", "JPEG", "HEIC", "WebP", "AVIF", "JXL"];

    /// <summary>A copy in a reference folder, then the largest file. The other rules are there but off.</summary>
    public static IReadOnlyList<DuplicateKeepRule> Default { get; } =
    [
        new(DuplicateKeepRuleKind.Folder, Reference, IsEnabled: true),
        new(DuplicateKeepRuleKind.FileSize, Largest, IsEnabled: true),
        new(DuplicateKeepRuleKind.Resolution, Largest, IsEnabled: false),
        new(DuplicateKeepRuleKind.CaptureDate, Oldest, IsEnabled: false),
        new(DuplicateKeepRuleKind.Format, Formats[0], IsEnabled: false),
    ];

    public static IReadOnlyList<string> ChoicesFor(DuplicateKeepRuleKind kind)
        => kind switch
        {
            DuplicateKeepRuleKind.Folder => [Reference],
            DuplicateKeepRuleKind.FileSize or DuplicateKeepRuleKind.Resolution => [Largest, Smallest],
            DuplicateKeepRuleKind.CaptureDate => [Oldest, Newest],
            _ => Formats
        };

    public static IReadOnlyList<DuplicateKeepRule> Load(SettingsService settings)
        => Parse(settings.GetString(Keys.DuplicateKeepRules));

    public static void Save(SettingsService settings, IReadOnlyList<DuplicateKeepRule> rules)
        => settings.SetString(Keys.DuplicateKeepRules, Serialize(rules));

    /// <summary>Writes "Folder=reference;-Resolution=largest". A minus marks a rule that is off.</summary>
    public static string Serialize(IEnumerable<DuplicateKeepRule> rules)
        => string.Join(';', rules.Select(rule => $"{(rule.IsEnabled ? "" : "-")}{rule.Kind}={rule.Choice}"));

    /// <summary>Reads what <see cref="Serialize"/> wrote. Unknown parts are dropped, and missing rules come last, turned off.</summary>
    public static IReadOnlyList<DuplicateKeepRule> Parse(string? text)
    {
        var rules = new List<DuplicateKeepRule>();
        foreach (var part in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var isEnabled = part[0] != '-';
            var pair = part.TrimStart('-').Split('=', 2);
            if (pair.Length != 2 ||
                Default.FirstOrDefault(rule => rule.Kind.ToString().Equals(pair[0], StringComparison.OrdinalIgnoreCase)) is not { } known ||
                rules.Any(rule => rule.Kind == known.Kind))
                continue;

            var choice = ChoicesFor(known.Kind).FirstOrDefault(value => value.Equals(pair[1], StringComparison.OrdinalIgnoreCase));
            rules.Add(new DuplicateKeepRule(known.Kind, choice ?? known.Choice, isEnabled));
        }

        if (rules.Count == 0)
            return Default;

        rules.AddRange(Default
            .Where(known => rules.All(rule => rule.Kind != known.Kind))
            .Select(known => known with { IsEnabled = false })
            .ToArray());
        return rules;
    }

    /// <summary>Puts the file to keep first.</summary>
    public static IReadOnlyList<DuplicateCleanupCandidate> Sort(
        IEnumerable<DuplicateCleanupCandidate> candidates,
        IReadOnlyList<DuplicateKeepRule> rules)
        => candidates
            .Order(Comparer<DuplicateCleanupCandidate>.Create((left, right) => rules
                .Where(rule => rule.IsEnabled)
                .Select(rule => Compare(left, right, rule))
                .FirstOrDefault(order => order != 0)))
            .ThenBy(candidate => candidate.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>The first rule that tells the two files apart, or null when only the name does.</summary>
    public static DuplicateKeepRuleKind? FindDecidingRule(
        DuplicateCleanupCandidate keep,
        DuplicateCleanupCandidate extra,
        IReadOnlyList<DuplicateKeepRule> rules)
        => rules.FirstOrDefault(rule => rule.IsEnabled && Compare(keep, extra, rule) != 0)?.Kind;

    /// <summary>The name a format rule uses for a file: "JPEG" for .jpg, "RAW" for any camera RAW file.</summary>
    internal static string FormatOf(string path)
    {
        var extension = Path.GetExtension(path);
        if (SupportedImageFormats.IsRawExtension(extension))
            return "RAW";

        return extension.TrimStart('.').ToUpperInvariant() switch
        {
            "JPG" or "JPE" or "JFIF" => "JPEG",
            "TIF" => "TIFF",
            "HEIF" or "HIF" => "HEIC",
            var name => name
        };
    }

    /// <summary>Negative when <paramref name="left"/> is the one to keep. A file whose value isn't known comes last.</summary>
    private static int Compare(DuplicateCleanupCandidate left, DuplicateCleanupCandidate right, DuplicateKeepRule rule)
        => rule.Kind switch
        {
            DuplicateKeepRuleKind.Folder => right.IsReference.CompareTo(left.IsReference),
            DuplicateKeepRuleKind.FileSize => CompareValues(left.SizeBytes, right.SizeBytes, rule.Choice == Smallest),
            DuplicateKeepRuleKind.Resolution => CompareValues(left.Facts.PixelCount, right.Facts.PixelCount, rule.Choice == Smallest),
            DuplicateKeepRuleKind.CaptureDate => CompareValues(left.Facts.CapturedAt?.Ticks, right.Facts.CapturedAt?.Ticks, rule.Choice == Oldest),
            _ => IsFormat(right, rule.Choice).CompareTo(IsFormat(left, rule.Choice))
        };

    private static bool IsFormat(DuplicateCleanupCandidate candidate, string format)
        => FormatOf(candidate.Path).Equals(format, StringComparison.OrdinalIgnoreCase);

    private static int CompareValues(long? left, long? right, bool smallestFirst)
    {
        if (left is null || right is null)
            return (left is null).CompareTo(right is null);

        return smallestFirst ? left.Value.CompareTo(right.Value) : right.Value.CompareTo(left.Value);
    }
}
