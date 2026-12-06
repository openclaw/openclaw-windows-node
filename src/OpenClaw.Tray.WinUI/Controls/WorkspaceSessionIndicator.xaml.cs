using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClawTray.Presentation;

namespace OpenClawTray.Controls;

/// <summary>
/// The web sidebar's leading session state (openclaw/openclaw ui session-presentation.tsx
/// renderSessionLeadingState). Create one per row projection.
/// </summary>
public sealed partial class WorkspaceSessionIndicator : UserControl
{
    internal WorkspaceSessionIndicator(WorkspaceSession session)
    {
        InitializeComponent();
        // A pending question replaces the run ring; failure and named icons keep it around them.
        SessionStrokeIcon? artwork = session.IsAwaitingAnswer ? WaitingHand
            : session.HasRunError ? RunError
            : SessionStrokeIcon.ForSessionIcon(session.Icon) is not SessionStrokeIconKind.None and var kind
                ? WithKind(Glyph, kind)
                : null;
        if (artwork is not null)
            artwork.Visibility = Visibility.Visible;

        if (session.IsWorking && !session.IsAwaitingAnswer)
            ShowRun(artwork is not null);
        else if (!session.IsWorking && session.IsUnread)
            (artwork is null ? Unread : UnreadBadge).Visibility = Visibility.Visible;
    }

    private static SessionStrokeIcon WithKind(SessionStrokeIcon icon, SessionStrokeIconKind kind)
    {
        icon.Kind = kind;
        return icon;
    }

    private void ShowRun(bool aroundArtwork)
    {
        // Around artwork the 24-DIP ring overhangs the 20-DIP slot through negative margins, so the
        // slot's layout clip cannot cut it.
        Ring.Width = Ring.Height = aroundArtwork ? 24 : 14;
        Ring.Margin = new Thickness(aroundArtwork ? -2 : 0);
        Ring.Visibility = Visibility.Visible;
    }
}
