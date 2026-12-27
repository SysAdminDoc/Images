using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Images.Services;

namespace Images.Tests;

/// <summary>
/// Every release carries the pinned export encoders and quality scores: the readiness gate requires
/// them whenever it is given a package, the SBOM and provenance generator refuses to write a release
/// SBOM without them, and a portable copy holding the bundle offers best-of export.
/// </summary>
public sealed class ReleaseEncoderRequirementTests
{
    [Fact]
    public void ReleaseGate_RequiresTheEncodersWheneverItChecksAPackage()
    {
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var readiness = File.ReadAllText(Path.Combine(root, "scripts", "Test-ReleaseReadiness.ps1"));
        var checklist = File.ReadAllText(Path.Combine(root, "docs", "release-checklist.md"));

        Assert.Contains("[switch]$AllowMissingEncoders", readiness, StringComparison.Ordinal);
        Assert.Contains("if ($isReleaseRun -and -not $AllowMissingEncoders) {", readiness, StringComparison.Ordinal);
        Assert.Contains("$RequireEncoders = [switch]$true", readiness, StringComparison.Ordinal);
        Assert.True(
            readiness.IndexOf("$RequireEncoders = [switch]$true", StringComparison.Ordinal)
                < readiness.IndexOf("-RequireAll:$RequireEncoders", StringComparison.Ordinal),
            "The release-run default has to be set before the first encoder check.");
        Assert.Contains("& $sbomScript -RepositoryRoot $RepositoryRoot -OutputDir $sbomOutputDir -RequireEncoders:$RequireEncoders", readiness, StringComparison.Ordinal);

        var gateCommand = checklist.Split('\n').Single(line => line.Contains(@"scripts\Test-ReleaseReadiness.ps1 -Version", StringComparison.Ordinal));
        Assert.Contains("-PortableDir", gateCommand, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowMissingEncoders", gateCommand, StringComparison.Ordinal);
        Assert.Contains(@"scripts\Prepare-EncoderBundle.ps1 -Force", checklist, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReleaseSbom_StopsWhenAPinnedEncoderIsNotStaged_BeforeTheSbomToolRuns()
    {
        using var temp = TestDirectory.Create();
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var encoders = Directory.CreateDirectory(Path.Combine(temp.Path, "src", "Images", "Codecs", "Encoders")).FullName;
        File.Copy(Path.Combine(root, "src", "Images", "Images.csproj"), Path.Combine(temp.Path, "src", "Images", "Images.csproj"));
        File.Copy(Path.Combine(root, "src", "Images", "Codecs", "Encoders", "encoders.json"), Path.Combine(encoders, "encoders.json"));
        File.WriteAllText(Path.Combine(encoders, "oxipng.exe"), "staged");

        var release = await RunSbomAsync(temp.Path, "-RequireEncoders");
        var development = await RunSbomAsync(temp.Path);

        Assert.NotEqual(0, release.ExitCode);
        Assert.Contains("cwebp, avifenc, cjxl, ssimulacra2, butteraugli_main", Flatten(release.Output), StringComparison.Ordinal);
        Assert.Contains(@"scripts\Prepare-EncoderBundle.ps1 -Force", Flatten(release.Output), StringComparison.Ordinal);
        Assert.DoesNotContain("tool manifest", Flatten(release.Output), StringComparison.OrdinalIgnoreCase);
        // Without -RequireEncoders it goes on and stops only at the SBOM tool, which this folder lacks.
        Assert.NotEqual(0, development.ExitCode);
        Assert.Contains("Local tool manifest not found", Flatten(development.Output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StagingCheck_SaysHowToStageWhatIsMissing()
    {
        using var temp = TestDirectory.Create();

        var result = await EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Prepare-EncoderBundle.ps1"),
            "-VerifyOnly", "-RequireAll", "-Destination", Path.Combine(temp.Path, "Encoders"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ssimulacra2", Flatten(result.Output), StringComparison.Ordinal);
        Assert.Contains(@"scripts\Prepare-EncoderBundle.ps1 -Force", Flatten(result.Output), StringComparison.Ordinal);
    }

    [Fact]
    public void FreshPortableCopy_WithTheStagedBundle_OffersBestOf()
    {
        var staged = Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "Codecs", "Encoders");
        using var pins = JsonDocument.Parse(File.ReadAllText(Path.Combine(staged, "encoders.json")));
        var missing = pins.RootElement.GetProperty("encoders").EnumerateArray()
            .Concat(pins.RootElement.GetProperty("metrics").EnumerateArray())
            .Select(pin => pin.GetProperty("executable").GetString()!)
            .Where(executable => !File.Exists(Path.Combine(staged, executable)))
            .ToArray();
        Assert.SkipWhen(missing.Length > 0, $"Not every pinned encoder is staged here ({string.Join(", ", missing)}); run scripts\\Prepare-EncoderBundle.ps1 -Force.");

        using var temp = TestDirectory.Create();
        var portable = Path.Combine(temp.Path, "Images");
        var bundle = Directory.CreateDirectory(Path.Combine(portable, "Codecs", "Encoders")).FullName;
        foreach (var file in Directory.EnumerateFiles(staged))
            File.Copy(file, Path.Combine(bundle, Path.GetFileName(file)));

        Assert.True(BestOfExport.IsAvailable(portable));
    }

    /// <summary>Windows PowerShell wraps a thrown message at word boundaries; this joins it up again.</summary>
    private static string Flatten(string output) => Regex.Replace(output, @"\s+", " ");

    private static Task<EncoderBundleScriptTests.ProcessResult> RunSbomAsync(string repositoryRoot, params string[] extra)
        => EncoderBundleScriptTests.RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "New-Sbom.ps1"),
            ["-RepositoryRoot", repositoryRoot, "-OutputDir", Path.Combine(repositoryRoot, "out"), .. extra]);
}
