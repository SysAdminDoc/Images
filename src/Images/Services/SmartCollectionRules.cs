using System.Globalization;
using System.IO;
using Images.Localization;

namespace Images.Services;

/// <summary>Picks the control that edits a rule. The window has one template per value.</summary>
public enum SmartRuleInput
{
    Text,
    Choice,
    Flag,
    Folders
}

/// <param name="Value">The stored value. An empty one means the rule is off.</param>
public sealed record SmartRuleChoice(string Value, string Label)
{
    // A list item's automation name comes from ToString, so screen readers hear the label.
    public override string ToString() => Label;
}

/// <summary>
/// One thing a smart collection can ask for: what to call it, how to edit it, and where its value
/// lives in the criteria. Values travel as text, and an empty text means the rule is off.
/// </summary>
public sealed record SmartRuleField(
    string Id,
    string Label,
    SmartRuleInput Input,
    Func<SmartCollectionCriteria, string> Read,
    Func<SmartCollectionCriteria, string, SmartCollectionCriteria> Write)
{
    public string Hint { get; init; } = "";

    public IReadOnlyList<SmartRuleChoice> Choices { get; init; } = [];
}

/// <summary>
/// Every rule the smart collection editor offers. Add a field here and it gets a label, an input
/// and a place in the summary; nothing else in the window has to know about it.
/// </summary>
public static class SmartCollectionRules
{
    public const string FlagOn = "true";

