using System.Diagnostics;
using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class FolderWalkerTests
{
    [Fact]
    public void Walk_ListsEachFileOnce_AndEnds_WhenAJunctionPointsBackAtItsParent()
    {
        using var temp = TestDirectory.Create();
        var album = Directory.CreateDirectory(Path.Combine(temp.Path, "album")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(album, "2024", "june")).FullName;
        File.WriteAllText(Path.Combine(album, "cover.jpg"), "a");
        File.WriteAllText(Path.Combine(nested, "beach.jpg"), "b");
        CreateJunction(Path.Combine(nested, "back-to-album"), album);

        var unreadable = 0;
        var found = FolderWalker.EnumerateFiles(album, (_, _) => unreadable++)
            .Select(path => Path.GetRelativePath(album, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["2024\\june\\beach.jpg", "cover.jpg"], found);
        Assert.Equal(0, unreadable);
        Assert.True(FolderWalker.IsLink(new DirectoryInfo(Path.Combine(nested, "back-to-album"))));
        Assert.False(FolderWalker.IsLink(new DirectoryInfo(nested)));
    }

    // V140-212: the Recycle Bin, System Volume Information and the "._" files macOS leaves on
    // cards and shares aren't photos, whatever their extensions say.
    [Fact]
    public void Walk_SkipsTheRecycleBinSystemVolumeInformationAndDotUnderscoreFiles()
    {
        using var temp = TestDirectory.Create();
        var card = Directory.CreateDirectory(Path.Combine(temp.Path, "card")).FullName;
        File.WriteAllText(Path.Combine(card, "a.jpg"), "a");
        File.WriteAllText(Path.Combine(card, "._a.jpg"), "finder");
        var bin = Directory.CreateDirectory(Path.Combine(card, "$RECYCLE.BIN", "S-1-5-21")).FullName;
        File.WriteAllText(Path.Combine(bin, "$RABC123.jpg"), "deleted");
        File.WriteAllText(Path.Combine(bin, "$IABC123.jpg"), "record");
        var system = Directory.CreateDirectory(Path.Combine(card, "System Volume Information")).FullName;
        File.WriteAllText(Path.Combine(system, "restore.jpg"), "s");

        var found = FolderWalker.EnumerateFiles(card)
            .Select(path => Path.GetRelativePath(card, path))
            .ToArray();

        Assert.Equal(["a.jpg"], found);
    }

    private static void CreateJunction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit(30_000);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "The junction was not created.");
    }
}
