using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace Images.Tests;

/// <summary>
/// The release carries LICENSE, NOTICE and THIRD-PARTY-NOTICES.txt at its root, the last one written
/// at publish time by <c>scripts\New-ThirdPartyNotices.ps1</c>, and the gate's
/// <c>scripts\Test-PackageContents.ps1</c> refuses a package without them. These run both scripts on
/// made-up package folders and ZIPs, and check the build, installer and About window wiring.
/// </summary>
public sealed class ReleasePackageNoticeTests
{
    private static readonly string[] RequiredFiles = ["LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.txt"];

    [Fact]
    public async Task NoticesGenerator_NamesEveryShippedPackage_ThePacks_AndTheImageMagickNotice()
    {
        using var temp = TestDirectory.Create();
        var package = Directory.CreateDirectory(Path.Combine(temp.Path, "publish")).FullName;
        File.WriteAllText(Path.Combine(package, "Images.exe"), "exe");
        Directory.CreateDirectory(Path.Combine(package, "Codecs", "JpegTran"));
        File.WriteAllText(Path.Combine(package, "Codecs", "JpegTran", "readme.txt"), "stand-in");

        var result = await RunScriptAsync("New-ThirdPartyNotices.ps1", "-PackageDir", package);

        Assert.True(result.ExitCode == 0, result.Output);
        var notices = File.ReadAllText(Path.Combine(package, "THIRD-PARTY-NOTICES.txt"));
        foreach (var (id, version) in ShippedPackages())
            Assert.Contains($"{id} {version} - ", notices, StringComparison.Ordinal);
        Assert.Contains("Codecs\\JpegTran ", notices, StringComparison.Ordinal);
        Assert.Contains("[ ImageMagick ", notices, StringComparison.Ordinal);
        Assert.Contains("Permission is hereby granted", notices, StringComparison.Ordinal);
        Assert.Contains("Apache License", notices, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoticesGenerator_StopsOnACodecsFolderItHasNoEntryFor()
    {
        using var temp = TestDirectory.Create();
        var package = Directory.CreateDirectory(Path.Combine(temp.Path, "publish")).FullName;
        Directory.CreateDirectory(Path.Combine(package, "Codecs", "Mystery"));
        File.WriteAllText(Path.Combine(package, "Codecs", "Mystery", "mystery.dll"), "dll");

        var result = await RunScriptAsync("New-ThirdPartyNotices.ps1", "-PackageDir", package);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Codecs\\Mystery", result.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(package, "THIRD-PARTY-NOTICES.txt")));
    }

    [Theory]
    [InlineData("LICENSE")]
    [InlineData("NOTICE")]
    [InlineData("THIRD-PARTY-NOTICES.txt")]
    public async Task PackageCheck_FailsAFolderMissingARequiredFile(string missing)
    {
        using var temp = TestDirectory.Create();
        var package = WritePackageFolder(temp.Path, RequiredFiles.Where(name => name != missing));

        var result = await RunScriptAsync("Test-PackageContents.ps1", "-PackagePath", package);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"{missing} is missing", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageCheck_FailsAZipMissingTheNotices_AndPassesACompleteOne()
    {
        using var temp = TestDirectory.Create();
        var incomplete = WritePackageZip(Path.Combine(temp.Path, "incomplete.zip"), ["LICENSE", "NOTICE"]);
        var complete = WritePackageZip(Path.Combine(temp.Path, "complete.zip"), RequiredFiles);

        var failed = await RunScriptAsync("Test-PackageContents.ps1", "-PackagePath", incomplete);
        var passed = await RunScriptAsync("Test-PackageContents.ps1", "-PackagePath", complete);

        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("THIRD-PARTY-NOTICES.txt is missing", failed.Output, StringComparison.Ordinal);
        Assert.True(passed.ExitCode == 0, passed.Output);
    }

    [Fact]
    public async Task PackageCheck_FailsAZipWhoseFilesSitAtItsTop()
    {
        using var temp = TestDirectory.Create();
        var flat = WritePackageZip(Path.Combine(temp.Path, "flat.zip"), RequiredFiles, topFolder: "");

        var result = await RunScriptAsync("Test-PackageContents.ps1", "-PackagePath", flat);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("must hold one folder named Images-v<version>-win-x64", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageCheck_FailsAPackFolderTheNoticesDoNotName()
    {
        using var temp = TestDirectory.Create();
        var package = WritePackageFolder(temp.Path, RequiredFiles);
        Directory.CreateDirectory(Path.Combine(package, "Codecs", "Ghostscript", "bin"));
        File.WriteAllText(Path.Combine(package, "Codecs", "Ghostscript", "bin", "gsdll64.dll"), "dll");

        var result = await RunScriptAsync("Test-PackageContents.ps1", "-PackagePath", package);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("no entry for Codecs\\Ghostscript", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildInstallerAndGate_CarryAndCheckTheThreeFiles()
    {
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var project = XDocument.Load(Path.Combine(root, "src", "Images", "Images.csproj"));
        foreach (var name in new[] { "LICENSE", "NOTICE" })
        {
            var item = project.Descendants("None").Single(element => (string?)element.Attribute("Link") == name);
            Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToPublishDirectory"));
        }

        var target = project.Descendants("Target").Single(element => (string?)element.Attribute("Name") == "WriteThirdPartyNotices");
        Assert.Equal("Publish", (string?)target.Attribute("AfterTargets"));
        Assert.Contains("New-ThirdPartyNotices.ps1", target.ToString(), StringComparison.Ordinal);

        var installer = InstallerScript.Load().Text;
        foreach (var name in RequiredFiles)
            Assert.Contains($"Source: \"..\\publish\\{name}\"; DestDir: \"{{app}}\"", installer, StringComparison.Ordinal);

        var readiness = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseReadiness.ps1"));
        Assert.Contains("Test-PackageContents.ps1", readiness, StringComparison.Ordinal);
        Assert.Contains("Assert-PackageContents -Path $releaseZip", readiness, StringComparison.Ordinal);
        Assert.Contains("Assert-PackageContents -Path $outputDir", readiness, StringComparison.Ordinal);
    }

    [Fact]
    public void AboutWindow_OffersTheThreeFiles_WhichSitBesideTheApp()
    {
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var xaml = XDocument.Load(Path.Combine(root, "src", "Images", "AboutWindow.xaml"));
        var tags = xaml.Descendants()
            .Where(element => (string?)element.Attribute("Click") == "NoticeFileButton_Click")
            .Select(element => (string?)element.Attribute("Tag"))
            .ToArray();

        Assert.Equal(RequiredFiles, tags);
        Assert.True(File.Exists(AboutWindow.NoticeFilePath("LICENSE")));
        Assert.True(File.Exists(AboutWindow.NoticeFilePath("NOTICE")));
    }

    /// <summary>The packages the lock files ship: every one but project references and build-time-only packages.</summary>
    private static IEnumerable<(string Id, string Version)> ShippedPackages()
    {
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in new[] { "Images", "Images.ScriptHost", "Images.FilterHost" })
        {
            using var lockFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", project, "packages.lock.json")));
            foreach (var framework in lockFile.RootElement.GetProperty("dependencies").EnumerateObject())
            {
                foreach (var dependency in framework.Value.EnumerateObject())
                {
                    if (dependency.Value.GetProperty("type").GetString() == "Project") continue;
                    var version = dependency.Value.GetProperty("resolved").GetString()!;
                    if (!seen.Add($"{dependency.Name}/{version}")) continue;

                    var nuspec = XDocument.Load(Path.Combine(nugetRoot, dependency.Name.ToLowerInvariant(), version.ToLowerInvariant(), dependency.Name.ToLowerInvariant() + ".nuspec"));
                    var buildOnly = nuspec.Descendants().Any(element => element.Name.LocalName == "developmentDependency" && element.Value.Trim() == "true");
                    if (!buildOnly) yield return (dependency.Name, version);
                }
            }
        }
    }

    private static string WritePackageFolder(string parent, IEnumerable<string> rootFiles)
    {
        var package = Directory.CreateDirectory(Path.Combine(parent, "publish")).FullName;
        File.WriteAllText(Path.Combine(package, "Images.exe"), "exe");
        foreach (var name in rootFiles)
            File.WriteAllText(Path.Combine(package, name), name);
        return package;
    }

    private static string WritePackageZip(string path, IEnumerable<string> rootFiles, string topFolder = "Images-v1.0.0-win-x64/")
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in rootFiles.Prepend("Images.exe"))
        {
            using var writer = new StreamWriter(zip.CreateEntry(topFolder + name).Open());
            writer.Write(name);
        }

        return path;
    }

    private static Task<EncoderBundleScriptTests.ProcessResult> RunScriptAsync(string script, params string[] arguments)
        => EncoderBundleScriptTests.RunPowerShellAsync(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", script), arguments);
}
