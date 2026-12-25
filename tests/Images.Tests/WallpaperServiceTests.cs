using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Services;

namespace Images.Tests;

public sealed class WallpaperServiceTests
{
    [Theory]
    [InlineData(WallpaperLayout.Fill, "10", "0")]
    [InlineData(WallpaperLayout.Fit, "6", "0")]
    [InlineData(WallpaperLayout.Span, "22", "0")]
    [InlineData(WallpaperLayout.Tile, "0", "1")]
    public void RegistryStyleFor_ReturnsWindowsWallpaperValues(
        WallpaperLayout layout,
        string wallpaperStyle,
        string tileWallpaper)
    {
        var style = WallpaperService.RegistryStyleFor(layout);

        Assert.Equal(wallpaperStyle, style.WallpaperStyle);
        Assert.Equal(tileWallpaper, style.TileWallpaper);
    }

    [Fact]
    public void TryParseLayout_ParsesCaseInsensitiveLayoutNames()
    {
        Assert.True(WallpaperService.TryParseLayout("span", out var layout));
        Assert.Equal(WallpaperLayout.Span, layout);
        Assert.False(WallpaperService.TryParseLayout("stretch", out _));
    }

    [Fact]
    public void SetFromFileCore_CopiesToStableSlotAndAppliesLayoutBeforeWallpaper()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "source.jpg");
        var wallpaperFolder = Path.Combine(temp.Path, "wallpaper");
        Directory.CreateDirectory(wallpaperFolder);
        File.WriteAllText(source, "image");
        var events = new List<string>();
        string? wallpaperPath = null;

        var stablePath = WallpaperService.SetFromFileCore(
            source,
            WallpaperLayout.Tile,
            () => wallpaperFolder,
            layout => events.Add("layout:" + layout),
            path =>
            {
                events.Add("wallpaper");
                wallpaperPath = path;
            });

        Assert.Equal(Path.Combine(wallpaperFolder, "current.jpg"), stablePath);
        Assert.Equal(stablePath, wallpaperPath);
        Assert.Equal("image", File.ReadAllText(stablePath));
        Assert.Equal(["layout:Tile", "wallpaper"], events);
    }

    [Fact]
    public void AFormatWindowsCantDraw_GoesOverAsAPngOfTheTurnedPicture_AndAJpegStaysByteForByte()
    {
        using var temp = TestDirectory.Create();
        var wallpaperFolder = Path.Combine(temp.Path, "wallpaper");
        var psd = Path.Combine(temp.Path, "layers.psd");
        File.WriteAllText(psd, "not a picture Windows can draw");
        var shown = BitmapSource.Create(40, 20, 96, 96, PixelFormats.Bgra32, null, new byte[40 * 20 * 4], 40 * 4);
        shown.Freeze();
        Assert.False(WallpaperService.WindowsCanShow(psd));

        var turned = WallpaperService.Rasterize(shown, 90)!;
        var stable = WallpaperService.SetFromFileCore(psd, WallpaperLayout.Fill, () => wallpaperFolder, _ => { }, _ => { }, turned);

        Assert.Equal(Path.Combine(wallpaperFolder, "current.png"), stable);
        using (var stream = File.OpenRead(stable))
        {
            var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Assert.Equal((20, 40), (decoded.PixelWidth, decoded.PixelHeight));
        }

        var jpeg = Path.Combine(temp.Path, "photo.jpg");
        File.WriteAllBytes(jpeg, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        Assert.True(WallpaperService.WindowsCanShow(jpeg));
        var copied = WallpaperService.SetFromFileCore(jpeg, WallpaperLayout.Fill, () => wallpaperFolder, _ => { }, _ => { });
        Assert.Equal(File.ReadAllBytes(jpeg), File.ReadAllBytes(copied));
        Assert.False(File.Exists(stable));
    }
}
