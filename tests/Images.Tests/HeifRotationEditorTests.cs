using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

public sealed class HeifRotationEditorTests
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "codec-corpus", "heic.heic");

    // V140-387: a quarter turn rewrites the rotation property only, so every mdat byte stays as it
    // was, libheif and WIC both show the picture turned, and a second turn is composed into the one
    // rotation instead of stacked on top of it. Magick.NET here has no HEIC encoder, so the file is an
    // AVIF under a .heic name: the gate goes by the name, and the boxes are the same for both codecs.
    [Fact]
    public void Overwrite_TurnsAHeicWithoutReencodingIt_AndComposesASecondTurn()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "photo.heic");
        using (var picture = new MagickImage(MagickColors.SteelBlue, 64, 32))
        {
            new ImageMagick.Drawing.Drawables().FillColor(MagickColors.Orange).Rectangle(0, 0, 15, 31).Draw(picture);
            picture.Quality = 90;
            picture.Write(source, MagickFormat.Avif);
        }

        Assert.False(ImageExportService.CanOverwrite(source));
        Assert.True(ImageExportService.CanTurnInPlace(source));

        using var original = new MagickImage(source);
        var mdatBefore = MdatHash(source);
        var wicBefore = WicSize(source);

        ImageExportService.Overwrite(source, [Rotate(90)]);

        Assert.Equal(mdatBefore, MdatHash(source));
        using (var turned = new MagickImage(source))
        using (var expected = (MagickImage)original.Clone())
        {
            expected.Rotate(90);
            Assert.Equal((32u, 64u), (turned.Width, turned.Height));
            Assert.InRange(turned.Compare(expected, ErrorMetric.RootMeanSquared), 0, 0.02);
        }

        if (wicBefore is { } size)
            Assert.Equal((size.Height, size.Width), WicSize(source));

        ImageExportService.Overwrite(source, [Rotate(90)]);

        // The primary and its alpha item each hold one composed rotation.
        var turnedItems = HeifRotationEditor.ReadRotations(File.ReadAllBytes(source)).Values.Where(angles => angles.Length > 0).ToList();
        Assert.NotEmpty(turnedItems);
        Assert.All(turnedItems, angles => Assert.Equal(new[] { 2 }, angles));
        Assert.Equal(mdatBefore, MdatHash(source));
        using (var turnedTwice = new MagickImage(source))
        using (var expected = (MagickImage)original.Clone())
        {
            expected.Rotate(180);
            Assert.InRange(turnedTwice.Compare(expected, ErrorMetric.RootMeanSquared), 0, 0.02);
        }

        // A flip would need the missing encoder, so it's refused and the file is left alone.
        var written = File.ReadAllBytes(source);
        var refused = Assert.Throws<InvalidOperationException>(() => ImageExportService.Overwrite(source, [Flip()]));
        Assert.Equal(Strings.ExportHeifTurnOnly, refused.Message);
        Assert.Equal(written, File.ReadAllBytes(source));
    }

    // The primary's thumbnail turns with it and the collection's other picture doesn't; an EXIF
    // orientation is reset to 1; an image sequence is left to the re-encode.
    [Fact]
    public void TryRotate_TurnsTheThumbnailAndResetsExif_AndLeavesSequencesToTheReencode()
    {
        var fixture = File.ReadAllBytes(Fixture);

        var edit = HeifRotationEditor.TryRotate(fixture, 1, out var reason);

        Assert.Null(reason);
        Assert.NotNull(edit);
        Assert.Equal(2, edit.ItemsTurned);
        var rotations = HeifRotationEditor.ReadRotations(edit.File);
        Assert.Equal(new[] { 3 }, rotations[20004]);
        Assert.Equal(new[] { 3 }, rotations[20005]);
        Assert.Empty(rotations[20006]);
        Assert.Empty(rotations[20007]);
        using (var turned = new MagickImage(edit.File))
        using (var before = new MagickImage(fixture))
            Assert.Equal((before.Height, before.Width), (turned.Width, turned.Height));

        byte[] withExif;
        using (var picture = new MagickImage(MagickColors.SteelBlue, 32, 16))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            picture.SetProfile(exif);
            picture.Orientation = Orientation.RightTop;
            withExif = picture.ToByteArray(MagickFormat.Avif);
        }

        var exifEdit = HeifRotationEditor.TryRotate(withExif, 3, out _);
        Assert.NotNull(exifEdit);
        Assert.True(exifEdit.ExifReset);
        // The orientation now reads 1, so a second pass finds nothing to reset.
        Assert.False(HeifRotationEditor.TryRotate(exifEdit.File, 1, out _)!.ExifReset);

        var sequence = fixture.Concat(new byte[] { 0, 0, 0, 8, (byte)'m', (byte)'o', (byte)'o', (byte)'v' }).ToArray();
        Assert.Null(HeifRotationEditor.TryRotate(sequence, 1, out var sequenceReason));
        Assert.Equal("image sequence", sequenceReason);
    }

    private static EditOperation Rotate(int degrees)
        => new("rotate-test", "rotate", DateTimeOffset.UtcNow, Enabled: true,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["degrees"] = degrees.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            "Rotate test");

    private static EditOperation Flip()
        => new("flip-test", "flip-horizontal", DateTimeOffset.UtcNow, Enabled: true,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "Flip test");

    private static string MdatHash(string path)
    {
        var data = File.ReadAllBytes(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var found = 0;
        for (var pos = 0; pos + 8 <= data.Length;)
        {
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            var header = 8;
            if (size == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - pos;
            }

            if (data.AsSpan(pos + 4, 4).SequenceEqual("mdat"u8))
            {
                hash.AppendData(data, pos + header, (int)size - header);
                found++;
            }

            pos += (int)size;
        }

        Assert.True(found > 0);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Null when this PC has no WIC decoder for HEIC (the HEIF and HEVC extensions).
    private static (int Width, int Height)? WicSize(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return null;
        }
    }
}
