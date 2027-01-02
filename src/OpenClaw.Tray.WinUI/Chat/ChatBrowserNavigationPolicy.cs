using System.Text.Json;
using OpenClaw.Shared.Dashboards;

namespace OpenClawTray.Chat;

internal static class ChatBrowserNavigationPolicy
{
    internal static bool ShouldInitializeTab(
        bool isLoaded,
        bool profileVerified,
        string? profileId,
        bool isClosed,
        bool initializationStarted) =>
        isLoaded && profileVerified && profileId is not null && !isClosed && !initializationStarted;

    internal static bool ShouldCloseTabsAfterUnload(bool isLoaded) => !isLoaded;

    internal static Uri ActiveAddressUri(Uri? pendingUri, string? requestedUri, Uri modelUri) =>
        pendingUri is { } pending && IsAllowed(pending)
            ? pending
            : Uri.TryCreate(requestedUri, UriKind.Absolute, out var requested) && IsAllowed(requested)
                ? requested
                : modelUri;

    internal static Uri ResolveFailedNavigationAddress(Uri? sourceUri, string? requestedUri, Uri lastGoodUri) =>
        sourceUri is { } source && IsAllowed(source)
            ? source
            : ActiveAddressUri(null, requestedUri, lastGoodUri);

    internal static bool IsAllowed(Uri? uri) =>
        uri is { IsAbsoluteUri: true, UserInfo.Length: 0 } &&
        uri.AbsoluteUri.Length <= 8192 &&
        uri.Scheme is "http" or "https";

    internal static bool IsAllowedPopup(bool isUserInitiated, Uri? uri) =>
        isUserInitiated && IsAllowed(uri);

    internal static Uri? WebChatLink(string? source, string? chatUrl, string messageJson)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var sender) ||
            !Uri.TryCreate(chatUrl, UriKind.Absolute, out var gateway) ||
            !BoardWidgetUrlPolicy.SameOrigin(sender, gateway))
            return null;
        using var document = JsonDocument.Parse(messageJson);
        var message = document.RootElement;
        return message.ValueKind == JsonValueKind.Object &&
            Text("type") == "open-link" && Text("target") == "external" &&
            Uri.TryCreate(Text("url"), UriKind.Absolute, out var uri) && IsAllowed(uri) ? uri : null;

        string? Text(string name) =>
            message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }

    internal static bool ShouldShowPopupTabLimitNotice(
        bool isUserInitiated,
        Uri? uri,
        bool panelAccepted,
        bool tabLimitReached) =>
        IsAllowedPopup(isUserInitiated, uri) && !panelAccepted && tabLimitReached;

    internal static string TabKey(Uri uri)
    {
        if (!IsAllowed(uri))
            throw new ArgumentException("Only absolute HTTP and HTTPS URLs are allowed.", nameof(uri));
        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri.AbsoluteUri;
    }
}
