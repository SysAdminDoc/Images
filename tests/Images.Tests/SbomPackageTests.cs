using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Images.Tests;

/// <summary>
/// The release SBOM describes the package it ships with: <c>scripts\New-Sbom.ps1 -PackageDir</c> lists
/// every native binary in the folder with its SHA-256 and where it comes from (the e_sqlite3.dll that
/// ships is SourceGear.sqlite3's SQLite 3.55.0, not the SQLite package it replaces), and the gate's
/// <c>scripts\Test-SbomMatchesPackage.ps1</c> fails when the two differ.
/// </summary>
public sealed class SbomPackageTests
{
    private const string ShippedSqlite = "3.55.0";
    private const string ShadowedSqlite = "3.53.4";

    [Fact]
    public async Task Sbom_ListsTheShippedSqliteDll_AndMarksTheReplacedPackageNotShipped()
    {
        using var temp = TestDirectory.Create();
        var package = WritePackage(temp.Path);

        var result = await RunSbomAsync(temp.Path, package);

        Assert.True(result.ExitCode == 0, result.Output);
        using var sbom = JsonDocument.Parse(File.ReadAllText(SbomPath(temp.Path)));
        var components = sbom.RootElement.GetProperty("components").EnumerateArray().ToArray();

        var sqlite = components.Single(component => Text(component, "type") == "file" && Text(component, "name") == "e_sqlite3.dll");
        Assert.Equal(ShippedSqlite, Text(sqlite, "version"));
        Assert.Equal($"pkg:nuget/SourceGear.sqlite3@{ShippedSqlite}", Text(sqlite, "purl"));
        Assert.Contains($":sqlite:sqlite:{ShippedSqlite}:", Text(sqlite, "cpe"), StringComparison.Ordinal);
        Assert.Equal(Sha256(Path.Combine(package, "e_sqlite3.dll")), sqlite.GetProperty("hashes")[0].GetProperty("content").GetString());

        var apphost = components.Single(component => Text(component, "type") == "file" && Text(component, "name") == "Images.exe");
        Assert.Equal(ProjectVersion(), Text(apphost, "version"));

        var replaced = components.Single(component => Text(component, "purl") == $"pkg:nuget/SQLite@{ShadowedSqlite}");
        Assert.Equal("excluded", Text(replaced, "scope"));
        var shipped = components.Single(component => Text(component, "purl") == $"pkg:nuget/SourceGear.sqlite3@{ShippedSqlite}" && Text(component, "type") != "file");
        Assert.NotEqual("excluded", Text(shipped, "scope"));
    }

