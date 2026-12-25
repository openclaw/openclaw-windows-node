// Decides where a "not connected" recovery action (the desktop lobster's
// Open Connection) sends the user.
//
// Usage:
//   if (ConnectionRecoveryPolicy.ShouldResumeSetup(setupOpen, requiresSetup, hasActiveGateway))
//       setupWindow.BringToFrontForSetupLaunch();
//   else
//       ShowHub("connection");

namespace OpenClawTray.Services;

/// <summary>
/// Chooses between resuming an open setup window and Connection settings.
/// Unfinished Gateway onboarding has no active Gateway (setup activates its record
/// only on completion), so Connection settings would offer a different setup path.
/// A setup window opened for an active Gateway (Local AI setup, or re-running setup)
/// must not hide Connection settings when that Gateway disconnects.
/// </summary>
internal static class ConnectionRecoveryPolicy
{
    public static bool ShouldResumeSetup(bool setupWindowOpen, bool requiresSetup, bool hasActiveGateway) =>
        setupWindowOpen && (requiresSetup || !hasActiveGateway);
}
