// Bounds passive Gateway-provided link-reader text before it reaches the Markdown renderer.
// Usage: TryParseDocument(response, requestedUri, out var document);
using System.Text.Json;

namespace OpenClawTray.Chat;

internal sealed record ChatLinkReaderDocument(
    string Title,
    string? Subtitle,
    string? Author,
    string? Badge,
    string Body,
    bool Stale);

internal sealed record ChatLinkPreview(string? Title, string? Description, string? Author, string? Badge);

internal static class ChatLinkReaderResponseParser
{
    private const int MaximumTitleLength = 1024;
    private const int MaximumBodyLength = 80_000;

    internal static bool TryParseDocument(JsonElement response, Uri requestedUri, out ChatLinkReaderDocument? document)
    {
        document = null;
        if (response.ValueKind != JsonValueKind.Object ||
            !ReadString(response, "url", 8192, out var responseUrl) ||
            !MatchesRequestedResource(responseUrl, requestedUri) ||
            !ReadString(response, "title", MaximumTitleLength, out var title) ||
            !response.TryGetProperty("body", out var bodyValue) ||
            bodyValue.ValueKind != JsonValueKind.String ||
            bodyValue.GetString()!.Length > MaximumBodyLength ||
            !ReadOptionalString(response, "subtitle", 400, out var subtitle) ||
            !ReadOptionalString(response, "author", 180, out var author) ||
            !ReadOptionalBadge(response, out var badge) ||
            !ReadOptionalBoolean(response, "stale", out var stale))
            return false;

        document = new(title, subtitle, author, badge, bodyValue.GetString()!, stale);
        return true;
    }

    internal static bool TryParsePreview(JsonElement response, Uri requestedUri, out ChatLinkPreview? preview)
    {
        preview = null;
        if (response.ValueKind != JsonValueKind.Object ||
            !ReadString(response, "url", 8192, out var responseUrl) ||
            !MatchesRequestedResource(responseUrl, requestedUri) ||
            !ReadOptionalString(response, "title", MaximumTitleLength, out var title) ||
            !ReadOptionalString(response, "description", 400, out var description) ||
            !ReadOptionalString(response, "subtitle", 400, out var subtitle) ||
            !ReadOptionalString(response, "author", 180, out var author) ||
            !ReadOptionalBadge(response, out var badge))
            return false;

        preview = new(title, description ?? subtitle, author, badge);
        return true;
    }

    internal static bool TryParsePagePreview(JsonElement response, out ChatLinkPreview? preview)
    {
        preview = null;
        if (response.ValueKind != JsonValueKind.Object ||
            !ReadOptionalString(response, "title", MaximumTitleLength, out var title) ||
            !ReadOptionalString(response, "description", 400, out var description))
            return false;
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description))
            return false;
        preview = new(title, description, null, null);
        return true;
    }

    private static bool MatchesRequestedResource(string responseUrl, Uri requestedUri)
    {
        if (!Uri.TryCreate(responseUrl, UriKind.Absolute, out var responseUri) ||
            responseUri.UserInfo.Length > 0 ||
            requestedUri.UserInfo.Length > 0)
            return false;

        try
        {
            return string.Equals(responseUri.Scheme, requestedUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(responseUri.IdnHost, requestedUri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                responseUri.Port == requestedUri.Port &&
                string.Equals(responseUri.AbsolutePath, requestedUri.AbsolutePath, StringComparison.Ordinal) &&
                string.Equals(responseUri.Query, requestedUri.Query, StringComparison.Ordinal);
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool ReadString(JsonElement value, string name, int maximumLength, out string text)
    {
        text = string.Empty;
        if (!value.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(element.GetString()) ||
            element.GetString()!.Length > maximumLength)
            return false;
        text = element.GetString()!;
        return true;
    }

    private static bool ReadOptionalString(JsonElement value, string name, int maximumLength, out string? text)
    {
        text = null;
        if (!value.TryGetProperty(name, out var element))
            return true;
        if (element.ValueKind != JsonValueKind.String ||
            element.GetString()!.Length > maximumLength)
            return false;
        text = element.GetString();
        return true;
    }

    private static bool ReadOptionalBadge(JsonElement value, out string? badge)
    {
        badge = null;
        if (!value.TryGetProperty("badge", out var element))
            return true;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        if (!element.TryGetProperty("label", out var label))
            return true;
        if (label.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(label.GetString()) ||
            label.GetString()!.Length > 128)
            return false;
        badge = label.GetString();
        return true;
    }

    private static bool ReadOptionalBoolean(JsonElement value, string name, out bool result)
    {
        result = false;
        if (!value.TryGetProperty(name, out var element))
            return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        result = element.GetBoolean();
        return true;
    }
}