    [Fact]
    public async Task Sbom_StopsOnANativeBinaryItCannotName()
    {
        using var temp = TestDirectory.Create();
        var package = WritePackage(temp.Path);
        Directory.CreateDirectory(Path.Combine(package, "Codecs", "Mystery"));
        File.WriteAllText(Path.Combine(package, "Codecs", "Mystery", "mystery.dll"), "not a .NET assembly");

        var result = await RunSbomAsync(temp.Path, package);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(@"Codecs\Mystery\mystery.dll", Flatten(result.Output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SbomCheck_PassesTheMatchingPackage_AndFailsEachDifference()
    {
        using var temp = TestDirectory.Create();
        var package = WritePackage(temp.Path);
        var generated = await RunSbomAsync(temp.Path, package);
        Assert.True(generated.ExitCode == 0, generated.Output);

        var matching = await RunCheckAsync(temp.Path, package);
        File.WriteAllText(Path.Combine(package, "extra.dll"), "not in the SBOM");
        var extra = await RunCheckAsync(temp.Path, package);
        File.Delete(Path.Combine(package, "extra.dll"));
        File.WriteAllText(Path.Combine(package, "Images.exe"), "a different apphost");
        var changed = await RunCheckAsync(temp.Path, package);
        File.Delete(Path.Combine(package, "e_sqlite3.dll"));
        var missing = await RunCheckAsync(temp.Path, package);

        Assert.True(matching.ExitCode == 0, matching.Output);
        Assert.NotEqual(0, extra.ExitCode);
        Assert.Contains("extra.dll is in the package but not in the SBOM", extra.Output, StringComparison.Ordinal);
        Assert.NotEqual(0, changed.ExitCode);
        Assert.Contains("Images.exe has SHA-256", changed.Output, StringComparison.Ordinal);
        Assert.NotEqual(0, missing.ExitCode);
        Assert.Contains("The SBOM lists e_sqlite3.dll", missing.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseGate_HoldsSqliteTo3550_AndComparesTheSbomWithThePublishFolder()
    {
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var readiness = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseReadiness.ps1"));

        Assert.Contains("$minimum = [Version]\"3.55.0\"", readiness, StringComparison.Ordinal);
        Assert.DoesNotContain("[Version]\"3.53.2\"", readiness, StringComparison.Ordinal);
        Assert.Contains("-RequireEncoders:$RequireEncoders @sbomPackageArgs", readiness, StringComparison.Ordinal);
        Assert.Contains("Test-SbomMatchesPackage.ps1", readiness, StringComparison.Ordinal);

        var project = XDocument.Load(Path.Combine(root, "src", "Images", "Images.csproj"));
        var pin = project.Descendants("PackageReference").Single(element => (string?)element.Attribute("Include") == "SourceGear.sqlite3");
        Assert.True(Version.Parse((string)pin.Attribute("Version")!) >= Version.Parse(ShippedSqlite));
    }

    /// <summary>A package folder holding the e_sqlite3.dll that ships and a stand-in apphost.</summary>
    private static string WritePackage(string parent)
    {
        var package = Directory.CreateDirectory(Path.Combine(parent, "publish")).FullName;
        File.Copy(
            Path.Combine(NuGetRoot(), "sourcegear.sqlite3", ShippedSqlite, "runtimes", "win-x64", "native", "e_sqlite3.dll"),
            Path.Combine(package, "e_sqlite3.dll"));
        File.WriteAllText(Path.Combine(package, "Images.exe"), "stand-in apphost");

        // The NuGet half of the SBOM, as dotnet-CycloneDX writes it, cut down to the two SQLite packages.
        var bom = new
        {
            bomFormat = "CycloneDX",
            specVersion = "1.6",
            metadata = new { component = new { type = "application", name = "Images" } },
            components = new[]
            {
                new { type = "library", name = "SourceGear.sqlite3", version = ShippedSqlite, purl = $"pkg:nuget/SourceGear.sqlite3@{ShippedSqlite}" },
                new { type = "library", name = "SQLite", version = ShadowedSqlite, purl = $"pkg:nuget/SQLite@{ShadowedSqlite}" },
            },
        };
        File.WriteAllText(Path.Combine(parent, "nuget-bom.json"), JsonSerializer.Serialize(bom));
        return package;
    }

    private static string NuGetRoot()
        => Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private static string ProjectVersion()
    {
        var project = XDocument.Load(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "Images.csproj"));
        return project.Descendants("Version").First().Value.Trim();
    }

    private static string SbomPath(string parent) => Path.Combine(parent, "out", $"Images-v{ProjectVersion()}-sbom.cdx.json");

    private static string Text(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    /// <summary>Windows PowerShell wraps a thrown message at word boundaries; this joins it up again.</summary>
    private static string Flatten(string output) => Regex.Replace(output, @"\s+", " ");

    private static Task<EncoderBundleScriptTests.ProcessResult> RunSbomAsync(string parent, string package)
        => EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "New-Sbom.ps1"),
            "-OutputDir", Path.Combine(parent, "out"),
            "-PackageDir", package,
            "-NuGetBomFile", Path.Combine(parent, "nuget-bom.json"),
            "-NuGetPackageRoot", NuGetRoot());

    private static Task<EncoderBundleScriptTests.ProcessResult> RunCheckAsync(string parent, string package)
        => EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Test-SbomMatchesPackage.ps1"),
            "-SbomPath", SbomPath(parent),
            "-PackageDir", package);
}
