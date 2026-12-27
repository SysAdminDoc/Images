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

    // V140-264: Synology and QNAP shares keep thumbnails, recycle bins and snapshots in folders
    // full of copies of the photos beside them. The catalog and every scan walk through here.
    [Fact]
    public void Walk_SkipsSynologyAndQnapSystemFolders_InAnyCase()
    {
        using var temp = TestDirectory.Create();
        var share = Directory.CreateDirectory(Path.Combine(temp.Path, "share")).FullName;
        File.WriteAllText(Path.Combine(share, "a.jpg"), "a");
        string[] systemFolders = ["@eaDir", "#recycle", "#snapshot", "@Recycle", "@Recently-Snapshot", "@__thumb"];
        foreach (var name in systemFolders)
        {
            foreach (var (year, spelling) in new[] { ("2024", name), ("2023", name.ToUpperInvariant()) })
            {
                var inner = Directory.CreateDirectory(Path.Combine(share, year, spelling, "a.jpg")).FullName;
                File.WriteAllText(Path.Combine(inner, "SYNOPHOTO_THUMB_XL.jpg"), "copy");
                File.WriteAllText(Path.Combine(share, year, spelling, "copy.jpg"), "copy");
            }
        }
        File.WriteAllText(Path.Combine(share, "2024", "b.jpg"), "b");
        File.WriteAllText(Path.Combine(share, "2023", "c.jpg"), "c");

        var found = FolderWalker.EnumerateFiles(share)
            .Select(path => Path.GetRelativePath(share, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["2023\\c.jpg", "2024\\b.jpg", "a.jpg"], found);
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
