using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Images.Services;

internal sealed record WicJpegSecurityStatus(
    Version? FileVersion,
    bool IsPatched,
    string? Error = null)
{
    /// <summary>
    /// V140-372: Windows is below the update that carries its branch's newest Windows Imaging
    /// Component fix, so no picture is decoded through WIC in the viewer.
    /// </summary>
    public bool MissingWicFix { get; init; }
}

/// <summary>
/// Guards WIC JPEG decode against CVE-2025-50165. Microsoft serviced the supported Windows
/// client branches in the August 2025 cumulative updates; unknown branches fail closed to the
/// existing Magick.NET fallback rather than guessing that an older codec is safe. A PC below its
/// branch's newest WIC fix (CVE-2026-126515, December 2026) decodes every format but JPEG XR in
/// the sandboxed decoder instead (V140-372).
/// </summary>
internal static class WicJpegSecurityPolicy
{
    private static readonly IReadOnlyDictionary<int, int> MinimumPatchedRevisions =
        new Dictionary<int, int>
        {
            [10240] = 21100,
            [14393] = 8330,
            [17763] = 7678,
            [19041] = 6216,
            [19044] = 6216,
            [19045] = 6216,
            [22621] = 5768,
            [22631] = 5768,
            [26100] = 4946,
        };

    private static readonly HashSet<string> JpegExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif"
    };

    // JPEG XR: ImageMagick reads it only through a delegate Images doesn't ship, so WIC stays its decoder.
    private static readonly HashSet<string> WicOnlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".hdp", ".jxr", ".wdp"
    };

    private static readonly Lazy<WicJpegSecurityStatus> CurrentStatus = new(Inspect);

    internal static WicJpegSecurityStatus Current => CurrentStatus.Value;

    internal static bool ShouldBypassWic(string pathOrExtension, WicJpegSecurityStatus? status = null)
    {
        var extension = pathOrExtension.StartsWith(".", StringComparison.Ordinal)
            ? pathOrExtension
            : Path.GetExtension(pathOrExtension);
        status ??= Current;
        return (JpegExtensions.Contains(extension) && !status.IsPatched) ||
               (status.MissingWicFix && !WicOnlyExtensions.Contains(extension));
    }

    /// <param name="osBuild">The OS build with its update revision (26100.10185), checked against the newest WIC fix.</param>
    internal static WicJpegSecurityStatus Evaluate(Version? fileVersion, string? error = null, string? osBuild = null)
        => new(fileVersion, IsPatched(fileVersion), error) { MissingWicFix = WindowsCodecInventory.LacksNewestFix(osBuild) };

    internal static bool IsPatched(Version? fileVersion)
    {
        if (fileVersion is null)
            return false;

        if (fileVersion.Major > 10)
            return true;
        if (fileVersion.Major < 10 || fileVersion.Minor != 0)
            return false;

        // Later Windows client branches were released after the August 2025 servicing floor.
        if (fileVersion.Build > 26100)
            return true;

        return fileVersion.Revision >= 0 &&
               MinimumPatchedRevisions.TryGetValue(fileVersion.Build, out var minimumRevision) &&
               fileVersion.Revision >= minimumRevision;
    }

    private static WicJpegSecurityStatus Inspect()
    {
        try
        {
            var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windowsDirectory))
                return Evaluate(null, "Windows directory is unavailable.");

            var path = Path.Combine(windowsDirectory, "System32", "WindowsCodecs.dll");
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = new Version(
                info.FileMajorPart,
                info.FileMinorPart,
                info.FileBuildPart,
                info.FilePrivatePart);
            return Evaluate(version, osBuild: WindowsCodecInventory.OsBuild());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Evaluate(null, ex.Message, WindowsCodecInventory.OsBuild());
        }
    }
}

/// <param name="Minimum">The first fixed version on the installed version's branch, or null when no floor applies.</param>
/// <param name="HasReviewedFloor">False for an extension nobody has published a fixed version for.</param>
public sealed record WindowsCodecPackage(
    string DisplayName,
    Version? Installed,
    Version? Minimum,
    string? Error = null,
    bool HasReviewedFloor = true)
{
    internal bool NeedsUpdate => Installed is not null && Minimum is not null && Installed < Minimum;

    internal string Summary => Error is not null
        ? "could not be read"
        : Installed is null
            ? "not installed"
            : NeedsUpdate
                ? $"{Installed} (older than {Minimum}; update it from the Microsoft Store)"
                : HasReviewedFloor
                    ? Installed.ToString()
                    : $"{Installed} (no reviewed floor)";
}

