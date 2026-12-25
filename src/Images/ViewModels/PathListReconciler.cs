using System.IO;

namespace Images.ViewModels;

/// <summary>
/// Brings a list of tiles in line with the wanted order (V140-220). Each path is resolved once,
/// a few changes go through as single notices (a filter that hides one tile raises one Remove),
/// and anything bigger, such as reversing the sort, replaces the list in one step.
/// </summary>
internal static class PathListReconciler
{
    /// <summary>Above this many single changes, one Reset costs the list and the view less.</summary>
    internal const int BulkThreshold = 64;

    public static void Apply<T>(BulkObservableCollection<T> list, IReadOnlyList<T> desired, Func<T, string?> pathOf)
    {
        var desiredKeys = new string[desired.Count];
        var wanted = new HashSet<string>(desired.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredKeys[i] = Key(pathOf(desired[i]));
            wanted.Add(desiredKeys[i]);
        }

        var keys = new List<string>(list.Count);
        foreach (var item in list)
            keys.Add(Key(pathOf(item)));
        var present = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);

        if (CountChanges(keys, desiredKeys, wanted, present) > BulkThreshold)
        {
            list.ReplaceAll(desired);
            return;
        }

        for (var i = keys.Count - 1; i >= 0; i--)
        {
            if (wanted.Contains(keys[i]))
                continue;
            list.RemoveAt(i);
            keys.RemoveAt(i);
        }

        for (var target = 0; target < desired.Count; target++)
        {
            var item = desired[target];
            if (target < keys.Count && Same(keys[target], desiredKeys[target]))
            {
                if (!ReferenceEquals(list[target], item))
                    list[target] = item;
                continue;
            }

            var found = -1;
            for (var i = target + 1; i < keys.Count; i++)
            {
                if (!Same(keys[i], desiredKeys[target]))
                    continue;
                found = i;
                break;
            }

            if (found >= 0)
            {
                list.Move(found, target);
                keys.RemoveAt(found);
                keys.Insert(target, desiredKeys[target]);
                if (!ReferenceEquals(list[target], item))
                    list[target] = item;
            }
            else
            {
                list.Insert(target, item);
                keys.Insert(target, desiredKeys[target]);
            }
        }

        while (list.Count > desired.Count)
            list.RemoveAt(list.Count - 1);
    }

    // Removals and additions, plus the kept tiles that sit out of order.
    private static int CountChanges(List<string> keys, string[] desiredKeys, HashSet<string> wanted, HashSet<string> present)
    {
        var changes = 0;
        var kept = new List<string>(keys.Count);
        foreach (var key in keys)
        {
            if (wanted.Contains(key))
                kept.Add(key);
            else
                changes++;
        }

        var position = 0;
        foreach (var key in desiredKeys)
        {
            if (!present.Contains(key))
            {
                changes++;
                continue;
            }

            if (position >= kept.Count || !Same(kept[position], key))
                changes++;
            position++;
        }

        return changes;
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Key(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return path;
        }
    }
}
