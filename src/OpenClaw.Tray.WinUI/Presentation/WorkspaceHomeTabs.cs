// <summary>
// Pure owner of the Home page tab strip: "Home" (the selected agent's main chat) and "Ask OpenClaw"
// (the Gateway's built-in setup and repair helper). It decides when the strip shows, which tab a
// destination selects, and where opening Home lands. WorkspaceWindow only applies the result.
// Usage:
//   var selected = WorkspaceHomeTabs.SelectedTab(destination, homeSessionKey, helperAvailable);
//   var home = WorkspaceHomeTabs.ResolveHome(settings.HomeTabFor(gatewayId), helperAvailable, homeSessionKey);
// </summary>

namespace OpenClawTray.Presentation;

public enum WorkspaceHomeTab
{
    Home,
    AskOpenClaw,
}

internal static class WorkspaceHomeTabs
{
    public const string HomeTag = "home";
    public const string AskOpenClawTag = "ask-openclaw";

    public static string Tag(WorkspaceHomeTab tab) =>
        tab == WorkspaceHomeTab.AskOpenClaw ? AskOpenClawTag : HomeTag;

    /// <summary>Reads a stored tag. Anything other than the Ask OpenClaw tag means Home.</summary>
    public static WorkspaceHomeTab Parse(string? tag) =>
        string.Equals(tag?.Trim(), AskOpenClawTag, StringComparison.Ordinal) ? WorkspaceHomeTab.AskOpenClaw : WorkspaceHomeTab.Home;

    /// <summary>
    /// The tab <paramref name="destination"/> selects, or null when the strip is hidden. The strip belongs to the
    /// main chat and the helper only; other sessions stay plain chats. A shown helper keeps the strip during a
    /// transient disconnect so the user can still return to Home.
    /// </summary>
    public static WorkspaceHomeTab? SelectedTab(WorkspaceDestination destination, string? homeSessionKey, bool helperAvailable)
    {
        if (destination.Page == WorkspacePageId.AskOpenClaw)
            return WorkspaceHomeTab.AskOpenClaw;
        if (!helperAvailable || destination.Page != WorkspacePageId.Home)
            return null;
        return destination.SessionKey is null || string.Equals(destination.SessionKey, homeSessionKey, StringComparison.Ordinal)
            ? WorkspaceHomeTab.Home
            : null;
    }

    /// <summary>The destination for one tab. Home resolves to the selected agent's main chat.</summary>
    public static WorkspaceDestination Destination(WorkspaceHomeTab tab, string? homeSessionKey) =>
        tab == WorkspaceHomeTab.AskOpenClaw
            ? new(WorkspacePageId.AskOpenClaw)
            : new(WorkspacePageId.Home, homeSessionKey);

    /// <summary>
    /// Where opening Home lands: the remembered tab when the helper is offered, otherwise the main chat.
    /// Falling back never rewrites the remembered preference.
    /// </summary>
    public static WorkspaceDestination ResolveHome(WorkspaceHomeTab preferred, bool helperAvailable, string? homeSessionKey) =>
        Destination(preferred == WorkspaceHomeTab.AskOpenClaw && helperAvailable ? WorkspaceHomeTab.AskOpenClaw : WorkspaceHomeTab.Home,
            homeSessionKey);

    /// <summary>
    /// A connected Gateway that does not offer the helper drops it from history; a disconnected one keeps it so
    /// the helper view can show its reconnecting state.
    /// </summary>
    public static bool ShouldPruneHelper(bool connected, bool helperAvailable) => connected && !helperAvailable;
}