/// <summary>
/// The Microsoft Store extensions Windows decodes RAW, HEIF, HEVC, AV1, WebP and JPEG XL with.
/// Their versions come from the local package catalog for the current user; nothing is fetched.
/// </summary>
internal static class WindowsCodecInventory
{
    private const string MicrosoftPublisherId = "8wekyb3d8bbwe";

    /// <summary>When the floors below were last checked against Microsoft's monthly security documents.</summary>
    internal static readonly DateOnly Reviewed = new(2026, 12, 25);

    // Each package name with the first fixed version on every major.minor branch Microsoft
    // services. Windows 10 stays on the older branch of an extension, so one number per extension
    // would leave a fully updated Windows 10 PC with a warning it can never clear.
    internal static readonly IReadOnlyList<(string DisplayName, (string Name, Version[] Floors)[] Packages, string? Advisory)> Known =
    [
        ("Raw Image Extension",
            [("Microsoft.RawImageExtension", [new Version(2, 4, 43, 0), new Version(2, 5, 42, 0)])],
            "CVE-2026-114169, November 2026: 2.4.43.0 on Windows 10, 2.5.42.0 on Windows 11"),
        ("HEIF Image Extensions",
            [("Microsoft.HEIFImageExtension", [new Version(1, 2, 62, 0)])],
            "CVE-2026-100204, November 2026"),
        // The Store's own package and the one device makers preinstall are fixed at different numbers.
        ("HEVC Video Extensions",
            [
                ("Microsoft.HEVCVideoExtension", [new Version(2, 4, 151, 0), new Version(2, 5, 48, 0)]),
                ("Microsoft.HEVCVideoExtensions", [new Version(2, 4, 149, 0), new Version(2, 5, 48, 0)]),
            ],
            "CVE-2026-114164, November 2026: 2.4.151.0 from the Store, 2.4.149.0 or 2.5.48.0 from the device maker"),
        ("AV1 Video Extension", [("Microsoft.AV1VideoExtension", [])], null),
        ("WebP Image Extensions",
            [("Microsoft.WebpImageExtension", [new Version(1, 2, 31, 0)])],
            "CVE-2026-70351, September 2026"),
        ("JPEG XL Image Extension", [("Microsoft.JPEG-XLImageExtension", [])], null),
    ];

    // The update revision that carries the newest Windows Imaging Component fix on each Windows
    // branch: CVE-2026-126515 in December 2026, and for 23H2, whose updates ended a month
    // earlier, CVE-2026-96164. A branch that isn't listed isn't judged.
    private static readonly IReadOnlyDictionary<int, (int Revision, int Year, int Month)> WindowsCodecFixes =
        new Dictionary<int, (int, int, int)>
        {
            [17763] = (9623, 2026, 12),
            [19045] = (7940, 2026, 12),
            [22631] = (7711, 2026, 11),
            [26100] = (10185, 2026, 12),
            [26200] = (10185, 2026, 12),
            [26300] = (10185, 2026, 12),
            [28000] = (3779, 2026, 12),
        };

    private static readonly Lazy<IReadOnlyList<WindowsCodecPackage>> CurrentPackages =
        new(() => Evaluate(FindInstalledVersion));

    internal static IReadOnlyList<WindowsCodecPackage> Current => CurrentPackages.Value;

    internal static IReadOnlyList<WindowsCodecPackage> Evaluate(Func<string, Version?> findVersion)
    {
        var packages = new List<WindowsCodecPackage>(Known.Count);
        foreach (var (displayName, names, _) in Known)
        {
            var reviewed = names.Any(name => name.Floors.Length > 0);
            try
            {
                // Each installed package against its own floors. One that needs an update is the
                // one to report; otherwise the newest.
                var found = names
                    .Select(name => (Installed: findVersion(name.Name), name.Floors))
                    .Where(item => item.Installed is not null)
                    .Select(item => (Installed: item.Installed!, Minimum: FloorFor(item.Installed!, item.Floors)))
                    .OrderByDescending(item => item.Minimum is not null && item.Installed < item.Minimum)
                    .ThenByDescending(item => item.Installed)
                    .FirstOrDefault();
                packages.Add(new WindowsCodecPackage(displayName, found.Installed, found.Minimum, HasReviewedFloor: reviewed));
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or
                                           TypeLoadException or PlatformNotSupportedException or ArgumentException)
            {
                packages.Add(new WindowsCodecPackage(displayName, null, null, ex.Message, reviewed));
            }
        }

        return packages;
    }

