using System.IO;
using System.Windows;
using Images.Services;

namespace Images.Tests;

public sealed class FileDragOutTests
{
    [Fact]
    public void ATileOfTheSelectionDragsTheSelection_AsACopyOfTheFilesThatStillExist()
    {
        using var temp = TestDirectory.Create();
        var paths = Enumerable.Range(0, 1000).Select(i => Path.Combine(temp.Path, $"IMG_{i:0000}.jpg")).ToArray();
        foreach (var path in paths)
            File.WriteAllBytes(path, [0xFF, 0xD8]);
        var gone = Path.Combine(temp.Path, "deleted.jpg");

        var selected = new System.Collections.ArrayList(paths);
        Assert.Equal(paths, FileDragOut.PathsToDrag(selected, paths[500], item => (string)item));
        Assert.Equal([gone], FileDragOut.PathsToDrag(selected, gone, item => (string)item));
        Assert.Equal([paths[3]], FileDragOut.PathsToDrag(new System.Collections.ArrayList { paths[3] }, paths[3], item => (string)item));

        var data = FileDragOut.CreateData([.. paths, gone, paths[0]]);
        var dropped = data.GetFileDropList().Cast<string>().ToArray();
        Assert.Equal(paths, dropped);
        var effect = Assert.IsType<MemoryStream>(data.GetData("Preferred DropEffect"));
        Assert.Equal((int)DragDropEffects.Copy, BitConverter.ToInt32(effect.ToArray()));
        Assert.All(paths, path => Assert.True(File.Exists(path)));
    }
}
