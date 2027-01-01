using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class ImageLoaderTests
{
    [Fact]
    public void QuickDimensions_NonexistentFile_ReturnsZeroPair()
    {
        var (w, h) = ImageLoader.QuickDimensions(@"C:\__nonexistent__\test.jpg");
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Fact]
    public void QuickDimensions_EmptyPath_ReturnsZeroPair()
    {
        var (w, h) = ImageLoader.QuickDimensions(string.Empty);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Fact]
    public void Load_MalformedRaster_FailsAtPreflightBeforeFullDecode()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("broken.png", "not an image");

        var error = Assert.Throws<InvalidOperationException>(() => ImageLoader.Load(path));

        Assert.Contains("refused to decode", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dimensions", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(2, 20)]
    [InlineData(1, 100)]
    public void Load_AnimatedGif_PreservesValidTwentyMillisecondDelay(int centiseconds, int expectedMilliseconds)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "animated.gif");
        WriteAnimatedGif(path, centiseconds);

        var result = ImageLoader.Load(path);

        Assert.NotNull(result.Animation);
        Assert.All(
            result.Animation.Delays,
            delay => Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), delay));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(250)]
    public void Load_AnimatedWebP_PlaysAtTheAuthoredFrameRate(int milliseconds)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "animated.webp");
        using (var frames = new MagickImageCollection())
        {
            foreach (var color in new[] { MagickColors.Red, MagickColors.Blue, MagickColors.Lime })
            {
                frames.Add(new MagickImage(color, 6, 4)
                {
                    Format = MagickFormat.WebP,
                    AnimationTicksPerSecond = 1000,
                    AnimationDelay = (uint)milliseconds
                });
            }

            frames.Write(path);
        }

        var result = ImageLoader.Load(path);

        Assert.NotNull(result.Animation);
        Assert.Equal(3, result.Animation.Delays.Count);
        Assert.All(
            result.Animation.Delays,
            delay => Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), delay));
    }

    [Theory]
    [InlineData("VP8 ", 0x00, false)]
    [InlineData("VP8L", 0x00, false)]
    [InlineData("VP8X", 0x00, false)]
    [InlineData("VP8X", 0x10, false)] // alpha
    [InlineData("VP8X", 0x08, false)] // EXIF
    [InlineData("VP8X", 0x02, true)]  // animation
    [InlineData("VP8X", 0x1A, true)]  // animation, alpha and EXIF
    public void ShouldProbeForAnimation_ReadsTheWebPHeader(string firstChunk, byte flags, bool expected)
    {
        Assert.Equal(expected, ImageLoader.ShouldProbeForAnimation(WebPHeader(firstChunk, flags), ".webp"));
    }

    [Fact]
    public void ShouldProbeForAnimation_StillProbesOtherFilesNamedWebP()
    {
        Assert.True(ImageLoader.ShouldProbeForAnimation("GIF89a\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0"u8.ToArray(), ".webp"));
        Assert.True(ImageLoader.ShouldProbeForAnimation(WebPHeader("VP8 ", 0)[..15], ".webp"));
        Assert.False(ImageLoader.ShouldProbeForAnimation(WebPHeader("VP8 ", 0), ".jpg"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LoadRasterBytes_StillWebP_ReachesWicBeforeImageMagick(bool lossless, bool alpha)
    {
        var bytes = WriteStillWebP(lossless, alpha);
        Assert.False(ImageLoader.ShouldProbeForAnimation(bytes, ".webp"));

        ImageLoader.MagickHeaderReads = 0;
        var result = ImageLoader.LoadRasterBytes(bytes, "still.webp", ".webp");

        Assert.Equal((8, 6), (result.PixelWidth, result.PixelHeight));
        Assert.Null(result.Animation);
        if (WicDecodesWebP(bytes))
        {
            Assert.Equal("WIC", result.DecoderUsed);
            Assert.Equal(0, ImageLoader.MagickHeaderReads);
        }
    }

    private static byte[] WebPHeader(string firstChunk, byte flags)
    {
        var bytes = new byte[32];
        "RIFF"u8.CopyTo(bytes);
        BitConverter.GetBytes(24).CopyTo(bytes, 4);
        "WEBP"u8.CopyTo(bytes.AsSpan(8));
        System.Text.Encoding.ASCII.GetBytes(firstChunk).CopyTo(bytes, 12);
        BitConverter.GetBytes(10).CopyTo(bytes, 16);
        bytes[20] = flags;
        return bytes;
    }

    private static byte[] WriteStillWebP(bool lossless, bool alpha)
    {
        using var image = new MagickImage(alpha ? MagickColors.Transparent : MagickColors.Teal, 8, 6) { Format = MagickFormat.WebP };
        if (alpha)
            image.Draw(new ImageMagick.Drawing.DrawableFillColor(MagickColors.Red), new ImageMagick.Drawing.DrawableRectangle(0, 0, 3, 3));
        if (lossless)
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
        return image.ToByteArray();
    }

    private static bool WicDecodesWebP(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.Count == 1;
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("a.pdf", "%PDF-1.4 ")]
    [InlineData("b.jpg", "%!PS-Adobe-3.0 ")]
    public void LoadListPreview_LeavesDocumentsOut(string name, string content)
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile(name, content);

        Assert.Throws<NotSupportedException>(() => ImageLoader.LoadListPreview(path));
    }

    [Fact]
    public void LoadPreviewImage_CapsLongestEdge()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "large.png");
        using (var image = new MagickImage(MagickColors.Red, 2000, 1000))
            image.Write(path);

        var preview = Assert.IsAssignableFrom<BitmapSource>(ImageLoader.LoadPreviewImage(path, maxPixelDimension: 320));

        Assert.Equal(320, Math.Max(preview.PixelWidth, preview.PixelHeight));
    }

    [Fact]
    public void LoadRasterBytes_PrePatchWicJpeg_UsesMagickSecurityFallback()
    {
        using var image = new MagickImage(MagickColors.Coral, 8, 6) { Format = MagickFormat.Jpeg };
        var bytes = image.ToByteArray();
        var prePatch = WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 4945));

        var result = ImageLoader.LoadRasterBytes(bytes, "fixture.jpg", ".jpg", prePatch);

        Assert.True(result.WicJpegSecurityFallback);
        Assert.Contains("Magick.NET", result.DecoderUsed, StringComparison.Ordinal);
        Assert.Contains("Windows update recommended", result.DecoderUsed, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRasterBytes_PatchedWicJpeg_KeepsNativeDecode()
    {
        using var image = new MagickImage(MagickColors.Coral, 8, 6) { Format = MagickFormat.Jpeg };
        var bytes = image.ToByteArray();
        var patched = WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 4946));

        var result = ImageLoader.LoadRasterBytes(bytes, "fixture.jpg", ".jpg", patched);

        Assert.False(result.WicJpegSecurityFallback);
        Assert.Equal("WIC", result.DecoderUsed);
    }

    // V140-372: below the branch's December 2026 WIC fix, a PNG goes to the sandboxed decoder too.
    [Theory]
    [InlineData("26100.10000", true)]
    [InlineData("26100.10185", false)]
    public void LoadRasterBytes_Png_SkipsWic_OnlyWhenWindowsLacksItsNewestWicFix(string osBuild, bool fallback)
    {
        using var image = new MagickImage(MagickColors.Coral, 8, 6) { Format = MagickFormat.Png };
        var status = WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 10000), osBuild: osBuild);

        var result = ImageLoader.LoadRasterBytes(image.ToByteArray(), "fixture.png", ".png", status);

        Assert.Equal(fallback, result.WicJpegSecurityFallback);
        if (fallback)
            Assert.Contains("Magick.NET", result.DecoderUsed, StringComparison.Ordinal);
        else
            Assert.Equal("WIC", result.DecoderUsed);
    }

    [Fact]
    public void Load_SixteenBitTiff_ReportsTonemappedDecode()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "sixteen-bit.tiff");
        using (var image = new MagickImage(MagickColors.Gold, 4, 4) { Format = MagickFormat.Tiff, Depth = 16 })
            image.Write(path);

        var result = ImageLoader.Load(path);

        Assert.Contains("tonemapped to SDR", result.DecoderUsed, StringComparison.Ordinal);
    }

    // 24 gray frames, each brighter than the last: 12 shown for 40 ms, then 12 for 100 ms.
    private static byte[] ReadAnimatedAvif()
        => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "animated.avif"));

    [Fact]
    public void Load_AnimatedAvif_PlaysEveryFrameForItsOwnTime()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "animated.avif");
        File.WriteAllBytes(path, ReadAnimatedAvif());

        var result = ImageLoader.Load(path);

        Assert.NotNull(result.Animation);
        Assert.Equal(24, result.Animation.Frames.Count);
        Assert.Equal(
            Enumerable.Repeat(40d, 12).Concat(Enumerable.Repeat(100d, 12)),
            result.Animation.Delays.Select(delay => delay.TotalMilliseconds));
        Assert.Equal((64, 48), (result.PixelWidth, result.PixelHeight));
        var brightness = result.Animation.Frames.Select(frame =>
        {
            var pixel = new byte[4];
            frame.CopyPixels(new System.Windows.Int32Rect(32, 24, 1, 1), pixel, 4, 0);
            return pixel[0];
        }).ToArray();
        Assert.Equal(brightness.Distinct().Order(), brightness);
    }

    [Fact]
    public void LoadRasterBytes_AvifThatIsAPictureFirst_ShowsThePicture()
    {
        // The first brand says what the file is. The sequence is only an extra here.
        var bytes = ReadAnimatedAvif();
        "avif"u8.CopyTo(bytes.AsSpan(8));

        var result = ImageLoader.LoadRasterBytes(bytes, "picture.avif", ".avif");

        Assert.Null(result.Animation);
        Assert.Equal((64, 48), (result.PixelWidth, result.PixelHeight));
    }

    private static void WriteAnimatedGif(string path, int centiseconds)
    {
        using var collection = new MagickImageCollection();
        var first = CreateGifFrame(MagickColors.Red, centiseconds);
        var second = CreateGifFrame(MagickColors.Blue, centiseconds);

        collection.Add(first);
        collection.Add(second);
        collection.Write(path);
    }

    private static MagickImage CreateGifFrame(IMagickColor<float> color, int centiseconds)
    {
        var frame = new MagickImage(color, 6, 4)
        {
            Format = MagickFormat.Gif,
            AnimationDelay = (uint)centiseconds,
            AnimationIterations = 0
        };
        return frame;
    }

    [Fact]
    public void TransformToSrgbIfProfiled_UntaggedImage_ReturnsFalse()
    {
        using var image = new MagickImage(MagickColors.Red, 4, 4);

        Assert.Null(image.GetColorProfile());
        Assert.False(ImageLoader.TransformToSrgbIfProfiled(image));
    }

    [Fact]
    public void TransformToSrgbIfProfiled_WideGamutProfile_ConvertsToSrgb()
    {
        using var image = new MagickImage(MagickColors.Red, 4, 4);
        image.SetProfile(ColorProfiles.AdobeRGB1998);
        var before = ColorProfiles.AdobeRGB1998.ToByteArray();

        var managed = ImageLoader.TransformToSrgbIfProfiled(image);

        Assert.True(managed);
        var after = image.GetColorProfile();
        Assert.NotNull(after);
        // The embedded profile is now sRGB, not the original Adobe RGB.
        Assert.False(after!.ToByteArray().AsSpan().SequenceEqual(before));
    }

    [Fact]
    public void TransformForDisplayIfProfiled_LegacySdr_EmbedsMonitorDestination()
    {
        using var image = new MagickImage(MagickColors.Red, 4, 4);
        image.SetProfile(ColorProfiles.AdobeRGB1998);
        var destinationBytes = ColorProfiles.AppleRGB.ToByteArray();
        var display = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY2",
            advancedColorKnown: true,
            advancedColorEnabled: false,
            profilePath: @"C:\Color\WideGamut.icc",
            profileData: destinationBytes);

        var target = ImageLoader.TransformForDisplayIfProfiled(image, display);

        Assert.Contains("monitor ICC", target, StringComparison.Ordinal);
        var embedded = Assert.IsAssignableFrom<IColorProfile>(image.GetColorProfile());
        Assert.True(embedded.ToByteArray().AsSpan().SequenceEqual(destinationBytes));
    }

    [Fact]
    public void TransformForDisplayIfProfiled_AdvancedColor_EmbedsSrgbDestination()
    {
        using var image = new MagickImage(MagickColors.Red, 4, 4);
        image.SetProfile(ColorProfiles.AdobeRGB1998);
        var sourceBytes = ColorProfiles.AdobeRGB1998.ToByteArray();
        var display = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY1",
            advancedColorKnown: true,
            advancedColorEnabled: true,
            profilePath: @"C:\Color\WideGamut.icc",
            profileData: ColorProfiles.AppleRGB.ToByteArray(),
            bitsPerColorChannel: 10);

        var target = ImageLoader.TransformForDisplayIfProfiled(image, display);

        Assert.Equal("sRGB, wider colors clipped", target);
        var embedded = Assert.IsAssignableFrom<IColorProfile>(image.GetColorProfile());
        Assert.False(embedded.ToByteArray().AsSpan().SequenceEqual(sourceBytes));
    }

    [Fact]
    public void TransformForDisplayIfProfiled_UntaggedImage_IsReadAsSrgbAndSaysSo()
    {
        var monitor = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY2",
            advancedColorKnown: true,
            advancedColorEnabled: false,
            profilePath: @"C:\Color\WideGamut.icc",
            profileData: ColorProfiles.AdobeRGB1998.ToByteArray());
        var advancedColor = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY1",
            advancedColorKnown: true,
            advancedColorEnabled: true,
            profilePath: null,
            profileData: null,
            bitsPerColorChannel: 10);
        using var onMonitor = new MagickImage(MagickColors.Red, 4, 4);
        using var onAdvancedColor = new MagickImage(MagickColors.Red, 4, 4);

        var monitorTarget = ImageLoader.TransformForDisplayIfProfiled(onMonitor, monitor);
        var advancedTarget = ImageLoader.TransformForDisplayIfProfiled(onAdvancedColor, advancedColor);

        // sRGB red is less saturated than Adobe RGB red, so the monitor step has to move it.
        Assert.EndsWith("(untagged, read as sRGB)", monitorTarget, StringComparison.Ordinal);
        Assert.NotEqual(MagickColors.Red, onMonitor.GetPixels().GetPixel(0, 0).ToColor()!);
        Assert.Equal("sRGB (untagged)", advancedTarget);
        Assert.Equal(MagickColors.Red, onAdvancedColor.GetPixels().GetPixel(0, 0).ToColor()!);
    }

    // V140-156: many cameras write Adobe RGB JPEGs with no profile, only an EXIF hint (ColorSpace
    // uncalibrated plus interoperability index R03). Read as sRGB they look pale.
    [Fact]
    public void AnUntaggedPhotoWithTheCameraAdobeRgbHint_IsShownAndThumbnailedAsAdobeRgb()
    {
        using var temp = TestDirectory.Create();
        var green = new MagickColor("#649664");
        string Write(string name, bool hint)
        {
            using var image = new MagickImage(green, 16, 16) { Format = MagickFormat.Png };
            image.SetProfile(new ImageProfile("exif", CameraExif(hint)));
            var path = Path.Combine(temp.Path, name);
            image.Write(path);
            return path;
        }
        var hinted = Write("adobe.png", hint: true);
        var plain = Write("plain.png", hint: false);

        using (var image = new MagickImage(hinted))
        {
            Assert.Equal("sRGB (Adobe RGB from camera settings)", ImageLoader.TransformForDisplay(image, null, "sRGB"));
            Assert.NotEqual(green, image.GetPixels().GetPixel(0, 0).ToColor()!);
        }
        using (var image = new MagickImage(plain))
        {
            Assert.Equal("sRGB (untagged)", ImageLoader.TransformForDisplay(image, null, "sRGB"));
            Assert.Equal(green, image.GetPixels().GetPixel(0, 0).ToColor()!);
        }
        // A profile in the file wins over the hint.
        using (var image = new MagickImage(hinted))
        {
            image.SetProfile(ColorProfiles.SRGB);
            Assert.Equal("sRGB", ImageLoader.TransformForDisplay(image, null, "sRGB"));
        }

        var hintedThumb = DecodeHostServer.Decode(new DecodeHostRequest(hinted, 16, 0)).Pixels;
        var plainThumb = DecodeHostServer.Decode(new DecodeHostRequest(plain, 16, 0)).Pixels;
        Assert.NotEqual(plainThumb[..3], hintedThumb[..3]);
    }

    // The EXIF a camera writes in Adobe RGB mode: ColorSpace 0xFFFF and an interoperability
    // directory whose index says R03. Without the hint, ColorSpace is 1 (sRGB) and no index.
    private static byte[] CameraExif(bool hint)
    {
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        w.Write("Exif\0\0II*\0"u8);
        w.Write(8u);
        // The main directory points at the EXIF directory at offset 26.
        w.Write((ushort)1); w.Write((ushort)0x8769); w.Write((ushort)4); w.Write(1u); w.Write(26u); w.Write(0u);
        // EXIF directory: ColorSpace, then the interoperability directory at offset 56.
        w.Write((ushort)2);
        w.Write((ushort)0xA001); w.Write((ushort)3); w.Write(1u); w.Write((ushort)(hint ? 0xFFFF : 1)); w.Write((ushort)0);
        w.Write((ushort)0xA005); w.Write((ushort)4); w.Write(1u); w.Write(56u);
        w.Write(0u);
        // Interoperability directory: index "R98" for sRGB, "R03" for Adobe RGB.
        w.Write((ushort)1); w.Write((ushort)0x0001); w.Write((ushort)2); w.Write(4u); w.Write(hint ? "R03\0"u8 : "R98\0"u8); w.Write(0u);
        w.Flush();
        return data.ToArray();
    }

    [Fact]
    public void LoadRasterBytes_PlaysAnAnimationLongerThan128Frames()
    {
        byte[] gif;
        using (var frames = new MagickImageCollection())
        {
            for (var i = 0; i < 200; i++)
                frames.Add(new MagickImage(i % 2 == 0 ? MagickColors.Red : MagickColors.Blue, 4, 4) { AnimationDelay = 5 });
            gif = frames.ToByteArray(MagickFormat.Gif);
        }

        var result = ImageLoader.LoadRasterBytes(gif, "long.gif", ".gif");

        Assert.Equal(200, result.Animation?.Frames.Count);
        Assert.Equal(0, result.UnplayedFrameCount);
    }

    // V140-140 changed this from square pixels to the paper's proportions, and added the two-page
    // case, which goes through ImageMagick and the decode host rather than the Windows decoder.
    [Theory]
    [InlineData(204, 196, 1)]
    [InlineData(204, 98, 1)]
    [InlineData(204, 98, 2)]
    public void Load_AFaxPage_ShowsAtThePapersProportions_AndOverlaysStillReachItsOwnPixels(double dpiX, double dpiY, int pages)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "fax.tif");
        var encoder = new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw };
        for (var i = 0; i < pages; i++)
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(
                216, 110, dpiX, dpiY, System.Windows.Media.PixelFormats.Gray8, null, new byte[216 * 110], 216)));
        using (var file = File.Create(path))
            encoder.Save(file);

        var result = ImageLoader.Load(path);
        var loaded = Assert.IsAssignableFrom<BitmapSource>(result.Image);

        Assert.StartsWith(pages == 1 ? "WIC" : "Magick.NET", result.DecoderUsed);
        Assert.Equal((216, 110), (loaded.PixelWidth, loaded.PixelHeight));
        Assert.Equal(dpiX / dpiY, Images.Controls.SkiaBitmapPresenter.PixelAspectOf(loaded), precision: 3);

        // At fit the Skia presenter draws the page, past fit a WPF Image, which lays it out by its
        // physical size. Both boxes have the paper's shape: 216 / dpiX inches by 110 / dpiY.
        var aspect = Images.Controls.SkiaBitmapPresenter.PixelAspectOf(loaded);
        var atFit = Images.Controls.SkiaBitmapPresenter.FitPicture(400, 300, loaded.PixelWidth, loaded.PixelHeight, aspect);
        var pastFit = Math.Min(400 / loaded.Width, 300 / loaded.Height);
        Assert.Equal(atFit.Width, loaded.Width * pastFit, precision: 3);
        Assert.Equal(atFit.Height, loaded.Height * pastFit, precision: 3);
        Assert.Equal((110 / dpiY) / (216 / dpiX), atFit.Height / atFit.Width, precision: 3);

        // The pixel inspector, selection and crop map the viewport back through this matrix, so the
        // box's far corner is still the file's own pixel 216 x 110 at fit and zoomed in.
        foreach (var zoom in new[] { 1.0, 3.0 })
        {
            var matrix = Images.Controls.ImageViewportTransform.Calculate(216, 110, 400, 300, zoom, 0, 0, 0, false, false, aspect);
            matrix.Invert();
            var corner = matrix.Transform(new System.Windows.Point(
                200 + (atFit.Right - 200) * zoom, 150 + (atFit.Bottom - 150) * zoom));
            Assert.Equal(216, corner.X, precision: 3);
            Assert.Equal(110, corner.Y, precision: 3);
        }
    }
}
