using System.IO;

namespace Images.Services;

/// <summary>What a portable.txt beside Images.exe did to where the data lives.</summary>
public enum PortableDataState
{
    /// <summary>No marker: data lives in %LOCALAPPDATA%\Images.</summary>
    Off,
    /// <summary>Data lives in the Data folder beside Images.exe.</summary>
    Active,
    /// <summary>The marker is there, but this copy already kept its data in the usual place.</summary>
    KeptExistingData,
    /// <summary>The marker is there, but the folder beside Images.exe can't be written.</summary>
    FolderNotWritable,
    /// <summary>
    /// Data lives beside Images.exe, which was unpacked inside an older portable copy whose own
    /// Data folder one level up still holds that copy's settings and library.
    /// </summary>
    ActiveBesideOlderCopy,
}

/// <summary>
/// Best-effort app-local storage roots. Persistent caches should prefer LocalAppData, then
/// degrade to Temp instead of failing static initialization before the viewer can open. The
/// portable ZIP carries a portable.txt beside Images.exe, which puts everything in a Data folder
/// there instead; IMAGES_DATA_ROOT still wins over both.
/// </summary>
public static class AppStorage
{
    internal const string PortableMarkerName = "portable.txt";
    internal const string PortableDataFolderName = "Data";

    private static readonly Lazy<PortableDataStatus> Portable = new(() => ResolvePortable(
        AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    internal readonly record struct PortableDataStatus(PortableDataState State, string? Root, string? OlderCopyData = null);

    /// <summary>Whether this copy keeps its data beside the exe, and why not when it can't.</summary>
    public static PortableDataState PortableState => Portable.Value.State;

    /// <summary>The Data folder of an older portable copy this one was unpacked inside, or null.</summary>
    public static string? OlderCopyDataFolder => Portable.Value.OlderCopyData;

    public static string? TryGetAppDirectory(params string[] relativeSegments)
        => TryCreateUnder(GetCandidateRoot(), relativeSegments);

    /// <summary>The Images folder data goes to first, without creating it.</summary>
    internal static string? PreferredAppDirectory()
        => GetCandidateRoot().FirstOrDefault(root => !string.IsNullOrWhiteSpace(root)) is { } root
            ? Path.Combine(root, "Images")
            : null;

    /// <summary>
    /// Reads the marker once. A copy that already kept its data in the usual place carries on
    /// there, so unzipping a new version over an old one never hides the settings and library
    /// it had, and moving that data is left to the user.
    /// </summary>
    internal static PortableDataStatus ResolvePortable(string? exeDirectory, string? localAppData)
    {
        if (string.IsNullOrWhiteSpace(exeDirectory) || !File.Exists(Path.Combine(exeDirectory, PortableMarkerName)))
            return new PortableDataStatus(PortableDataState.Off, null);

        var root = Path.Combine(exeDirectory, PortableDataFolderName);
        // An empty Data folder counts as none: Scoop's persist makes one before the first start (V140-335).
        var hasData = HoldsAnything(root);
        if (!hasData && !string.IsNullOrWhiteSpace(localAppData) && Directory.Exists(Path.Combine(localAppData, "Images")))
            return new PortableDataStatus(PortableDataState.KeptExistingData, null);

        // V140-373: a copy unpacked inside an older flat copy starts empty, with the old data one level up.
        string? olderCopyData = null;
        if (!hasData && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(exeDirectory)) is { Length: > 0 } parent &&
            File.Exists(Path.Combine(parent, PortableMarkerName)) &&
            HoldsAnything(Path.Combine(parent, PortableDataFolderName)))
            olderCopyData = Path.Combine(parent, PortableDataFolderName);

        try
        {
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, $".write-check-{Environment.ProcessId}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return olderCopyData is null
                ? new PortableDataStatus(PortableDataState.Active, root)
                : new PortableDataStatus(PortableDataState.ActiveBesideOlderCopy, root, olderCopyData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            return new PortableDataStatus(PortableDataState.FolderNotWritable, null);
        }
    }

    private static bool HoldsAnything(string folder)
    {
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A folder that can't be listed may still hold data; leave it alone.
            return true;
        }
    }

    internal static string? TryGetAppDirectoryForRoots(
        IEnumerable<string> candidateRoots,
        params string[] relativeSegments)
    {
        ArgumentNullException.ThrowIfNull(candidateRoots);
        return TryCreateUnder(candidateRoots, relativeSegments);
    }

    private static string? TryCreateUnder(IEnumerable<string> roots, IReadOnlyList<string> relativeSegments)
    {
        if (!AreSafeRelativeSegments(relativeSegments))
            return null;

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;

            try
            {
                var parts = new string[relativeSegments.Count + 2];
                parts[0] = root;
                parts[1] = "Images";
                for (var i = 0; i < relativeSegments.Count; i++)
                    parts[i + 2] = relativeSegments[i];

                var path = Path.Combine(parts);
                Directory.CreateDirectory(path);
                return path;
            }
            catch
            {
                // Try the next writable root. Callers decide whether null disables a feature.
            }
        }

        return null;
    }

    private static bool AreSafeRelativeSegments(IReadOnlyList<string> relativeSegments)
    {
        foreach (var segment in relativeSegments)
        {
            if (string.IsNullOrWhiteSpace(segment)) return false;
            if (Path.IsPathRooted(segment)) return false;
            if (segment.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
            if (segment.Contains(Path.DirectorySeparatorChar) || segment.Contains(Path.AltDirectorySeparatorChar)) return false;
            if (segment is "." or "..") return false;
        }

        return true;
    }

    private static IEnumerable<string> GetCandidateRoot()
    {
        // Test/background automation can isolate every mutable store from the signed-in user's
        // profile. The caller still lands under an "Images" child and all relative-segment
        // traversal guards remain in force.
        var overrideRoot = Environment.GetEnvironmentVariable("IMAGES_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
            yield return overrideRoot;

        if (Portable.Value.Root is { } portable)
            yield return portable;

        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.GetTempPath();
    }
}
