// Announces the result of a user action to screen readers without moving focus.
// Usage: AutomationAnnouncer.Announce(this, LocalizationHelper.GetString("Saved"), isError: false);
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Media;

namespace OpenClawTray.Helpers;

/// <summary>
/// Raises one UIA notification for an action result. Screen readers often ignore live-region changes on
/// collapsed InfoBars or plain TextBlocks, so result surfaces call this after updating their visible text.
/// Pass the invoking control or the page; the nearest ancestor with an automation peer raises the event.
/// InfoBars already raise their own opened notification, so do not announce them again here.
/// </summary>
internal static class AutomationAnnouncer
{
    private const string ActivityId = "OpenClawActionResult";

    public static void Announce(UIElement source, string? message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        // Pages and panels have no automation peer, so raise from the nearest ancestor that does.
        for (DependencyObject? node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not UIElement element)
                continue;
            var peer = FrameworkElementAutomationPeer.FromElement(element)
                ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
            if (peer is null)
                continue;
            peer.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted,
                isError ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
                message,
                ActivityId);
            return;
        }
    }
}
