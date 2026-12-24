using System.Threading;
using System.Windows;
using System.Windows.Controls;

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
}
