using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// Packs that builds use and releases hold back (the OpenSlide Lab Pack while CVE-2026-111130 is open,
/// the OpenImageIO sidecar, the Paranoid Mode WebAssembly runtime) never publish, the release gate's
/// <c>scripts\Test-PackageContents.ps1</c> fails a package that holds one, and the Lab Pack can still
/// be staged into an app folder by hand.
/// </summary>
public sealed class HeldPackReleaseTests
{
    private static readonly string[] NoticeFiles = ["LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.txt"];

    [Fact]
    public void OpenSlidePack_BuildsCopyIt_ButPublishingDoesNot()
    {
        var project = XDocument.Load(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "Images.csproj"));
        var item = project.Descendants("None").Single(element => (string?)element.Attribute("Include") == "Codecs\\OpenSlide\\**\\*");

        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToOutputDirectory"));
        Assert.Equal("Never", (string?)item.Attribute("CopyToPublishDirectory"));
    }

    [Theory]
    [InlineData("Codecs\\OpenSlide\\libopenslide-1.dll", "CVE-2026-111130")]
    [InlineData("Codecs\\OpenSlide\\licenses\\OpenSlide\\COPYING.LESSER", "CVE-2026-111130")]
    [InlineData("Codecs\\OpenImageIO\\oiiotool.exe", "OpenImageIO")]
    [InlineData("Codecs\\WasmDecoders\\webp.wasm", "WebAssembly")]
    [InlineData("wasmtime.dll", "Wasmtime")]
    public async Task PackageCheck_FailsAFolderHoldingAHeldPack(string heldFile, string reason)
    {
        using var temp = TestDirectory.Create();
        var package = WriteCompletePackage(temp.Path);
        var path = Path.Combine(package, heldFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "held");

        var result = await RunPackageCheckAsync(package);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"carries {heldFile}, ", result.Output, StringComparison.Ordinal);
        Assert.Contains("held out of releases", result.Output, StringComparison.Ordinal);
        Assert.Contains(reason, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageCheck_FailsAZipHoldingTheOpenSlidePack_AndPassesOneWithout()
    {
        using var temp = TestDirectory.Create();
        var held = WriteZip(Path.Combine(temp.Path, "held.zip"), [.. NoticeFiles, "Codecs/OpenSlide/libopenslide-1.dll"]);
        var clean = WriteZip(Path.Combine(temp.Path, "clean.zip"), NoticeFiles);

        var failed = await RunPackageCheckAsync(held);
        var passed = await RunPackageCheckAsync(clean);

        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("Codecs\\OpenSlide\\libopenslide-1.dll", failed.Output, StringComparison.Ordinal);
        Assert.True(passed.ExitCode == 0, passed.Output);
    }

    [Fact]
    public async Task OpenSlidePack_StagedByHandIntoAnAppFolder_LandsWhereTheViewerLooks()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "openslide-bin");
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        Directory.CreateDirectory(Path.Combine(source, "licenses", "OpenSlide"));
        var library = Path.Combine(source, "bin", "libopenslide-1.dll");
        File.WriteAllText(library, "stand-in library");
        File.WriteAllText(Path.Combine(source, "versions.json"), "{\"versions\":[]}");
        File.WriteAllText(Path.Combine(source, "licenses", "OpenSlide", "COPYING.LESSER"), "LGPL-2.1");
        var app = Path.Combine(temp.Path, "Images");
        var libraryHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(library)));

        var result = await EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Prepare-OpenSlideBundle.ps1"),
            "-Source", source,
            "-ExpectedLibrarySha256", libraryHash,
            "-Destination", Path.Combine(app, "Codecs", "OpenSlide"));

        Assert.True(result.ExitCode == 0, result.Output);
        var staged = OpenSlideLibrary.BundledPath(app);
        Assert.True(File.Exists(staged), result.Output);
        Assert.Equal(libraryHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(staged))));
        Assert.True(File.Exists(Path.Combine(app, "Codecs", "OpenSlide", "licenses", "OpenSlide", "COPYING.LESSER")));
    }

    private static string WriteCompletePackage(string parent)
    {
        var package = Directory.CreateDirectory(Path.Combine(parent, "publish")).FullName;
        File.WriteAllText(Path.Combine(package, "Images.exe"), "exe");
        foreach (var name in NoticeFiles)
            File.WriteAllText(Path.Combine(package, name), name);
        return package;
    }

    private static string WriteZip(string path, IEnumerable<string> entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in entries.Prepend("Images.exe"))
        {
            using var writer = new StreamWriter(zip.CreateEntry("Images-v1.0.0-win-x64/" + name).Open());
            writer.Write(name);
        }

        return path;
    }

    private static Task<EncoderBundleScriptTests.ProcessResult> RunPackageCheckAsync(string package)
        => EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Test-PackageContents.ps1"),
            "-PackagePath", package);
}
