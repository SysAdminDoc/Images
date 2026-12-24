using System.Text;
using Images.Services;

namespace Images.Tests;

public sealed class ExportEncoderSystemInfoTests
{
    [Fact]
    public void AppendExportEncoders_ReportsStateVersionAndHashForEachEncoder()
    {
        var oxipng = Pin(ExportEncoderKind.Oxipng);
        var cwebp = Pin(ExportEncoderKind.Cwebp);
        var avifenc = Pin(ExportEncoderKind.Avifenc);
        var cjxl = Pin(ExportEncoderKind.Cjxl);
        var wrongHash = new string('a', 64);
        var builder = new StringBuilder();

        CliReport.AppendExportEncoders(builder,
        [
            new ExportEncoderStatus(oxipng, @"C:\Images\Codecs\Encoders\oxipng.exe", ExportEncoderHashState.Matches, oxipng.ExecutableSha256, "oxipng 10.2.1"),
            new ExportEncoderStatus(cwebp, null, ExportEncoderHashState.NotStaged, null, null),
            new ExportEncoderStatus(avifenc, @"C:\Images\Codecs\Encoders\avifenc.exe", ExportEncoderHashState.Mismatch, wrongHash, null),
            new ExportEncoderStatus(cjxl, @"C:\Images\Codecs\Encoders\cjxl.exe", ExportEncoderHashState.Unreadable, null, null),
        ]);
        var text = builder.ToString();

        Assert.Contains("- oxipng:            available for PNG export", text, StringComparison.Ordinal);
        Assert.Contains(@"- oxipng src:        C:\Images\Codecs\Encoders\oxipng.exe", text, StringComparison.Ordinal);
        Assert.Contains("- oxipng ver:        oxipng 10.2.1", text, StringComparison.Ordinal);
        Assert.Contains($"- oxipng hash:       sha256:{oxipng.ExecutableSha256} (matches the pinned 10.2.1)", text, StringComparison.Ordinal);

        Assert.Contains("- cwebp:             not staged; WebP export uses Magick.NET", text, StringComparison.Ordinal);
        Assert.DoesNotContain("- cwebp hash:", text, StringComparison.Ordinal);

        Assert.Contains("- avifenc:           hash mismatch, not used; AVIF export uses Magick.NET", text, StringComparison.Ordinal);
        Assert.Contains($"- avifenc hash:      sha256:{wrongHash} (the pinned 1.4.2 is sha256:{avifenc.ExecutableSha256})", text, StringComparison.Ordinal);
        Assert.DoesNotContain("- avifenc ver:", text, StringComparison.Ordinal);

        Assert.Contains("- cjxl:              unreadable, not used; JPEG XL export uses Magick.NET", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AppendExportEncoders_WhenVersionProbeFails_SaysSo()
    {
        var cjxl = Pin(ExportEncoderKind.Cjxl);
        var builder = new StringBuilder();

        CliReport.AppendExportEncoders(builder,
        [
            new ExportEncoderStatus(cjxl, @"C:\Images\Codecs\Encoders\cjxl.exe", ExportEncoderHashState.Matches, cjxl.ExecutableSha256, null),
        ]);

        Assert.Contains("- cjxl ver:          version unavailable", builder.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSystemInfo_ListsEveryExportEncoder()
    {
        var report = CliReport.BuildSystemInfo();

        foreach (var pin in ExportEncoderRuntime.Pins)
            Assert.Contains($"- {pin.Name}:", report, StringComparison.Ordinal);
    }

    private static ExportEncoderPin Pin(ExportEncoderKind kind)
        => ExportEncoderRuntime.Pins.First(pin => pin.Kind == kind);
}