    /// <summary>Built on each call because the labels follow the language that is set right now.</summary>
    public static IReadOnlyList<SmartRuleField> CreateFields()
    {
        var stars = Enumerable.Range(1, 5).Select(Stars).ToArray();
        return
        [
            new("folders", Strings.SmartRuleFolders, SmartRuleInput.Folders,
                criteria => string.Join('\n', criteria.FolderRoots ?? []),
                (criteria, value) => criteria with { FolderRoots = ParseFolders(value) })
            {
                Hint = Strings.SmartRuleFoldersHint
            },
            new("min-rating", Strings.SmartRuleMinRating, SmartRuleInput.Choice,
                criteria => ReadNumber(criteria.MinRating),
                (criteria, value) => criteria with { MinRating = ParseNumber(value) })
            {
                Choices = [Any(), .. stars]
            },
            new("max-rating", Strings.SmartRuleMaxRating, SmartRuleInput.Choice,
                criteria => ReadNumber(criteria.MaxRating),
                (criteria, value) => criteria with { MaxRating = ParseNumber(value) })
            {
                Choices = [Any(), new("0", Strings.SmartRuleNoRating), .. stars]
            },
            new("tags", Strings.SmartRuleTags, SmartRuleInput.Text,
                criteria => string.Join(", ", criteria.RequiredTags ?? []),
                (criteria, value) => criteria with { RequiredTags = ParseList(value) })
            {
                Hint = Strings.SmartRuleTagsHint
            },
            new("formats", Strings.SmartRuleFormats, SmartRuleInput.Text,
                criteria => string.Join(", ", criteria.RequiredFormats ?? []),
                (criteria, value) => criteria with { RequiredFormats = ParseList(value, trimDots: true) })
            {
                Hint = Strings.SmartRuleFormatsHint
            },
            new("orientation", Strings.SmartRuleOrientation, SmartRuleInput.Choice,
                criteria => criteria.Orientation ?? "",
                (criteria, value) => criteria with { Orientation = NullIfEmpty(value) })
            {
                Choices =
                [
                    Any(),
                    new("landscape", Strings.SmartRuleLandscape),
                    new("portrait", Strings.SmartRulePortrait),
                    new("square", Strings.SmartRuleSquare)
                ]
            },
            new("size", Strings.SmartRuleSize, SmartRuleInput.Choice,
                criteria => criteria.DimensionBucket ?? "",
                (criteria, value) => criteria with { DimensionBucket = NullIfEmpty(value) })
            {
                Choices =
                [
                    Any(),
                    new("tiny", Strings.SmartRuleSizeTiny),
                    new("small", Strings.SmartRuleSizeSmall),
                    new("medium", Strings.SmartRuleSizeMedium),
                    new("large", Strings.SmartRuleSizeLarge)
                ]
            },
            new("date", Strings.SmartRuleDate, SmartRuleInput.Choice,
                criteria => criteria.DateBucket ?? "",
                (criteria, value) => criteria with { DateBucket = NullIfEmpty(value) })
            {
                Choices =
                [
                    Any(),
                    new("today", Strings.SmartRuleDateToday),
                    new("week", Strings.SmartRuleDateWeek),
                    new("month", Strings.SmartRuleDateMonth),
                    new("year", Strings.SmartRuleDateYear),
                    new("older", Strings.SmartRuleDateOlder)
                ]
            },
            new("duplicates", Strings.SmartRuleDuplicates, SmartRuleInput.Flag,
                criteria => criteria.DuplicatesOnly == true ? FlagOn : "",
                (criteria, value) => criteria with { DuplicatesOnly = value == FlagOn ? true : null }),
            new("no-tags", Strings.SmartRuleNoTags, SmartRuleInput.Flag,
                criteria => criteria.NoTags == true ? FlagOn : "",
                (criteria, value) => criteria with { NoTags = value == FlagOn ? true : null }),
            new("no-location", Strings.SmartRuleNoLocation, SmartRuleInput.Flag,
                criteria => criteria.NoLocation == true ? FlagOn : "",
                (criteria, value) => criteria with { NoLocation = value == FlagOn ? true : null }),
            new("no-capture-date", Strings.SmartRuleNoCaptureDate, SmartRuleInput.Flag,
                criteria => criteria.NoCaptureDate == true ? FlagOn : "",
                (criteria, value) => criteria with { NoCaptureDate = value == FlagOn ? true : null }),
            new("on-this-day", Strings.SmartCollectionOnThisDay, SmartRuleInput.Flag,
                criteria => criteria.OnThisDay == true ? FlagOn : "",
                (criteria, value) => criteria with { OnThisDay = value == FlagOn ? true : null }),
            new("camera", Strings.SmartRuleCamera, SmartRuleInput.Text,
                criteria => criteria.Camera ?? "",
                (criteria, value) => criteria with { Camera = NullIfEmpty(value.Trim()) })
            {
                Hint = Strings.SmartRuleCameraHint
            },
            new("lens", Strings.SmartRuleLens, SmartRuleInput.Text,
                criteria => criteria.Lens ?? "",
                (criteria, value) => criteria with { Lens = NullIfEmpty(value.Trim()) })
            {
                Hint = Strings.SmartRuleLensHint
            },
            new("min-iso", Strings.SmartRuleMinIso, SmartRuleInput.Text,
                criteria => ReadNumber(criteria.MinIso),
                (criteria, value) => criteria with { MinIso = ParseCount(value) })
            {
                Hint = Strings.SmartRuleIsoHint
            },
            new("max-iso", Strings.SmartRuleMaxIso, SmartRuleInput.Text,
                criteria => ReadNumber(criteria.MaxIso),
                (criteria, value) => criteria with { MaxIso = ParseCount(value) })
            {
                Hint = Strings.SmartRuleIsoHint
            },
            new("map-area", Strings.SmartRuleMapArea, SmartRuleInput.Text,
                criteria => ReadMapArea(criteria.MapArea),
                (criteria, value) => criteria with { MapArea = ParseMapArea(value) })
            {
                Hint = Strings.SmartRuleMapAreaHint
            },
            new("label", Strings.SmartRuleColorLabel, SmartRuleInput.Choice,
                criteria => criteria.ColorLabel ?? "",
                (criteria, value) => criteria with { ColorLabel = NullIfEmpty(value) })
            {
                Choices =
                [
                    Any(),
                    new("Red", Strings.PhotoLabelRed),
                    new("Yellow", Strings.PhotoLabelYellow),
                    new("Green", Strings.PhotoLabelGreen),
                    new("Blue", Strings.PhotoLabelBlue),
                    new("Purple", Strings.PhotoLabelPurple)
                ]
            },
            new("min-faces", Strings.SmartRuleMinFaces, SmartRuleInput.Text,
                criteria => ReadNumber(criteria.MinFaces),
                (criteria, value) => criteria with { MinFaces = ParseCount(value) })
            {
                Hint = Strings.SmartRuleFacesHint
            },
            new("max-faces", Strings.SmartRuleMaxFaces, SmartRuleInput.Text,
                criteria => ReadNumber(criteria.MaxFaces),
                (criteria, value) => criteria with { MaxFaces = ParseCount(value) })
            {
                Hint = Strings.SmartRuleFacesHint
            },
            new("kind", Strings.SmartRuleKind, SmartRuleInput.Choice,
                criteria => criteria.ContentKind ?? "",
                (criteria, value) => criteria with { ContentKind = NullIfEmpty(value) })
            {
                Choices =
                [
                    Any(),
                    new(ContentKinds.Screenshot, Strings.SmartRuleKindScreenshots),
                    new(ContentKinds.Receipt, Strings.SmartRuleKindReceipts),
                    new(ContentKinds.Document, Strings.SmartRuleKindDocuments)
                ]
            }
        ];
    }

