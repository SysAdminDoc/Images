using System.IO;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class AboutWindowTests
{
    [Fact]
    public void ClearThumbnailCache_ClearsAtOnceAndUndoPutsTheThumbnailsBack()
    {
        using var temp = TestDirectory.Create();
        var thumb = WriteThumb(temp);
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path => MagickSafeReader.Read(path));

        WindowThread.Run(async () =>
        {
            var window = new AboutWindow(cache);
            try
            {
                await window.ClearThumbnailCacheAsync();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

                Assert.False(File.Exists(thumb));
                Assert.True(window.StatusUndo.IsAvailable);
                var undoButton = Assert.IsType<Button>(window.FindName("StatusUndoButton"));
                Assert.Same(window.StatusUndo.UndoCommand, undoButton.Command);

                undoButton.Command.Execute(null);

                Assert.Equal("thumb", File.ReadAllText(thumb));
                Assert.False(window.StatusUndo.IsAvailable);
                Assert.Equal(
                    Localization.Strings.AboutThumbnailCacheRestored,
                    Assert.IsType<TextBlock>(window.FindName("UpdateStatusText")).Text);
            }
            finally
            {
                Close(window);
            }
        });

        Assert.Empty(Directory.GetDirectories(temp.Path, "thumbs.cleared-*"));
    }

    [Fact]
    public void ClearThumbnailCache_DeletesTheMovedCopyOnceTheUndoWindowEnds()
    {
        using var temp = TestDirectory.Create();
        var thumb = WriteThumb(temp);
        var cache = new ThumbnailCache(Path.Combine(temp.Path, "thumbs"), path => MagickSafeReader.Read(path));

        WindowThread.Run(async () =>
        {
            var window = new AboutWindow(cache);
            try
            {
                await window.ClearThumbnailCacheAsync();
                Assert.Single(Directory.GetDirectories(temp.Path, "thumbs.cleared-*"));
            }
            finally
            {
                // Closing the window ends the Undo window.
                Close(window);
            }
        });

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (Directory.GetDirectories(temp.Path, "thumbs.cleared-*").Length > 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(50);

        Assert.Empty(Directory.GetDirectories(temp.Path, "thumbs.cleared-*"));
        Assert.False(File.Exists(thumb));
    }

    /// <summary>
    /// Closes the window and lets go of the app-wide network activity list it showed, so tests on
    /// other threads can still change that list.
    /// </summary>
    private static void Close(AboutWindow window)
    {
        window.Close();
        ((CollectionView)CollectionViewSource.GetDefaultView(NetworkEgressService.Entries)).DetachFromSourceCollection();
    }

    private static string WriteThumb(TestDirectory temp)
    {
        var path = Path.Combine(temp.Path, "thumbs", "ab", "abcdef.webp");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "thumb");
        return path;
    }

}
