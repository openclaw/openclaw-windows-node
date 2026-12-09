using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenClawTray.Services;

internal sealed record ConfigEditorSnapshot(JsonElement Root, string? BaseHash)
{
    public static ConfigEditorSnapshot Empty { get; } = new(default, null);

    public bool HasRoot => Root.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null;
}

internal static class ConfigEditorModel
{
    internal static JsonElement? ResolveChildForTree(JsonElement? parent, string name)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(name, out var child))
            return null;

        return child;
    }

    internal static bool TryResolveOpaqueAncestor(
        JsonElement root, string path, out string ancestorPath, out JsonElement ancestor)
    {
        ancestorPath = "";
        ancestor = default;
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty(segments[i], out current))
                return false;

            if (current.ValueKind == JsonValueKind.Object)
                continue;

            ancestorPath = string.Join('.', segments[..(i + 1)]);
            ancestor = current;
            return true;
        }

        return false;
    }

    internal static JsonElement? ResolveSchemaAtPath(JsonElement schema, string path)
    {
        var current = schema;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty("properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object ||
                !properties.TryGetProperty(segment, out current))
                return null;
        }
        return current;
    }

    internal static string? ResolveSearchSection(JsonElement schema, string path)
    {
        if (ResolveSchemaAtPath(schema, path) is null) return null;
        var section = path;
        while (true)
        {
            var node = ResolveSchemaAtPath(schema, section);
            if (node is { ValueKind: JsonValueKind.Object } value &&
                value.TryGetProperty("properties", out var properties) &&
                properties.ValueKind == JsonValueKind.Object)
                return section;
            if (section.Length == 0) return null;
            var separator = section.LastIndexOf('.');
            section = separator < 0 ? "" : section[..separator];
        }
    }

    public static ConfigEditorSnapshot CaptureSnapshot(JsonElement configResponse)
    {
        var root = ExtractConfigRoot(configResponse);
        var baseHash = ExtractBaseHash(configResponse);
        return new ConfigEditorSnapshot(root.Clone(), baseHash);
    }

    public static JsonElement ExtractConfigRoot(JsonElement configResponse)
    {
        if (configResponse.TryGetProperty("parsed", out var parsed))
            return parsed;
        if (configResponse.TryGetProperty("config", out var config))
            return config;
        return configResponse;
    }

    public static string? ExtractBaseHash(JsonElement configResponse)
    {
        if (configResponse.TryGetProperty("baseHash", out var baseHash) &&
            baseHash.ValueKind == JsonValueKind.String)
            return baseHash.GetString();

        if (configResponse.TryGetProperty("hash", out var hash) &&
            hash.ValueKind == JsonValueKind.String)
            return hash.GetString();

        if (configResponse.TryGetProperty("raw", out var raw) &&
            raw.ValueKind == JsonValueKind.String &&
            raw.GetString() is { } rawContent)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(rawContent);
            var computedHash = System.Security.Cryptography.SHA256.HashData(bytes);
            return Convert.ToHexStringLower(computedHash);
        }

        return null;
    }

    public static JsonElement ApplyChanges(JsonElement root, IReadOnlyDictionary<string, object?> changes)
    {
        var node = JsonNode.Parse(root.GetRawText()) ?? new JsonObject();
        foreach (var (path, value) in changes)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            if (value?.GetType() == typeof(object))
                continue;

            SetPath(node, path, JsonSerializer.SerializeToNode(value));
        }

        using var document = JsonDocument.Parse(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return document.RootElement.Clone();
    }

    public static Dictionary<string, object?> RelativeChangesFor(
        string sectionPath,
        IReadOnlyDictionary<string, object?> changes)
    {
        var relative = new Dictionary<string, object?>(StringComparer.Ordinal);
        var prefix = string.IsNullOrEmpty(sectionPath) ? "" : sectionPath + ".";

        foreach (var (path, value) in changes)
        {
            if (string.IsNullOrEmpty(sectionPath))
            {
                relative[path] = value;
            }
            else if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                relative[path[prefix.Length..]] = value;
            }
        }

        return relative;
    }

    public static JsonElement ApplyRelativeChanges(
        JsonElement section,
        string sectionPath,
        IReadOnlyDictionary<string, object?> changes)
    {
        var relative = RelativeChangesFor(sectionPath, changes);
        return relative.Count == 0 ? section.Clone() : ApplyChanges(section, relative);
    }

    /// <summary>
    /// Applies draft baselines to a section. A null baseline means the path was absent, so its key is
    /// removed rather than written as JSON null, which would hide the schema default it showed.
    /// </summary>
    public static JsonElement ApplyRelativeBaselines(
        JsonElement section,
        string sectionPath,
        IReadOnlyDictionary<string, object?> baselines)
    {
        var relative = RelativeChangesFor(sectionPath, baselines);
        if (relative.Count == 0)
            return section.Clone();

        var node = JsonNode.Parse(section.GetRawText()) ?? new JsonObject();
        foreach (var (path, value) in relative)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            if (value is null)
                RemovePath(node, path);
            else
                SetPath(node, path, JsonSerializer.SerializeToNode(value));
        }

        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static void RemovePath(JsonNode node, string dotPath)
    {
        var segments = dotPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var current = node;
        foreach (var segment in segments[..^1])
        {
            if (current is not JsonObject obj || obj[segment] is not { } child)
                return;
            current = child;
        }

        if (segments.Length > 0 && current is JsonObject target)
            target.Remove(segments[^1]);
    }

    public static object? CoerceNumber(double value, string schemaType)
    {
        if (schemaType == "integer")
        {
            if (value > long.MaxValue || value < long.MinValue)
                return value;

            return Convert.ToInt64(Math.Truncate(value), CultureInfo.InvariantCulture);
        }

        return value;
    }

    private static void SetPath(JsonNode node, string dotPath, JsonNode? value)
    {
        var segments = dotPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return;

        var current = node;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (current is not JsonObject obj)
                return;

            if (obj[segment] is not JsonObject child)
            {
                child = new JsonObject();
                obj[segment] = child;
            }

            current = child;
        }

        if (current is JsonObject target)
            target[segments[^1]] = value;
    }
}