    /// <summary>Lists the rules that are on, such as "Shape: Landscape, Lowest rating: 4 stars".</summary>
    public static string Describe(SmartCollectionCriteria criteria, IReadOnlyList<SmartRuleField> fields)
    {
        var parts = fields
            .Select(field => (Field: field, Value: field.Read(criteria)))
            .Where(rule => rule.Value.Length > 0)
            .Select(rule => rule.Field.Input switch
            {
                SmartRuleInput.Flag => rule.Field.Label,
                SmartRuleInput.Folders => Labeled(rule.Field, string.Join(", ", rule.Value.Split('\n').Select(FolderName))),
                SmartRuleInput.Choice => Labeled(rule.Field, rule.Field.Choices.FirstOrDefault(choice => IsSame(choice.Value, rule.Value))?.Label ?? rule.Value),
                _ => Labeled(rule.Field, rule.Value)
            })
            .ToArray();
        return parts.Length == 0 ? Strings.SmartCollectionsNoRules : string.Join(", ", parts);
    }

    internal static bool IsSame(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static string Labeled(SmartRuleField field, string value)
        => Strings.Format(nameof(Strings.SmartRuleSummaryFormat), field.Label, value);

    private static SmartRuleChoice Any() => new("", Strings.SmartRuleAny);

    private static SmartRuleChoice Stars(int count)
        => new(
            count.ToString(CultureInfo.InvariantCulture),
            count == 1 ? Strings.SmartRuleOneStar : Strings.Format(nameof(Strings.SmartRuleStarsFormat), count));

    private static string FolderName(string folder)
        => Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    private static string ReadNumber(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static int? ParseNumber(string value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    // ISO and face counts are whole numbers from zero up; anything else turns the rule off.
    private static int? ParseCount(string value)
        => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string ReadMapArea(SmartCollectionMapArea? area)
        => area is null
            ? ""
            : string.Join(", ", new[] { area.South, area.West, area.North, area.East }.Select(value => value.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Reads "south, west, north, east". A south edge above the north edge, or a value off the globe, turns the rule off.</summary>
    private static SmartCollectionMapArea? ParseMapArea(string value)
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4)
            return null;

        var numbers = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !double.IsFinite(numbers[i]))
                return null;
        }

        var (south, west, north, east) = (numbers[0], numbers[1], numbers[2], numbers[3]);
        if (south < -90 || north > 90 || south > north || Math.Abs(west) > 180 || Math.Abs(east) > 180)
            return null;

        return new SmartCollectionMapArea(south, west, north, east);
    }

    private static string[]? ParseList(string value, bool trimDots = false)
        => NullIfNone(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(item => trimDots ? item.TrimStart('.') : item)
            .Where(item => item.Length > 0));

    // A folder is matched against a photo's own folder name, which never ends in a separator.
    private static string[]? ParseFolders(string value)
        => NullIfNone(value.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.TrimEndingDirectorySeparator));

    private static string[]? NullIfNone(IEnumerable<string> items)
    {
        var distinct = items.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return distinct.Length == 0 ? null : distinct;
    }
}
