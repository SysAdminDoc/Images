using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Images.Services;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class ImportInboxWindowTests
{
    [Fact]
    public void SetBusy_DisablesDestinationChooser()
    {
        WindowThread.Run(() =>
        {
            var window = new ImportInboxWindow();
            try
            {
                var chooseDestination = Assert.IsType<Button>(window.FindName("ChooseDestinationButton"));

                window.SetBusy(true);
                Assert.False(chooseDestination.IsEnabled);

                window.SetBusy(false);
                Assert.True(chooseDestination.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RecycleSelected_SendsAtOnceAndUndoPutsTheFilesAndRowsBack()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "card")).FullName;
        var first = Path.Combine(source, "a.jpg");
        var second = Path.Combine(source, "b.jpg");
        File.WriteAllBytes(first, [1, 2, 3]);
        File.WriteAllBytes(second, [4, 5, 6, 7]);
        var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var deleteService = new RecycleBinDeleteService(
            sendToRecycleBin: path =>
            {
                var recycled = Path.Combine(bin, "$R" + Path.GetFileName(path));
                File.Move(path, recycled);
                return recycled;
            },
            recoveryCenter: recovery);

        WindowThread.Run(async () =>
        {
            var window = new ImportInboxWindow(deleteService, recovery);
            try
            {
                window.AddSource(source);
                await window.ReloadAsync();
                var list = Assert.IsType<ListBox>(window.FindName("InboxList"));
                Assert.Equal(2, list.Items.Count);

                list.SelectAll();
                await window.RecycleSelectedAsync();

                Assert.False(File.Exists(first));
                Assert.False(File.Exists(second));
                Assert.Empty(list.Items);
                Assert.True(window.StatusUndo.IsAvailable);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var undoButton = Assert.IsType<Button>(window.FindName("StatusUndoButton"));
                Assert.Same(window.StatusUndo.UndoCommand, undoButton.Command);

                undoButton.Command.Execute(null);

                // The restore message names a recycled file that went missing or changed, so check it first.
                var status = Assert.IsType<TextBlock>(window.FindName("StatusText")).Text;
                Assert.Equal(Images.Localization.Strings.Format(nameof(Images.Localization.Strings.RecoveryCenterBatchRestoredFormat), 2, "s"), status);
                Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(first));
                Assert.Equal(new byte[] { 4, 5, 6, 7 }, File.ReadAllBytes(second));
                Assert.Equal(2, list.Items.Count);
                Assert.False(window.StatusUndo.IsAvailable);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
