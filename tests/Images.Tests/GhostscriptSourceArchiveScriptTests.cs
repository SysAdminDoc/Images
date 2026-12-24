using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Images.Tests;

/// <summary>
/// A release that ships Ghostscript (AGPL-3.0) must carry the pinned Ghostscript source archive
/// next to the ZIP. These run <c>scripts\Test-GhostscriptSourceArchive.ps1</c> on made-up release folders.
/// </summary>
public sealed class GhostscriptSourceArchiveScriptTests
{
    private const string PinnedSource = "ghostscript-10.08.1.tar.xz";
    private const string PinnedSha256 = "d0fd005b1c4bdefdc7f4810c944854475579cd0d64dfdb4aca45203d8744eca8";

    [Fact]
    public async Task ReleaseZipWithGhostscript_AndNoSourceArchive_Fails()
    {
        using var temp = TestDirectory.Create();
        WriteReleaseZip(temp.Path, withGhostscript: true);

        var result = await RunAsync("-ReleaseAssetsDir", temp.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(PinnedSource, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SourceArchiveWithAnotherHash_Fails()
    {
        using var temp = TestDirectory.Create();
        WriteReleaseZip(temp.Path, withGhostscript: true);
        File.WriteAllText(Path.Combine(temp.Path, PinnedSource), "not the source");

        var result = await RunAsync("-ReleaseAssetsDir", temp.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(PinnedSha256, result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MatchingSourceArchive_Passes()
    {
        using var temp = TestDirectory.Create();
        WriteReleaseZip(temp.Path, withGhostscript: true);
        var source = Path.Combine(temp.Path, "ghostscript-9.99.9.tar.xz");
        File.WriteAllText(source, "stand-in source archive");
        var sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));

        var result = await RunAsync(
            "-ReleaseAssetsDir", temp.Path,
            "-SourceName", "ghostscript-9.99.9.tar.xz",
            "-SourceSha256", sha256);

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public async Task ReleaseWithoutGhostscript_NeedsNoSourceArchive()
    {
        using var temp = TestDirectory.Create();
        WriteReleaseZip(temp.Path, withGhostscript: false);

        var result = await RunAsync("-ReleaseAssetsDir", temp.Path);

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public async Task PortableFolderWithGhostscript_AndNoSourceArchive_Fails()
    {
        using var temp = TestDirectory.Create();
        var assets = Directory.CreateDirectory(Path.Combine(temp.Path, "assets")).FullName;
        var portable = Path.Combine(temp.Path, "publish");
        Directory.CreateDirectory(Path.Combine(portable, "Codecs", "Ghostscript", "bin"));
        File.WriteAllText(Path.Combine(portable, "Codecs", "Ghostscript", "bin", "gsdll64.dll"), "dll");

        var result = await RunAsync("-ReleaseAssetsDir", assets, "-PortableDir", portable);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(PinnedSource, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseGateChecklistAndSbom_CoverTheSourceArchive()
    {
        var root = RepositoryRoot();
        var readiness = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseReadiness.ps1"));
        var checklist = File.ReadAllText(Path.Combine(root, "docs", "release-checklist.md"));
        var sbom = File.ReadAllText(Path.Combine(root, "scripts", "New-Sbom.ps1"));

        Assert.Contains("Test-GhostscriptSourceArchive.ps1", readiness, StringComparison.Ordinal);
        Assert.Contains(PinnedSource, checklist, StringComparison.Ordinal);
        Assert.Contains("source-distribution", sbom, StringComparison.Ordinal);
        Assert.Contains(PinnedSource, sbom, StringComparison.Ordinal);
    }

    private static void WriteReleaseZip(string folder, bool withGhostscript)
    {
        using var zip = ZipFile.Open(Path.Combine(folder, "Images-v9.9.9-win-x64.zip"), ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("Images.exe").Open()))
            writer.Write("exe");
        if (withGhostscript)
        {
            using var writer = new StreamWriter(zip.CreateEntry("Codecs/Ghostscript/bin/gsdll64.dll").Open());
            writer.Write("dll");
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        var root = RepositoryRoot();
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // A PowerShell 7 parent leaves its own PSModulePath behind, and Windows PowerShell 5.1 then
        // can't load Microsoft.PowerShell.Utility (Get-FileHash and the rest); let it use its own.
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root, "scripts", "Test-GhostscriptSourceArchive.ps1"), "-RepositoryRoot", root })
            start.ArgumentList.Add(argument);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start PowerShell.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }
}
