using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class ChoiceListAutomationTests
{
    // A list item's automation name falls back to the data item's ToString, so a choice record without
    // one is read out as its type and fields even though DisplayMemberPath shows the label on screen.
    [Fact]
    public void ChoiceRecords_AreReadOutByTheirLabel()
    {
        WindowThread.Run(() =>
        {
            Assert.Equal(["Five stars"], ItemNames([new SmartRuleChoice("5", "Five stars")], nameof(SmartRuleChoice.Label)));
            Assert.Equal(["Newest"], ItemNames([new DuplicateKeepChoice("Newest", "newest")], nameof(DuplicateKeepChoice.DisplayName)));
        });
    }

    private static List<string> ItemNames(object[] items, string displayMember)
    {
        var combo = new ComboBox { ItemsSource = items, DisplayMemberPath = displayMember };
        var window = new Window
        {
            Content = combo,
            Width = 240,
            Height = 80,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        try
        {
            window.Show();
            // The item peers exist once the drop-down has made its item containers.
            combo.IsDropDownOpen = true;
            combo.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var peer = UIElementAutomationPeer.CreatePeerForElement(combo);
            return [.. (peer.GetChildren() ?? []).OfType<ItemAutomationPeer>().Select(child => child.GetName())];
        }
        finally
        {
            window.Close();
        }
    }
}
