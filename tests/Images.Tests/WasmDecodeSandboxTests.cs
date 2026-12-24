using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class WasmDecodeSandboxTests
{
    private static string ModulePath => Path.Combine(InstallerScript.RepositoryRoot(), "src", "Images", "Codecs", "WasmDecoders", "webp.wasm");

    // With the setting on, a still WebP decodes in the module to the same pixels Magick.NET gives,
    // a damaged one fails with the sandbox's message, and an animation keeps the normal path.
    [Fact]
    public void StillWebp_DecodesInTheSandbox_ToMagicksPixels()
    {
        if (!File.Exists(ModulePath))
            Assert.Skip("Build the module with scripts/Build-WebpWasm.ps1 to run this.");

        using var temp = TestDirectory.Create();
        var still = Path.Combine(temp.Path, "still.webp");
        var damaged = Path.Combine(temp.Path, "damaged.webp");
        var animated = Path.Combine(temp.Path, "animated.webp");
        using (var image = new MagickImage(MagickColors.Gray, 96, 64))
        {
            image.AddNoise(NoiseType.Random);
            image.HasAlpha = true;
            image.AddNoise(NoiseType.Uniform, Channels.Alpha);
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", "true");
            image.Write(still, MagickFormat.WebP);
        }

        var bytes = File.ReadAllBytes(still);
        File.WriteAllBytes(damaged, bytes[..(bytes.Length / 2)]);
        using (var frames = new MagickImageCollection())
        {
            frames.Add(new MagickImage(MagickColors.Red, 16, 16));
            frames.Add(new MagickImage(MagickColors.Blue, 16, 16));
            frames.Write(animated, MagickFormat.WebP);
        }

        byte[] expected;
        using (var reference = new MagickImage(still))
            expected = reference.GetPixelsUnsafe().ToByteArray(PixelMapping.BGRA)!;

        WasmDecodeSandbox.ModuleOverride = ModulePath;
        WasmDecodeSandbox.Enabled = true;
        try
        {
            var decoded = WasmDecodeSandbox.TryDecode(bytes);
            Assert.NotNull(decoded);
            Assert.Equal((96, 64), (decoded.Width, decoded.Height));
            Assert.Equal(expected, decoded.Bgra);

            var loaded = ImageLoader.Load(still);
            Assert.Contains("WebAssembly sandbox", loaded.DecoderUsed);
            var shown = new byte[96 * 64 * 4];
            ((BitmapSource)loaded.Image).CopyPixels(shown, 96 * 4, 0);
            Assert.Equal(expected, shown);

            var error = Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(damaged));
            Assert.Contains("WebAssembly sandbox", error.Message);

            Assert.DoesNotContain("WebAssembly sandbox", ImageLoader.Load(animated).DecoderUsed);
        }
        finally
        {
            WasmDecodeSandbox.Enabled = false;
            WasmDecodeSandbox.ModuleOverride = null;
        }
    }
}
