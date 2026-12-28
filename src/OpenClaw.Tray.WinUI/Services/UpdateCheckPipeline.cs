using OpenClaw.Shared;
using OpenClaw.Connection;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OpenClawTray.Services;

internal sealed record UpdateReleaseCandidate(
    string? TagName,
    string? Body,
    bool HasTrustedMetadata,
    bool Draft,
    bool Prerelease,
    bool Published,
    Func<bool> HasCompatibleAsset,
    Action Activate);

internal interface IUpdateCheckBoundary
{
    Task<bool> CheckForUpdatesAsync();

    UpdateReleaseCandidate? GetSelectedRelease();

    IEnumerable<UpdateReleaseCandidate> GetReleaseCandidates();
}

internal sealed record UpdateCheckOutcome(
    bool UpdateFound,
    UpdateReleaseCandidate? SelectedRelease = null,
    string? ActivatedFallbackTag = null);

internal enum ReleaseSecurityClassification
{
    Unverified,
    Ordinary,
    Security,
}

internal static class UpdateReleasePolicy
{
    internal const string OrdinaryMarker =
        "<!-- openclaw-update: ordinary -->";
    internal const string SecurityMarker =
        "<!-- openclaw-update: security-critical -->";

    // Counts marker openings rather than complete comments, so a marker comment that is
    // split across lines, never closed or missing its colon still counts and fails
    // classification closed instead of vanishing. Each exact marker contains exactly one
    // opening.
    private static readonly System.Text.RegularExpressions.Regex MarkerOpeningPattern = new(
        @"<!--\s*openclaw-update",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static ReleaseSecurityClassification Classify(
        UpdateReleaseCandidate? release)
    {
        if (release is not { HasTrustedMetadata: true } ||
            string.IsNullOrWhiteSpace(release.Body))
        {
            return ReleaseSecurityClassification.Unverified;
        }

        var ordinaryMarkerCount = CountMarkers(
            release.Body,
            OrdinaryMarker);
        var securityMarkerCount = CountMarkers(
            release.Body,
            SecurityMarker);

        // Any "openclaw-update:" marker-shaped comment that is not an exact recognized
        // marker (a typo, unknown classification, or other malformed variant) must fail
        // classification closed rather than silently disappear from the counts above. A
        // valid ordinary marker combined with such a malformed marker would otherwise be
        // misread as an unambiguous "ordinary" release.
        var totalMarkerLikeCount = MarkerOpeningPattern.Matches(release.Body).Count;
        if (totalMarkerLikeCount != ordinaryMarkerCount + securityMarkerCount)
        {
            return ReleaseSecurityClassification.Unverified;
        }

        return (ordinaryMarkerCount, securityMarkerCount) switch
        {
            (1, 0) => ReleaseSecurityClassification.Ordinary,
            (0, 1) => ReleaseSecurityClassification.Security,
            _ => ReleaseSecurityClassification.Unverified,
        };
    }

    private static int CountMarkers(string body, string marker)
    {
        var count = 0;
        var startIndex = 0;
        while ((startIndex = body.IndexOf(
                   marker,
                   startIndex,
                   StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            startIndex += marker.Length;
        }

        return count;
    }
}

internal static class CompanionUpdateSuppressionPolicy
{
    public static bool ShouldSuppress(
        GatewayUpdateStatus? gatewayStatus,
        UpdateCheckOutcome update) =>
        update.UpdateFound &&
        UpdateReleasePolicy.Classify(update.SelectedRelease) ==
            ReleaseSecurityClassification.Ordinary &&
        string.Equals(
            gatewayStatus?.EffectiveChannel,
            "extended-stable",
            StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Status for a check that finds the update prompt or install already running.
/// The running prompt owns the known update, so its Available state stays
/// visible (including after Remind Later) instead of being replaced by a
/// busy failure. Only a state with no known update reports the busy failure.
/// </summary>
internal static class UpdateBusyStatusPolicy
{
    internal const string BusyDetail = "an update is already being downloaded or installed";

    public static UpdateCommandCenterInfo ForBusyCheck(
        UpdateCommandCenterInfo? current,
        string currentVersion,
        DateTime checkedAt) =>
        current is { Status: UpdateCommandCenterInfo.AvailableStatus }
            ? current
            : new UpdateCommandCenterInfo
            {
                Status = "Failed",
                CurrentVersion = currentVersion,
                CheckedAt = checkedAt,
                Detail = BusyDetail
            };
}

internal static class GatewayUpdateStatusLookup
{
    public static bool CanQuery(
        bool hasHandshakeSnapshot,
        bool isConnected,
        IReadOnlyList<string> grantedScopes) =>
        hasHandshakeSnapshot &&
        isConnected &&
        OperatorScopeHelper.HasAdminScope(grantedScopes);

    public static async Task<GatewayUpdateStatus?> TryGetAsync(
        Func<Task<GatewayUpdateStatus?>> request,
        Action<Exception>? onUnavailable = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            return await request();
        }
        catch (Exception ex)
        {
            onUnavailable?.Invoke(ex);
            return null;
        }
    }
}

internal static class UpdateCheckPipeline
{
    internal static bool IsAlphaChannelEnabled => string.Equals(
        Environment.GetEnvironmentVariable("OPENCLAW_UPDATE_CHANNEL")?.Trim(),
        "alpha",
        StringComparison.OrdinalIgnoreCase);

    public static async Task<UpdateCheckOutcome> CheckAsync(
        IUpdateCheckBoundary boundary,
        string currentVersion)
    {
        ArgumentNullException.ThrowIfNull(boundary);

        var allowAlpha = IsAlphaChannelEnabled;
        var backendFound = await boundary.CheckForUpdatesAsync();
        if (backendFound && !allowAlpha)
        {
            return new UpdateCheckOutcome(
                UpdateFound: true,
                SelectedRelease: boundary.GetSelectedRelease());
        }

        var selected = SelectNewest(boundary, currentVersion, allowAlpha, _ => true);
        if (selected is null)
            return new UpdateCheckOutcome(UpdateFound: false);

        if (backendFound && string.Equals(
                selected.TagName,
                boundary.GetSelectedRelease()?.TagName,
                StringComparison.Ordinal))
        {
            // Updatum agrees on the winner, but on the alpha channel its releases-ahead list
            // still holds every newer release, and the prompt's notes are formatted from that
            // list oldest first. Narrow it to the offered release so What's New matches.
            selected.Activate();
            return new UpdateCheckOutcome(UpdateFound: true, SelectedRelease: selected);
        }

        // Updatum orders System.Version values, which drop alpha/correction suffixes.
        // Activate our exact winner so its metadata, download and install agree.
        selected.Activate();
        return new UpdateCheckOutcome(
            UpdateFound: true,
            SelectedRelease: selected,
            ActivatedFallbackTag: selected.TagName);
    }

    /// <summary>
    /// Applies extended-stable deferral to a completed check. Returns the outcome
    /// to offer, or null when the update is deferred. When an ordinary winner is
    /// deferred, the newest eligible release that is not explicitly ordinary
    /// (security-critical, or with a missing or ambiguous marker) is activated and
    /// offered instead, so a newer ordinary release cannot hide an update that the
    /// release policy keeps visible.
    /// </summary>
    public static UpdateCheckOutcome? ApplyGatewayPolicy(
        IUpdateCheckBoundary boundary,
        string currentVersion,
        UpdateCheckOutcome outcome,
        GatewayUpdateStatus? gatewayStatus)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(outcome);

        if (!CompanionUpdateSuppressionPolicy.ShouldSuppress(gatewayStatus, outcome))
            return outcome;

        // Only an explicit ordinary marker permits deferral; missing, duplicated or
        // conflicting markers keep the update visible (docs/RELEASING.md).
        var visible = SelectNewest(
            boundary,
            currentVersion,
            IsAlphaChannelEnabled,
            release => UpdateReleasePolicy.Classify(release) !=
                ReleaseSecurityClassification.Ordinary);
        if (visible is null)
            return null;

        visible.Activate();
        return new UpdateCheckOutcome(
            UpdateFound: true,
            SelectedRelease: visible,
            ActivatedFallbackTag: visible.TagName);
    }

    private static UpdateReleaseCandidate? SelectNewest(
        IUpdateCheckBoundary boundary,
        string currentVersion,
        bool allowAlpha,
        Func<UpdateReleaseCandidate, bool> include)
    {
        if (!OpenClawReleaseVersion.TryParse(currentVersion, out var current))
            return null;

        UpdateReleaseCandidate? selected = null;
        var selectedVersion = current;
        foreach (var release in boundary.GetReleaseCandidates())
        {
            if (release.Draft ||
                (!allowAlpha && release.Prerelease) ||
                !release.Published ||
                !OpenClawReleaseVersion.TryParse(release.TagName, out var version) ||
                (!allowAlpha && version.Alpha is not null) ||
                version.CompareTo(selectedVersion) <= 0 ||
                !include(release) ||
                !release.HasCompatibleAsset())
            {
                continue;
            }

            selected = release;
            selectedVersion = version;
        }

        return selected;
    }
}
