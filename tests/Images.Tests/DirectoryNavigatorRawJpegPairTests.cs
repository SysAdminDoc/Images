using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class DirectoryNavigatorRawJpegPairTests
{
    [Fact]
    public void PairingIsOffByDefault_AndBothFilesAreListed()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("IMG_1.CR3");
        var jpeg = temp.WriteFile("IMG_1.JPG");
        using var nav = new DirectoryNavigator();

        Assert.True(nav.Open(jpeg));

        Assert.False(nav.PairRawAndJpeg);
        Assert.Equal(2, nav.Count);
        Assert.Contains(raw, nav.Files);
        Assert.Null(nav.GetPairCompanion(jpeg));
    }

    [Fact]
    public void WithPairing_ARawAndAJpegSharingAStemAreOneEntry_ShowingTheJpegFirst()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("img_1.cr3");
        var jpeg = temp.WriteFile("IMG_1.JPG");
        var other = temp.WriteFile("IMG_2.JPG");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);

        Assert.True(nav.Open(other));

        Assert.Equal([jpeg, other], nav.Files);
        Assert.Equal(raw, nav.GetPairCompanion(jpeg));
        Assert.Null(nav.GetPairCompanion(other));
        Assert.Equal("2 / 2", $"{nav.CurrentIndex + 1} / {nav.Count}");
    }

    [Fact]
    public void Pairing_NeedsTheSameStem_AndExactlyOneRawAndOneJpeg()
    {
        using var temp = TestDirectory.Create();
        var lonelyRaw = temp.WriteFile("A.NEF");
        var lonelyJpeg = temp.WriteFile("B.jpg");
        var ambiguousRaw = temp.WriteFile("C.NEF");
        var ambiguousJpg = temp.WriteFile("C.jpg");
        var ambiguousJpeg = temp.WriteFile("C.jpeg");
        var pairedJpeg = temp.WriteFile("D.jpeg");
        var pairedRaw = temp.WriteFile("D.dng");
        var heicBeside = temp.WriteFile("D.heic");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);

        Assert.True(nav.Open(lonelyJpeg));

        Assert.Equal(
            [lonelyRaw, lonelyJpeg, ambiguousJpeg, ambiguousJpg, ambiguousRaw, heicBeside, pairedJpeg],
            nav.Files.Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(pairedRaw, nav.GetPairCompanion(pairedJpeg));
        Assert.Null(nav.GetPairCompanion(heicBeside));
        Assert.Null(nav.GetPairCompanion(ambiguousJpg));
    }

    [Fact]
    public void SwitchPairMember_ShowsTheOtherFileInTheSamePlace()
    {
        using var temp = TestDirectory.Create();
        var first = temp.WriteFile("A.jpg");
        var raw = temp.WriteFile("B.ARW");
        var jpeg = temp.WriteFile("B.jpg");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);
        Assert.True(nav.Open(jpeg));

        Assert.Equal(raw, nav.SwitchPairMember());

        Assert.Equal(raw, nav.CurrentPath);
        Assert.Equal([first, raw], nav.Files);
        Assert.Equal(jpeg, nav.GetPairCompanion(raw));

        Assert.Equal(jpeg, nav.SwitchPairMember());
        Assert.Equal(jpeg, nav.CurrentPath);

        Assert.True(nav.MoveToIndex(0));
        Assert.Null(nav.SwitchPairMember());
        Assert.Equal(first, nav.CurrentPath);
    }

    [Fact]
    public void OpeningTheRawOfAPair_ShowsTheRaw_AndARefreshKeepsIt()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("B.ORF");
        var jpeg = temp.WriteFile("B.jpg");
        temp.WriteFile("C.jpg");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);

        Assert.True(nav.Open(raw));
        Assert.Equal(raw, nav.CurrentPath);
        Assert.Equal(jpeg, nav.GetPairCompanion(raw));

        nav.Refresh();

        Assert.Equal(raw, nav.CurrentPath);
        Assert.Equal(2, nav.Count);
    }

    [Fact]
    public void TurningPairingOnAndOff_RescansTheOpenFolder()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("B.CR2");
        var jpeg = temp.WriteFile("B.JPG");
        using var nav = new DirectoryNavigator();
        Assert.True(nav.Open(raw));
        var raised = 0;
        nav.ListChanged += (_, _) => raised++;

        Assert.True(nav.SetPairRawAndJpeg(true));
        Assert.Equal([raw], nav.Files);
        Assert.Equal(raw, nav.CurrentPath);
        Assert.False(nav.SetPairRawAndJpeg(true));

        Assert.True(nav.SetPairRawAndJpeg(false));
        Assert.Equal(2, nav.Count);
        Assert.Contains(jpeg, nav.Files);
        Assert.Equal(raw, nav.CurrentPath);
        Assert.Equal(2, raised);
    }

    [Fact]
    public void RenamingAndRemovingAPair_KeepTheCompanionInStep()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("B.RAF");
        var jpeg = temp.WriteFile("B.jpg");
        var other = temp.WriteFile("C.jpg");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);
        Assert.True(nav.Open(jpeg));

        var renamedJpeg = Path.Combine(temp.Path, "D.jpg");
        var renamedRaw = Path.Combine(temp.Path, "D.RAF");
        File.Move(jpeg, renamedJpeg);
        File.Move(raw, renamedRaw);
        nav.UpdateCurrentPath(jpeg, renamedJpeg, renamedRaw);

        Assert.Equal(renamedJpeg, nav.CurrentPath);
        Assert.Equal(renamedRaw, nav.GetPairCompanion(renamedJpeg));
        Assert.Null(nav.GetPairCompanion(jpeg));

        Assert.True(nav.RemovePath(renamedJpeg));
        Assert.Null(nav.GetPairCompanion(renamedJpeg));
        Assert.Equal([other], nav.Files);
    }

    [Fact]
    public void ExplicitLists_AreNeverPaired()
    {
        using var temp = TestDirectory.Create();
        var raw = temp.WriteFile("B.CR3");
        var jpeg = temp.WriteFile("B.jpg");
        using var nav = new DirectoryNavigator();
        nav.SetPairRawAndJpeg(true);

        Assert.True(nav.OpenExplicitList([jpeg, raw]));

        Assert.Equal([jpeg, raw], nav.Files);
        Assert.Null(nav.GetPairCompanion(jpeg));
    }
}
