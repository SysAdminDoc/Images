using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Images.Services;

/// <summary>
/// A Border that UI Automation can see. WPF gives a plain Border no automation peer, so an
/// AutomationProperties.Name set on one never reaches a screen reader. This one shows up as a
/// named group around its content, so chips, status surfaces and empty states keep their label.
/// </summary>
public sealed class GroupBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new GroupBorderAutomationPeer(this);

    private sealed class GroupBorderAutomationPeer(GroupBorder owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;

        protected override string GetClassNameCore() => nameof(GroupBorder);
    }
}
