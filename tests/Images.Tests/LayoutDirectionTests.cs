using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Images.Controls;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

[Collection("LocalizationCulture")]
public sealed class LayoutDirectionTests
{
    [Theory]
    [InlineData("qps-plocm", true)]
    [InlineData("ar-SA", true)]
    [InlineData("he-IL", true)]
    [InlineData("en-US", false)]
    [InlineData("qps-ploc", false)]
    public void IsRightToLeft_FollowsTheUiCulture(string tag, bool expected)
        => Assert.Equal(expected, LayoutDirection.IsRightToLeft(CultureInfo.GetCultureInfo(tag)));

    [Fact]
    public void MirroredPseudoLocale_ReadsThePseudoLocalizedStrings()
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo("qps-ploc");
            var pseudo = Strings.Get("AutomationMainWindowSettings");
            Strings.Culture = CultureInfo.GetCultureInfo(LayoutDirection.MirroredPseudoLocale);

            Assert.Equal(pseudo, Strings.Get("AutomationMainWindowSettings"));
            Assert.StartsWith("[", pseudo, StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public void PictureSurfaces_StayLeftToRightInsideMirroredChrome()
    {
        WindowThread.Run(() =>
        {
            var chrome = new Border();
            var picture = new ZoomPanImage();
            var ocr = new OcrOverlay();
            var retouch = new RetouchBrushOverlay();
            var root = new Grid { FlowDirection = FlowDirection.RightToLeft };
            root.Children.Add(chrome);
            root.Children.Add(picture);
            root.Children.Add(ocr);
            root.Children.Add(retouch);

            Assert.Equal(FlowDirection.RightToLeft, chrome.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, picture.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, ocr.FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, retouch.FlowDirection);
        });
    }

    [Fact]
    public void ArabicAndHebrewFileNames_NavigateInOrderAndRename()
    {
        using var temp = TestDirectory.Create();
        var arabic = temp.WriteFile("صورة 1.jpg", "a");
        var hebrew = temp.WriteFile("תמונה 2.jpg", "b");
        var latin = temp.WriteFile("photo 3.jpg", "c");

        using var nav = new DirectoryNavigator();
        Assert.True(nav.Open(latin));
        Assert.Equal(3, nav.Files.Count);
        Assert.Contains(arabic, nav.Files);
        Assert.Contains(hebrew, nav.Files);

        // Next walks every file in folder order, whatever script the name is in.
        var order = nav.Files.ToArray();
        Assert.True(nav.Open(order[0]));
        var visited = new List<string?> { nav.CurrentPath };
        Assert.True(nav.MoveNext());
        visited.Add(nav.CurrentPath);
        Assert.True(nav.MoveNext());
        visited.Add(nav.CurrentPath);
        Assert.Equal(order, visited);

        var service = new RenameService(new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));
        var result = service.Commit(hebrew, "שלום عالم", ".jpg");

        Assert.Equal(Path.Combine(temp.Path, "שלום عالم.jpg"), result.FinalPath);
        Assert.Equal("b", File.ReadAllText(result.FinalPath));
        Assert.False(File.Exists(hebrew));
    }
}
