using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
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

    [Theory]
    [InlineData("oxipng", "LICENSE.oxipng.txt", "LICENSE.oxipng.libdeflate.txt", "LICENSE.oxipng.libdeflate-sys.txt",
        "LICENSE.oxipng.libdeflater.txt", "LICENSE.oxipng.zopfli.txt",
        "LICENSE.oxipng.anstream.txt", "LICENSE.oxipng.anstyle.txt", "LICENSE.oxipng.anstyle-parse.txt",
        "LICENSE.oxipng.anstyle-query.txt", "LICENSE.oxipng.anstyle-wincon.txt", "LICENSE.oxipng.bumpalo.txt",
        "LICENSE.oxipng.bytemuck.txt", "LICENSE.oxipng.clap.txt", "LICENSE.oxipng.clap_builder.txt",
        "LICENSE.oxipng.clap_lex.txt", "LICENSE.oxipng.colorchoice.txt", "LICENSE.oxipng.crossbeam-deque.txt",
        "LICENSE.oxipng.crossbeam-epoch.txt", "LICENSE.oxipng.crossbeam-utils.txt", "LICENSE.oxipng.either.txt",
        "LICENSE.oxipng.env_filter.txt", "LICENSE.oxipng.env_logger.txt", "LICENSE.oxipng.equivalent.txt",
        "LICENSE.oxipng.glob.txt", "LICENSE.oxipng.hashbrown.txt", "LICENSE.oxipng.indexmap.txt",
        "LICENSE.oxipng.is_terminal_polyfill.txt", "LICENSE.oxipng.log.txt", "LICENSE.oxipng.once_cell_polyfill.txt",
        "LICENSE.oxipng.parse-size.txt", "LICENSE.oxipng.rayon.txt", "LICENSE.oxipng.rayon-core.txt",
        "LICENSE.oxipng.rgb.txt", "LICENSE.oxipng.rustc-hash.txt", "LICENSE.oxipng.simd-adler32.txt",
        "LICENSE.oxipng.strsim.txt", "LICENSE.oxipng.terminal_size.txt", "LICENSE.oxipng.utf8parse.txt",
        "LICENSE.oxipng.windows-link.txt", "LICENSE.oxipng.windows-sys.txt", "LICENSE.oxipng.rust-std.txt")]
    [InlineData("cwebp", "LICENSE.libwebp.txt")]
    [InlineData("avifenc", "LICENSE.libavif.txt", "LICENSE.avifenc.aom.txt", "PATENTS.avifenc.aom.txt", "LICENSE.avifenc.dav1d.txt",
        "LICENSE.avifenc.libjpeg-turbo.txt", "README.avifenc.libjpeg-turbo.ijg.txt", "LICENSE.avifenc.libpng.txt",
        "LICENSE.avifenc.zlib.txt", "LICENSE.avifenc.libsharpyuv.txt")]
    public void Pins_StageTheLicenceOfEveryLibraryAnEncoderLinks(string encoder, params string[] stagedAs)
    {
        var pin = TrackedPins().Single(item => item.GetProperty("name").GetString() == encoder);
        var licences = pin.GetProperty("licenseFiles").EnumerateArray().ToList();

        Assert.Equal(stagedAs, licences.Select(licence => licence.GetProperty("stagedAs").GetString()));
        Assert.All(licences, licence =>
        {
            Assert.StartsWith("https://", licence.GetProperty("artifact").GetString(), StringComparison.Ordinal);
            Assert.Matches("^[0-9a-f]{64}$", licence.GetProperty("artifactSha256").GetString());
            Assert.Matches("^[0-9a-f]{64}$", licence.GetProperty("sha256").GetString());
        });
    }

    [Fact]
    public void Pins_StageEachLicenceUnderItsOwnName_AndAvifencDoesNotClaimLibxml2()
    {
        var pins = TrackedPins();
        var names = pins.SelectMany(pin => pin.GetProperty("licenseFiles").EnumerateArray())
            .Select(licence => licence.GetProperty("stagedAs").GetString())
            .ToList();
        var avifenc = pins.Single(pin => pin.GetProperty("name").GetString() == "avifenc").GetProperty("links").GetString();

        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain("libxml2", avifenc, StringComparison.Ordinal);
        foreach (var library in new[] { "aom 3.14.1", "dav1d 1.5.3", "libyuv", "libsharpyuv", "libjpeg-turbo 3.1.4.1", "libpng 1.6.58", "zlib 1.3.2" })
            Assert.Contains(library, avifenc, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage_TakesTheEncoderAndItsLicencesOutOfTarArchivesAndPlainFiles()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var bundle = Path.Combine(temp.Path, "Encoders");
        var exe = "pinned test oxipng"u8.ToArray();
        var licence = "zopfli Apache-2.0 licence"u8.ToArray();
        var plainLicence = "Rust MIT licence"u8.ToArray();
        // Archives found through -Source are matched by hash, so their names say nothing about their format.
        var release = Path.Combine(source, "release.download");
        var crate = Path.Combine(source, "zopfli-0.8.3.crate");
        WriteTarGz(release, "oxipng-10.2.1/oxipng.exe", exe);
        WriteTarGz(crate, "zopfli-0.8.3/COPYING", licence);
        // A pin without pathInArtifact names a download that is the licence text itself.
        var plain = Path.Combine(source, "LICENSE-MIT");
        await File.WriteAllBytesAsync(plain, plainLicence);
        var pins = Path.Combine(temp.Path, "encoders.json");
        await File.WriteAllTextAsync(pins, JsonSerializer.Serialize(new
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
                    artifact = "https://example.invalid/oxipng.tar.gz",
                    artifactSha256 = ExportEncoderRuntimeTests.Sha256Of(release),
                    executable = "oxipng.exe",
                    executableInArtifact = "oxipng-10.2.1/oxipng.exe",
                    executableSha256 = Sha256(exe),
                    versionArgument = "--version",
                    licenseFiles = new object[]
                    {
                        new
                        {
                            artifact = "https://example.invalid/zopfli-0.8.3.crate",
                            artifactSha256 = ExportEncoderRuntimeTests.Sha256Of(crate),
                            pathInArtifact = "zopfli-0.8.3/COPYING",
                            stagedAs = "LICENSE.oxipng.zopfli.txt",
                            sha256 = Sha256(licence),
                        },
                        new
                        {
                            artifact = "https://example.invalid/LICENSE-MIT",
                            artifactSha256 = Sha256(plainLicence),
                            stagedAs = "LICENSE.oxipng.rust-std.txt",
                            sha256 = Sha256(plainLicence),
                        },
                    },
                },
            },
        }));

        var result = await RunScriptAsync("-Source", source, "-PinsPath", pins, "-Destination", bundle);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Equal(exe, await File.ReadAllBytesAsync(Path.Combine(bundle, "oxipng.exe")));
        Assert.Equal(licence, await File.ReadAllBytesAsync(Path.Combine(bundle, "LICENSE.oxipng.zopfli.txt")));
        Assert.Equal(plainLicence, await File.ReadAllBytesAsync(Path.Combine(bundle, "LICENSE.oxipng.rust-std.txt")));
        var provenance = await File.ReadAllTextAsync(Path.Combine(bundle, "PROVENANCE.md"));
        Assert.Contains("`LICENSE.oxipng.rust-std.txt` from https://example.invalid/LICENSE-MIT (SHA-256", provenance, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReleaseDiagnostics_ChecksEachEncoderLine_AndRequireEncodersPassesOnlyWhenAllAreStaged()
    {
        using var temp = TestDirectory.Create();
        // The test output holds Images.exe, with whatever encoders the build copied beside it.
        var app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var encoders = Images.Services.ExportEncoderRuntime.InspectAll(readVersions: false);

        var result = await RunPowerShellAsync(
            Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Test-ReleaseDiagnostics.ps1"),
            "-PortableDir", app, "-LogDir", temp.Path, "-RequireEncoders");

        if (encoders.All(encoder => encoder.Available))
        {
            Assert.True(result.ExitCode == 0, result.Output);
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("available for", result.Output, StringComparison.Ordinal);
        }
        var codecReport = await File.ReadAllTextAsync(Path.Combine(temp.Path, "portable-codec-report.txt"));
        foreach (var encoder in encoders)
            Assert.Contains($"- {encoder.Pin.Name}: {encoder.StateText}", codecReport, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleaseReadiness_PassesRequireEncodersToTheDiagnostics()
    {
        var readiness = File.ReadAllText(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Test-ReleaseReadiness.ps1"));

        Assert.Contains("$diagnosticsArgs[\"RequireEncoders\"] = $true", readiness, StringComparison.Ordinal);
    }

    private static List<JsonElement> TrackedPins()
    {
        var json = File.ReadAllText(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "src", "Images", "Codecs", "Encoders", "encoders.json"));
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("encoders").EnumerateArray().Select(pin => pin.Clone()).ToList();
    }

    private static void WriteTarGz(string path, string entryName, byte[] contents)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Ustar);
        tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(contents) });
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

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

    private static Task<ProcessResult> RunScriptAsync(params string[] arguments)
        => RunPowerShellAsync(Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts", "Prepare-EncoderBundle.ps1"), arguments);

    internal static async Task<ProcessResult> RunPowerShellAsync(string script, params string[] arguments)
    {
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
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await outputTask + await errorTask);
    }

    internal sealed record ProcessResult(int ExitCode, string Output);
}
