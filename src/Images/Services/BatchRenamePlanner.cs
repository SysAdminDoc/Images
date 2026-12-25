using System.IO;

namespace Images.Services;

/// <summary>One photo in a rename run, with the RAW or JPEG partner that follows it.</summary>
/// <param name="Collision">The pattern's name was taken, so a number was added.</param>
/// <param name="UsedModifiedDate">The photo has no capture date, so its modified time was used.</param>
public sealed record BatchRenameRow(
    string SourcePath,
    string TargetPath,
    string? PartnerPath,
    string? PartnerTargetPath,
    bool Collision,
    bool UsedModifiedDate)
{
    public string OldName => Path.GetFileName(SourcePath);
    public string NewName => Path.GetFileName(TargetPath);
    public bool Changed => !string.Equals(SourcePath, TargetPath, StringComparison.Ordinal);
}

/// <summary>Works out every new name of a rename run before anything changes.</summary>
public static class BatchRenamePlanner
{
    /// <param name="photos">The photos in the order they're numbered.</param>
    /// <param name="facts">Read once per photo; pass a cache when the pattern changes often.</param>
    public static IReadOnlyList<BatchRenameRow> Plan(
        IReadOnlyList<string> photos,
        string pattern,
        RenameCounter counter,
        Func<string, RenameFacts> facts)
    {
        var sources = photos.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var partners = FindPartners(sources);

        // A pair picked as two photos is renamed as one, under its JPEG.
        var picked = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);
        var rows = sources
            .Where(path => !(SupportedImageFormats.IsRawExtension(Path.GetExtension(path)) &&
                             partners.TryGetValue(path, out var jpeg) && picked.Contains(jpeg)))
            .ToList();

        var moving = new HashSet<string>(rows, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (partners.TryGetValue(row, out var partner))
                moving.Add(partner);
        }

        // The sidecars that travel with the photos free their names too.
        var movingSidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in moving)
        {
            movingSidecars.Add(path + ".xmp");
            if (SidecarCompanionFiles.FindStemSidecar(path) is { } stemSidecar)
                movingSidecars.Add(stemSidecar);
        }

        var taken = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> TakenIn(string folder)
        {
            if (!taken.TryGetValue(folder, out var names))
            {
                names = new HashSet<string>(
                    Directory.EnumerateFiles(folder).Where(file => !moving.Contains(file) && !movingSidecars.Contains(file)).Select(Path.GetFileName)!,
                    StringComparer.OrdinalIgnoreCase);
                taken[folder] = names;
            }

            return names;
        }

        var planned = new List<BatchRenameRow>(rows.Count);
        for (var index = 0; index < rows.Count; index++)
        {
            var source = rows[index];
            var folder = Path.GetDirectoryName(source)!;
            var photoFacts = facts(source);
            var stem = RenameService.Sanitize(RenamePattern.Apply(pattern, photoFacts, index, counter));
            if (string.IsNullOrEmpty(stem))
                stem = Path.GetFileNameWithoutExtension(source);
            if (RenameService.IsReservedDeviceName(stem))
                stem += "_";

            partners.TryGetValue(source, out var partner);
            var extension = Path.GetExtension(source);
            var partnerExtension = partner is null ? null : Path.GetExtension(partner);
            var names = TakenIn(folder);
            var chosen = stem;
            for (var suffix = 2; IsTaken(names, chosen, extension, partnerExtension); suffix++)
                chosen = $"{stem} ({suffix})";

            names.Add(chosen + extension);
            if (partnerExtension is not null)
                names.Add(chosen + partnerExtension);
            if (File.Exists(source + ".xmp"))
                names.Add(chosen + extension + ".xmp");
            if (partner is not null && File.Exists(partner + ".xmp"))
                names.Add(chosen + partnerExtension + ".xmp");
            if (SidecarCompanionFiles.FindStemSidecar(source) is not null ||
                partner is not null && SidecarCompanionFiles.FindStemSidecar(partner) is not null)
                names.Add(chosen + ".xmp");

            planned.Add(new BatchRenameRow(
                source,
                Path.Combine(folder, chosen + extension),
                partner,
                partner is null ? null : Path.Combine(folder, chosen + partnerExtension),
                !string.Equals(chosen, stem, StringComparison.Ordinal),
                photoFacts.Captured is null));
        }

        return planned;
    }

    /// <summary>The moves a planned run makes: each photo, then its partner.</summary>
    public static IReadOnlyList<(string From, string To)> Moves(IEnumerable<BatchRenameRow> rows)
    {
        var moves = new List<(string From, string To)>();
        foreach (var row in rows)
        {
            if (row.Changed)
                moves.Add((row.SourcePath, row.TargetPath));
            if (row.PartnerPath is not null && row.PartnerTargetPath is not null &&
                !string.Equals(row.PartnerPath, row.PartnerTargetPath, StringComparison.Ordinal))
                moves.Add((row.PartnerPath, row.PartnerTargetPath));
        }

        return moves;
    }

    // A sidecar left at a name counts as taken too: moving a photo's sidecar onto it would throw and
    // roll the whole run back, and a photo renamed beside it would pick up its metadata.
    private static bool IsTaken(HashSet<string> names, string stem, string extension, string? partnerExtension)
        => IsTaken(names, stem + extension) ||
           partnerExtension is not null && IsTaken(names, stem + partnerExtension) ||
           names.Contains(stem + ".xmp");

    private static bool IsTaken(HashSet<string> names, string fileName)
        => names.Contains(fileName) || names.Contains(fileName + ".xmp");

    // Each photo's RAW or JPEG partner in its folder, both ways round.
    private static Dictionary<string, string> FindPartners(IEnumerable<string> sources)
    {
        var partners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in sources.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (folder is null || !Directory.Exists(folder))
                continue;

            foreach (var (jpeg, raw) in DirectoryNavigator.FindRawJpegPairs(Directory.EnumerateFiles(folder)))
            {
                partners[jpeg] = raw;
                partners[raw] = jpeg;
            }
        }

        return sources.Where(partners.ContainsKey).ToDictionary(source => source, source => partners[source], StringComparer.OrdinalIgnoreCase);
    }
}