    /// <summary>
    /// The first fixed version for <paramref name="installed"/>: the floor of its own major.minor
    /// branch, or of the next branch up when its own is no longer serviced. Null when it is on a
    /// newer branch than every floor.
    /// </summary>
    internal static Version? FloorFor(Version installed, IReadOnlyList<Version> floors)
        => floors
            .Where(floor => (floor.Major, floor.Minor).CompareTo((installed.Major, installed.Minor)) >= 0)
            .OrderBy(floor => floor)
            .FirstOrDefault();

    /// <summary>
    /// One line when <paramref name="osBuild"/> (such as 26100.4946) is below the update that
    /// carries its branch's newest codec fix. Null when it is current or the branch isn't listed.
    /// </summary>
    internal static string? MissingWindowsFixes(string? osBuild)
    {
        if (NewestFixMissing(osBuild) is not { } fix)
            return null;

        var month = new DateTime(fix.Year, fix.Month, 1).ToString("MMMM yyyy", Images.Localization.Strings.Culture ?? System.Globalization.CultureInfo.CurrentUICulture);
        return Images.Localization.Strings.Format(nameof(Images.Localization.Strings.CodecWindowsMissingFixesFormat), month);
    }

    /// <summary>Whether <paramref name="osBuild"/> is below its branch's newest codec fix; false for a branch that isn't listed.</summary>
    internal static bool LacksNewestFix(string? osBuild) => NewestFixMissing(osBuild) is not null;

    private static (int Revision, int Year, int Month)? NewestFixMissing(string? osBuild)
    {
        var parts = (osBuild ?? "").Split('.');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var build) ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var revision) ||
            !WindowsCodecFixes.TryGetValue(build, out var fix) ||
            revision >= fix.Revision)
        {
            return null;
        }

        return fix;
    }

    internal static string AdvisoryStatus(IReadOnlyList<WindowsCodecPackage> packages, string? osBuild = null)
    {
        var problems = new List<string>();
        var stale = packages.Where(package => package.NeedsUpdate).ToArray();
        if (stale.Length > 0)
        {
            problems.Add(string.Join(", ", stale.Select(package => $"{package.DisplayName} {package.Installed} is older than {package.Minimum}")) +
                         ". Update it from the Microsoft Store (Library > Get updates).");
        }

        if (MissingWindowsFixes(osBuild) is { } windows)
            problems.Add(windows);
        if (problems.Count > 0)
            return "Update needed: " + string.Join(" ", problems);

        if (packages.Any(package => package.Error is not null))
            return "Needs review: some extension versions could not be read.";

        var unreviewed = packages.Where(package => !package.HasReviewedFloor).Select(package => package.DisplayName).ToArray();
        return "OK: no installed extension is below a reviewed floor." +
               (unreviewed.Length > 0 ? $" No floor is reviewed for {string.Join(" or ", unreviewed)}." : "") +
               " Windows Update services the built-in codecs.";
    }

    /// <summary>OS build with its update revision, such as 26100.4946.</summary>
    internal static string OsBuild()
    {
        var build = Environment.OSVersion.Version.Build;
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null) is int ubr
                ? $"{build}.{ubr}"
                : build.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return build.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static Version? FindInstalledVersion(string packageName)
    {
        Version? best = null;
        var manager = new Windows.Management.Deployment.PackageManager();
        foreach (var package in manager.FindPackagesForUser(string.Empty, packageName + "_" + MicrosoftPublisherId))
        {
            var id = package.Id.Version;
            var version = new Version(id.Major, id.Minor, id.Build, id.Revision);
            if (best is null || version > best)
                best = version;
        }

        return best;
    }
}
