using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Images.Services;

namespace Images.Tests;

public sealed class ExportEncoderRuntimeTests
{
    [Fact]
    public void Pins_AreTheTrackedEncodersJsonForPngWebPAvifAndJxl()
    {
        var pins = ExportEncoderRuntime.Pins;

        Assert.Equal(["oxipng", "cwebp", "avifenc", "cjxl"], pins.Select(pin => pin.Name));
        Assert.Equal([".png", ".webp", ".avif", ".jxl"], pins.Select(pin => pin.Extension));
        Assert.All(pins, pin => Assert.Matches("^[0-9a-f]{64}$", pin.ExecutableSha256));

        using var tracked = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            RepositoryRoot(), "src", "Images", "Codecs", "Encoders", "encoders.json")));
        var trackedHashes = tracked.RootElement.GetProperty("encoders").EnumerateArray()
            .Select(encoder => encoder.GetProperty("executableSha256").GetString())
            .ToList();
        Assert.Equal(trackedHashes, pins.Select(pin => pin.ExecutableSha256));
    }

    [Fact]
    public void Pins_NameTheRuntimeAnEncoderNeeds()
    {
        const string visualCpp = "Microsoft Visual C++ 2015-2022 runtime (vcruntime140.dll)";
        var needs = ExportEncoderRuntime.Pins.ToDictionary(pin => pin.Kind, pin => pin.Needs);

        Assert.Equal(visualCpp, needs[ExportEncoderKind.Oxipng]);
        Assert.Equal(visualCpp, needs[ExportEncoderKind.Avifenc]);
        Assert.Null(needs[ExportEncoderKind.Cwebp]);
        Assert.Null(needs[ExportEncoderKind.Cjxl]);
    }

    [Theory]
    [InlineData(".png", ExportEncoderKind.Oxipng)]
    [InlineData(".PNG", ExportEncoderKind.Oxipng)]
    [InlineData(".webp", ExportEncoderKind.Cwebp)]
    [InlineData(".avif", ExportEncoderKind.Avifenc)]
    [InlineData(".jxl", ExportEncoderKind.Cjxl)]
    public void KindForExtension_MapsEachEncodedFormat(string extension, ExportEncoderKind expected)
        => Assert.Equal(expected, ExportEncoderRuntime.KindForExtension(extension));

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".tif")]
    [InlineData("")]
    [InlineData(null)]
    public void KindForExtension_LeavesOtherFormatsOnMagick(string? extension)
        => Assert.Null(ExportEncoderRuntime.KindForExtension(extension));

    [Fact]
    public void Inspect_WhenNotStaged_ReportsNotStagedAndStartsNothing()
    {
        using var temp = TestDirectory.Create();
        var versionRead = false;

        var status = ExportEncoderRuntime.Inspect(
            ExportEncoderKind.Cwebp,
            temp.Path,
            readVersion: true,
            versionReader: (_, _) =>
            {
                versionRead = true;
                return "should not run";
            });

        Assert.False(status.Available);
        Assert.Equal(ExportEncoderHashState.NotStaged, status.HashState);
        Assert.Null(status.ExecutablePath);
        Assert.False(versionRead);
    }

    [Fact]
    public void Inspect_WhenHashMatchesThePin_IsAvailableAndReadsVersion()
    {
        using var temp = TestDirectory.Create();
        var exe = StageFake(temp.Path, "oxipng.exe", "pinned oxipng bytes");
        var pins = new[] { PinFor(ExportEncoderKind.Oxipng, "oxipng.exe", Sha256Of(exe)) };
        string? versionArgument = null;

        var status = ExportEncoderRuntime.Inspect(
            ExportEncoderKind.Oxipng,
            temp.Path,
            readVersion: true,
            versionReader: (_, argument) =>
            {
                versionArgument = argument;
                return "oxipng 10.2.1";
            },
            pins: pins);

        Assert.True(status.Available);
        Assert.Equal(ExportEncoderHashState.Matches, status.HashState);
        Assert.Equal(exe, status.ExecutablePath);
        Assert.Equal(Sha256Of(exe), status.Sha256);
        Assert.Equal("oxipng 10.2.1", status.Version);
        Assert.Equal("--version", versionArgument);
    }

    [Fact]
    public void Inspect_WhenHashDiffersFromThePin_IsNotAvailableAndNeverRunsTheFile()
    {
        using var temp = TestDirectory.Create();
        var exe = StageFake(temp.Path, "avifenc.exe", "not the pinned avifenc");
        var versionRead = false;

        var status = ExportEncoderRuntime.Inspect(
            ExportEncoderKind.Avifenc,
            temp.Path,
            readVersion: true,
            versionReader: (_, _) =>
            {
                versionRead = true;
                return "should not run";
            });

        Assert.False(status.Available);
        Assert.Equal(ExportEncoderHashState.Mismatch, status.HashState);
        Assert.Equal(exe, status.ExecutablePath);
        Assert.Equal(Sha256Of(exe), status.Sha256);
        Assert.Null(status.Version);
        Assert.False(versionRead);
    }

    [Fact]
    public void Inspect_WhenAStagedFileChanges_HashesItAgain()
    {
        using var temp = TestDirectory.Create();
        var exe = StageFake(temp.Path, "cjxl.exe", "pinned cjxl");
        var pins = new[] { PinFor(ExportEncoderKind.Cjxl, "cjxl.exe", Sha256Of(exe)) };
        Assert.True(ExportEncoderRuntime.Inspect(ExportEncoderKind.Cjxl, temp.Path, readVersion: false, pins: pins).Available);

        File.WriteAllText(exe, "swapped after the first check");
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(1));

        var status = ExportEncoderRuntime.Inspect(ExportEncoderKind.Cjxl, temp.Path, readVersion: false, pins: pins);
        Assert.Equal(ExportEncoderHashState.Mismatch, status.HashState);
    }

    internal static string StageFake(string baseDirectory, string fileName, string contents)
    {
        var folder = Directory.CreateDirectory(Path.Combine(baseDirectory, "Codecs", "Encoders")).FullName;
        var path = Path.Combine(folder, fileName);
        File.WriteAllText(path, contents);
        return path;
    }

    internal static ExportEncoderPin PinFor(ExportEncoderKind kind, string executable, string sha256)
    {
        var real = ExportEncoderRuntime.Pins.First(pin => pin.Kind == kind);
        return real with { Executable = executable, ExecutableSha256 = sha256 };
    }

    internal static string Sha256Of(string path)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
