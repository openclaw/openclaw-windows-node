// Parses read-only link-reader capabilities advertised by the Gateway hello.
// Consumers must still check the current connection's method and operator scope before every RPC.
// Usage: var readers = ControlUiLinkReaderAdvertisement.Parse(helloPayload);
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared;

/// <summary>A bounded, passive plugin link-reader descriptor from the current Gateway hello.</summary>
public sealed record ControlUiLinkReaderDescriptor(
    string PluginId,
    string Id,
    string Label,
    string? Icon,
    IReadOnlyList<string> Hosts,
    string PathPattern,
    string DetailMethod,
    string? PreviewMethod,
    string? ImageMethod,
    bool SessionScoped,
    bool Progressive);

/// <summary>Validates optional Gateway-advertised plugin link readers without failing the handshake.</summary>
public static class ControlUiLinkReaderAdvertisement
{
    private const int MaximumDescriptors = 64;

    /// <summary>Returns only bounded descriptors whose host and anchored path pattern are valid.</summary>
    public static IReadOnlyList<ControlUiLinkReaderDescriptor> Parse(JsonElement hello)
    {
        if (hello.ValueKind != JsonValueKind.Object ||
            !hello.TryGetProperty("controlUiLinkReaders", out var readers) ||
            readers.ValueKind != JsonValueKind.Array)
            return Array.Empty<ControlUiLinkReaderDescriptor>();

        var parsed = new List<ControlUiLinkReaderDescriptor>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reader in readers.EnumerateArray().Take(MaximumDescriptors))
        {
            if (!TryParse(reader, out var descriptor) ||
                !identities.Add($"{descriptor.PluginId}:{descriptor.Id}"))
                continue;
            parsed.Add(descriptor);
        }
        return parsed.AsReadOnly();
    }

    private static bool TryParse(JsonElement value, out ControlUiLinkReaderDescriptor descriptor)
    {
        descriptor = null!;
        if (value.ValueKind != JsonValueKind.Object ||
            !ReadBoundedString(value, "pluginId", 128, out var pluginId) ||
            !ReadBoundedString(value, "id", 128, out var id) ||
            !ReadBoundedString(value, "label", 256, out var label) ||
            !value.TryGetProperty("linkReader", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("hosts", out var hostsValue) ||
            hostsValue.ValueKind != JsonValueKind.Array ||
            hostsValue.GetArrayLength() is < 1 or > 16 ||
            !ReadBoundedString(metadata, "pathPattern", 1024, out var pathPattern) ||
            !IsAnchoredPattern(pathPattern) ||
            !ReadBoundedString(metadata, "detailMethod", 128, out var detailMethod))
            return false;

        var hosts = new List<string>();
        foreach (var hostValue in hostsValue.EnumerateArray())
        {
            if (hostValue.ValueKind != JsonValueKind.String ||
                !IsExactLowercaseDnsHost(hostValue.GetString()))
                return false;
            var host = hostValue.GetString()!;
            if (!hosts.Contains(host, StringComparer.Ordinal))
                hosts.Add(host);
        }
        if (hosts.Count == 0)
            return false;

        var previewMethod = OptionalBoundedString(metadata, "previewMethod", 128);
        var imageMethod = OptionalBoundedString(metadata, "imageMethod", 128);
        if (IsInvalidOptionalString(metadata, "previewMethod", 128) ||
            IsInvalidOptionalString(metadata, "imageMethod", 128) ||
            !OptionalBoolean(metadata, "sessionScoped", out var sessionScoped) ||
            !OptionalBoolean(metadata, "progressive", out var progressive))
            return false;
        var icon = OptionalBoundedString(value, "icon", 128);
        if (IsInvalidOptionalString(value, "icon", 128))
            return false;

        descriptor = new ControlUiLinkReaderDescriptor(pluginId, id, label, icon,
            hosts.AsReadOnly(), pathPattern, detailMethod, previewMethod, imageMethod,
            sessionScoped, progressive);
        return true;
    }

    private static bool ReadBoundedString(JsonElement value, string property, int maximumLength, out string text)
    {
        text = string.Empty;
        if (!value.TryGetProperty(property, out var element) ||
            element.ValueKind != JsonValueKind.String)
            return false;
        var candidate = element.GetString();
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > maximumLength ||
            !string.Equals(candidate, candidate.Trim(), StringComparison.Ordinal))
            return false;
        text = candidate;
        return true;
    }

    private static string? OptionalBoundedString(JsonElement value, string property, int maximumLength)
    {
        if (!value.TryGetProperty(property, out var element))
            return null;
        return element.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(element.GetString()) &&
            element.GetString()!.Length <= maximumLength &&
            string.Equals(element.GetString(), element.GetString()!.Trim(), StringComparison.Ordinal)
                ? element.GetString()
                : null;
    }

    private static bool IsInvalidOptionalString(JsonElement value, string property, int maximumLength) =>
        value.TryGetProperty(property, out var element) &&
        (element.ValueKind != JsonValueKind.String ||
         string.IsNullOrWhiteSpace(element.GetString()) ||
         element.GetString()!.Length > maximumLength ||
         !string.Equals(element.GetString(), element.GetString()!.Trim(), StringComparison.Ordinal));

    private static bool OptionalBoolean(JsonElement value, string property, out bool result)
    {
        result = false;
        if (!value.TryGetProperty(property, out var element))
            return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        result = element.GetBoolean();
        return true;
    }

    private static bool IsExactLowercaseDnsHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        host.Length <= 253 &&
        host == host.ToLowerInvariant() &&
        !host.EndsWith(".", StringComparison.Ordinal) &&
        Uri.CheckHostName(host) == UriHostNameType.Dns &&
        !host.Contains('*');

    private static bool IsAnchoredPattern(string pattern)
    {
        if (pattern.Length is < 2 or > 1024 || pattern[0] != '^' || pattern[^1] != '$')
            return false;
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

}
