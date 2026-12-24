using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Images.Tests;

public sealed class EncoderBundleScriptTests
{
    [Fact]
    public async Task VerifyOnly_FailsWhenAStagedEncoderDoesNotMatchItsPin()
    {
        using var temp = TestDirectory.Create();
        var bundle = Directory.CreateDirectory(Path.Combine(temp.Path, "Encoders")).FullName;
        await File.WriteAllTextAsync(Path.Combine(bundle, "oxipng.exe"), "not the pinned oxipng");

        var result = await RunScriptAsync("-VerifyOnly", "-Destination", bundle);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("does not match the pinned oxipng", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyOnly_PassesWhenNothingIsStaged_ButRequireAllFails()
    {
        using var temp = TestDirectory.Create();
        var bundle = Path.Combine(temp.Path, "Encoders");

        var optional = await RunScriptAsync("-VerifyOnly", "-Destination", bundle);
        var required = await RunScriptAsync("-VerifyOnly", "-RequireAll", "-Destination", bundle);

        Assert.Equal(0, optional.ExitCode);
        Assert.Contains("oxipng: not staged", optional.Output, StringComparison.Ordinal);
        Assert.NotEqual(0, required.ExitCode);
        Assert.Contains("not staged", required.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyOnly_PassesForAnEncoderAndLicenceThatMatchTheirPins()
    {
        using var temp = TestDirectory.Create();
        var bundle = Directory.CreateDirectory(Path.Combine(temp.Path, "Encoders")).FullName;
        var exe = Path.Combine(bundle, "oxipng.exe");
        var license = Path.Combine(bundle, "LICENSE.oxipng.txt");
        await File.WriteAllTextAsync(exe, "pinned test oxipng");
        await File.WriteAllTextAsync(license, "MIT licence text");
        var pins = await WritePinsAsync(temp.Path, ExportEncoderRuntimeTests.Sha256Of(exe), ExportEncoderRuntimeTests.Sha256Of(license));

        var result = await RunScriptAsync("-VerifyOnly", "-RequireAll", "-PinsPath", pins, "-Destination", bundle);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("oxipng 10.2.1: staged, SHA-256 matches the pin", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyOnly_FailsWhenAStagedEncoderLostItsLicenceFile()
    {
        using var temp = TestDirectory.Create();
        var bundle = Directory.CreateDirectory(Path.Combine(temp.Path, "Encoders")).FullName;
        var exe = Path.Combine(bundle, "oxipng.exe");
        await File.WriteAllTextAsync(exe, "pinned test oxipng");
        var pins = await WritePinsAsync(temp.Path, ExportEncoderRuntimeTests.Sha256Of(exe), new string('0', 64));

        var result = await RunScriptAsync("-VerifyOnly", "-PinsPath", pins, "-Destination", bundle);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("LICENSE.oxipng.txt", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseReadiness_ChecksStagedAndPublishedEncodersAgainstTheirPins()
    {
        var readiness = File.ReadAllText(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Test-ReleaseReadiness.ps1"));

        Assert.Contains("Prepare-EncoderBundle.ps1", readiness, StringComparison.Ordinal);
        Assert.Contains("-VerifyOnly", readiness, StringComparison.Ordinal);
        Assert.Contains(@"src\Images\Codecs\Encoders\encoders.json", readiness, StringComparison.Ordinal);
        Assert.Contains(@"Codecs\Encoders", readiness, StringComparison.Ordinal);
        Assert.Contains("RequireEncoders", readiness, StringComparison.Ordinal);
    }

    [Fact]
    public void Sbom_ListsStagedEncodersFromTheirPins()
    {
        var sbom = File.ReadAllText(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "New-Sbom.ps1"));

        Assert.Contains(@"src\Images\Codecs\Encoders\encoders.json", sbom, StringComparison.Ordinal);
        Assert.Contains("executableSha256", sbom, StringComparison.Ordinal);
        Assert.Contains("purl", sbom, StringComparison.Ordinal);
    }

    [Fact]
    public void Notice_NamesEveryPinnedEncoderAndItsLicence()
    {
        var notice = File.ReadAllText(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "NOTICE"));

        foreach (var pin in Images.Services.ExportEncoderRuntime.Pins)
        {
            Assert.Contains($"{pin.Name} {pin.Version}", notice, StringComparison.Ordinal);
            Assert.Contains(pin.License, notice, StringComparison.Ordinal);
        }
    }

    private static async Task<string> WritePinsAsync(string folder, string exeSha256, string licenseSha256)
    {
        var path = Path.Combine(folder, "encoders.json");
        var pins = new
        {
            encoders = new[]
            {
                new
                {
                    name = "oxipng",
                    format = "PNG",
                    extension = ".png",
                    version = "10.2.1",
                    license = "MIT",
                    executable = "oxipng.exe",
                    executableSha256 = exeSha256,
                    versionArgument = "--version",
                    licenseFiles = new[] { new { stagedAs = "LICENSE.oxipng.txt", sha256 = licenseSha256 } },
                },
            },
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(pins));
        return path;
    }

    private static async Task<ProcessResult> RunScriptAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Prepare-EncoderBundle.ps1"));
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await outputTask + await errorTask);
    }

    private sealed record ProcessResult(int ExitCode, string Output);
}
