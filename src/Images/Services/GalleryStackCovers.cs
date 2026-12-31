using System.Text.Json;

namespace Images.Services;

/// <summary>
/// The photos people picked to stand for their near-duplicate stacks (V140-314), newest first, kept
/// in settings.db beside the other per-photo view state such as archive reading positions. A choice
/// is kept by photo rather than by stack id: the id changes whenever a photo joins or leaves the
/// stack, and the chosen photo goes on standing for its stack for as long as it is a member. The
/// privacy reset wipes the list.
/// </summary>
public static class GalleryStackCovers
{
    /// <summary>How many choices are kept; the oldest go first.</summary>
    public const int MaxChoices = 2_000;

    /// <summary>Each chosen photo with its place in the list, 0 being the newest.</summary>
    public static IReadOnlyDictionary<string, int> Read(SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Parse(settings.GetString(Keys.GalleryStackCovers)))
            ranks.TryAdd(path, ranks.Count);
        return ranks;
    }

    /// <summary>
    /// Makes <paramref name="cover"/> the chosen photo of the stack made of <paramref name="members"/>,
    /// or forgets the stack's choice when it is null, so the stack shows its default cover again.
    /// </summary>
    public static void Choose(SettingsService settings, IEnumerable<string> members, string? cover)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(members);
        var stack = members.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = Parse(settings.GetString(Keys.GalleryStackCovers)).Where(path => !stack.Contains(path));
        var choices = cover is null ? kept : kept.Prepend(cover);
        settings.SetString(Keys.GalleryStackCovers, JsonSerializer.Serialize(choices.Take(MaxChoices).ToArray()));
    }

    /// <summary>
    /// Moves the choices of renamed photos to their new names, keeping their places in the list, so
    /// a renamed cover still stands for its stack (V140-361). True when a choice moved.
    /// </summary>
    public static bool Rename(SettingsService settings, IEnumerable<(string From, string To)> moves)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(moves);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (from, to) in moves)
            renamed[from] = to;

        var stored = Parse(settings.GetString(Keys.GalleryStackCovers));
        if (renamed.Count == 0 || !stored.Any(renamed.ContainsKey))
            return false;

        var choices = stored
            .Select(path => renamed.TryGetValue(path, out var to) ? to : path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        settings.SetString(Keys.GalleryStackCovers, JsonSerializer.Serialize(choices));
        return true;
    }

    /// <summary>Takes every choice out, for the privacy reset, and returns what was stored so its Undo can put it back.</summary>
    public static string? Wipe(SettingsService settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var stored = settings.GetString(Keys.GalleryStackCovers);
        if (Parse(stored).Count == 0)
            return null;

        settings.SetString(Keys.GalleryStackCovers, "[]");
        return stored;
    }

    /// <summary>Puts back what <see cref="Wipe"/> took out.</summary>
    public static void Restore(SettingsService settings, string stored)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.SetString(Keys.GalleryStackCovers, stored);
    }

    private static IReadOnlyList<string> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return [];

        try
        {
            return JsonSerializer.Deserialize<string[]>(stored)?.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
