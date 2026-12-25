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
