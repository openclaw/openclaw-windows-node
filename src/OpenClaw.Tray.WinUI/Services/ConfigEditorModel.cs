using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenClawTray.Services;

internal sealed record ConfigEditorSnapshot(JsonElement Root, string? BaseHash)
{
    public static ConfigEditorSnapshot Empty { get; } = new(default, null);

    /// <summary>The Gateway that was connected when this config arrived; a Save must target the same one.</summary>
    public string? GatewayId { get; init; }

    /// <summary>
    /// True when the Gateway sent the hash. A hash computed locally from the redacted raw text cannot tell
    /// hidden values apart, so only Gateway hashes prove two snapshots hold the same content.
    /// </summary>
    public bool IsGatewayHash { get; init; }

    public bool HasRoot => Root.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null;
}

/// <summary>
/// A prepared Config page save. Send it only when <see cref="Conflicts"/>,
/// <see cref="ShiftedRedactions"/>, <see cref="MixedListEdits"/>, <see cref="DuplicateIdReplaces"/> and <see cref="AmbiguousReplacePaths"/> are empty. <see cref="RemovesId"/>
/// marks a save that drops an id-keyed entry, or clears a list whose ids may be hidden, which Gateways without replacePaths would silently keep.
/// <see cref="MixedListEdits"/> lists nested replace paths that would also replace a list this save merges.
/// <see cref="DuplicateIdReplaces"/> lists replaced lists whose remaining entries hold duplicate ids, which a replace would not reject.
/// <see cref="AmbiguousReplacePaths"/> lists replace paths whose dotted text names more than one array, such as a literal
/// "vendor.urls" key beside vendor: { urls }, so Gateway could replace the wrong list.
/// </summary>
internal sealed record ConfigSavePlan(
    JsonElement Updated,
    IReadOnlyList<string> ReplacePaths,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> ShiftedRedactions,
    bool RemovesId,
    IReadOnlyList<string> MixedListEdits,
    IReadOnlyList<string> DuplicateIdReplaces,
    IReadOnlyList<string> AmbiguousReplacePaths);

internal static class ConfigEditorModel
{
    // Gateway's placeholder for hidden values in config.get; config.patch restores it by position.
    private const string RedactedSentinel = "__OPENCLAW_REDACTED__";
    private static readonly HashSet<string> LegacyRedactionPlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "***",
        "*****",
        "********",
        "[REDACTED]",
        "<redacted>",
    };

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
        var isGatewayHash =
            (configResponse.TryGetProperty("baseHash", out var gatewayBaseHash) && gatewayBaseHash.ValueKind == JsonValueKind.String) ||
            (configResponse.TryGetProperty("hash", out var gatewayHash) && gatewayHash.ValueKind == JsonValueKind.String);
        return new ConfigEditorSnapshot(root.Clone(), baseHash) { IsGatewayHash = isGatewayHash };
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

    /// <summary>
    /// Returns the first path where <paramref name="updated"/> replaced a Gateway-hidden secret
    /// with a legacy placeholder. Unchanged hidden values are not reported, so the Gateway can restore them.
    /// </summary>
    public static string? FindPlaceholderReplacement(JsonElement loaded, JsonElement updated) =>
        FindPlaceholderReplacement(loaded, updated, "");

    private static string? FindPlaceholderReplacement(JsonElement loaded, JsonElement updated, string path)
    {
        if (IsHiddenSecretString(loaded) &&
            updated.ValueKind == JsonValueKind.String &&
            IsLegacyPlaceholder(updated.GetString()) &&
            !string.Equals(loaded.GetString(), updated.GetString(), StringComparison.Ordinal))
            return path;
        if (IsHiddenSecretObject(loaded) &&
            updated.ValueKind == JsonValueKind.String &&
            IsLegacyPlaceholder(updated.GetString()))
            return path;

        if (loaded.ValueKind == JsonValueKind.Object && updated.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in updated.EnumerateObject())
            {
                if (!loaded.TryGetProperty(property.Name, out var loadedChild))
                    continue;
                var childPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                var hit = FindPlaceholderReplacement(loadedChild, property.Value, childPath);
                if (hit != null)
                    return hit;
            }
        }

        if (loaded.ValueKind == JsonValueKind.Array && updated.ValueKind == JsonValueKind.Array)
        {
            var loadedItems = loaded.EnumerateArray().ToList();
            var updatedItems = updated.EnumerateArray().ToList();
            if (IsIdKeyed(loaded) && IsIdKeyed(updated))
            {
                var loadedById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var item in loadedItems)
                {
                    if (EntryId(item) is { } id)
                        loadedById[id] = item;
                }

                for (var i = 0; i < updatedItems.Count; i++)
                {
                    if (EntryId(updatedItems[i]) is not { } id ||
                        !loadedById.TryGetValue(id, out var loadedItem))
                        continue;
                    var hit = FindPlaceholderReplacement(
                        loadedItem, updatedItems[i], path + "[" + i + "]");
                    if (hit != null)
                        return hit;
                }

                return null;
            }

            var count = Math.Min(loadedItems.Count, updatedItems.Count);
            for (var i = 0; i < count; i++)
            {
                var hit = FindPlaceholderReplacement(loadedItems[i], updatedItems[i], path + "[" + i + "]");
                if (hit != null)
                    return hit;
            }
        }

        return null;
    }

    internal static bool IsLegacyPlaceholder(string? value) =>
        value != null && LegacyRedactionPlaceholders.Contains(value.Trim());

    private static bool IsHiddenSecretString(JsonElement loaded) =>
        loaded.ValueKind == JsonValueKind.String &&
        string.Equals(loaded.GetString(), RedactedSentinel, StringComparison.Ordinal);

    private static bool IsHiddenSecretObject(JsonElement loaded)
    {
        if (loaded.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var property in loaded.EnumerateObject())
        {
            if (IsHiddenSecretString(property.Value))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the existing array paths under <paramref name="changes"/> that Gateway
    /// config.patch would treat as removals, mirroring its replacePaths rules: simple arrays
    /// that lose or replace an entry, arrays deleted or replaced by a non-array value, and
    /// id-keyed object arrays that drop an id. Changed entries of id-keyed arrays are merged by
    /// id, so only their nested arrays are listed, as <c>path[].field</c>.
    /// </summary>
    public static IReadOnlyList<string> DestructiveArrayPaths(
        JsonElement root, JsonElement updated, IReadOnlyDictionary<string, object?> changes) =>
        [.. ScanArrays(root, updated, changes).Paths];

    private static ArrayScan ScanArrays(
        JsonElement root, JsonElement updated, IReadOnlyDictionary<string, object?> changes)
    {
        var scan = new ArrayScan();
        foreach (var path in changes.Keys)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (TryGetPath(root, segments, out var before) && TryGetPath(updated, segments, out var after))
                CollectDestructiveArrayPaths(before, after, path, segments, null, scan);
        }
        return scan;
    }

    private sealed class ArrayScan
    {
        public SortedSet<string> Paths { get; } = new(StringComparer.Ordinal);
        // Id-keyed arrays the save changes but leaves to Gateway's merge by id.
        public SortedSet<string> MergedPaths { get; } = new(StringComparer.Ordinal);
        // Replaced arrays whose remaining entries hold duplicate ids, which a replace would not validate.
        public SortedSet<string> UnsafeReplaces { get; } = new(StringComparer.Ordinal);
        // Each replace path with the key segments of the list compared for conflicts.
        public List<ListPath> Removals { get; } = [];
        public bool RemovesId { get; set; }

        public void AddRemoval(string path, string[] segments, string[]? idKeyedList)
        {
            Paths.Add(path);
            Removals.Add(new ListPath(path, idKeyedList ?? segments));
        }
    }

    /// <summary>
    /// Builds a save from <paramref name="root"/>: the updated config, the replacePaths Gateway
    /// needs for removals, the removal paths that conflict with the config each draft was edited
    /// against, and the arrays whose hidden entries Gateway could restore at the wrong position.
    /// <paramref name="origins"/> maps a draft path to the config it was edited against; pass only
    /// drafts whose origin differs from <paramref name="root"/>. A save with conflicts or shifted
    /// redactions must not be sent.
    /// </summary>
    public static ConfigSavePlan PrepareSave(
        JsonElement root, IReadOnlyDictionary<string, object?> changes,
        IReadOnlyDictionary<string, JsonElement>? origins)
    {
        var updated = ApplyChanges(root, changes);
        var scan = ScanArrays(root, updated, changes);
        IReadOnlyList<string> replacePaths = [.. scan.Paths];
        var conflicts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (path, origin) in origins ?? new Dictionary<string, JsonElement>())
        {
            if (!changes.TryGetValue(path, out var value))
                continue;
            var change = new Dictionary<string, object?> { [path] = value };
            // Removals the user made against the origin count too, even if another writer already emptied the array.
            // Saving a removal from a list another writer changed could delete entries they added.
            var removals = ScanArrays(root, ApplyChanges(root, change), change).Removals
                .Concat(ScanArrays(origin, ApplyChanges(origin, change), change).Removals);
            conflicts.UnionWith(removals.Where(removal => !SameArrayIn(root, origin, removal.Compared)).Select(removal => removal.Path));
            // A plain list is sent whole, so a draft that holds one another writer changed would undo
            // their edit, for example by restoring an entry they removed, even if the user left it alone.
            var lists = new List<ListPath>();
            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (TryGetPath(ApplyChanges(origin, change), segments, out var draft))
                CollectDraftLists(draft, path, segments, null, lists);
            conflicts.UnionWith(lists.Where(list => ListChangedSince(root, origin, list.Compared)).Select(list => list.Path));
        }
        var shifted = new SortedSet<string>(StringComparer.Ordinal);
        CollectShiftedRedactions(root, updated, "", shifted);
        // Gateway applies a path[].field replace path to that field in every entry, so it would also
        // replace a sibling's list that this save merges, skipping its merge and duplicate-id checks.
        IReadOnlyList<string> mixed = [.. scan.Paths.Where(path => path.Contains("[]", StringComparison.Ordinal) && scan.MergedPaths.Contains(path))];
        // Gateway joins keys with '.' and matches a replace path exactly, so a path that names two arrays is ambiguous.
        // Gateway also normalizes a replace path before matching (trim, strip a trailing "[]", "[n]." to "[]."),
        // so a path through a key that normalization could change is refused as well.
        var arrays = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        CollectArrayLocations(root, "", "", arrays);
        CollectArrayLocations(updated, "", "", arrays);
        IReadOnlyList<string> ambiguous = [.. replacePaths.Where(path => arrays.TryGetValue(path, out var keys) && keys.Count > 1)];
        return new ConfigSavePlan(updated, replacePaths, [.. conflicts], [.. shifted], scan.RemovesId, mixed, [.. scan.UnsafeReplaces], ambiguous);
    }

    // Maps each array's dotted path, formatted as Gateway formats it (entries of a list as "list[]"),
    // to the distinct key sequences that produce it. An array under a key that Gateway's replace path
    // normalization could change gets an extra marker, so its path counts as ambiguous.
    private static void CollectArrayLocations(
        JsonElement value, string path, string keys, Dictionary<string, HashSet<string>> arrays)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                var childPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                var childKeys = keys + "\u0000" + property.Name;
                if (ChangedByNormalization(property.Name))
                    childKeys += "\u0001";
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    if (!arrays.TryGetValue(childPath, out var set))
                        arrays[childPath] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(childKeys);
                    if (childKeys.Contains('\u0001'))
                        set.Add("\u0001");
                    foreach (var entry in property.Value.EnumerateArray())
                        CollectArrayLocations(entry, childPath + "[]", childKeys + "\u0000[]", arrays);
                }
                else
                {
                    CollectArrayLocations(property.Value, childPath, childKeys, arrays);
                }
            }
        }
    }

    // JavaScript's trim() also strips U+FEFF, which .NET does not treat as whitespace.
    private static bool ChangedByNormalization(string key) =>
        key.Length > 0 && (TrimmedByGateway(key[0]) || TrimmedByGateway(key[^1]))
        || key.Contains('[') || key.Contains(']');

    private static bool TrimmedByGateway(char c) => char.IsWhiteSpace(c) || c == '\uFEFF';

    // A list the draft sends, named by its display path and located by key segments, so a literal
    // dotted key such as "vendor.urls" stays distinct from a nested vendor.urls list.
    // Compared is the list itself, or the outermost id-keyed list that holds it.
    private sealed record ListPath(string Path, string[] Compared);

    // Every list in the draft that is not merged by id, including ones nested in id-keyed entries.
    private static void CollectDraftLists(
        JsonElement value, string path, string[] segments, string[]? idKeyedList, List<ListPath> lists)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() == 0 || !IsIdKeyed(value))
            {
                lists.Add(new ListPath(path, idKeyedList ?? segments));
                return;
            }
            foreach (var entry in value.EnumerateArray())
                CollectDraftLists(entry, path + "[]", segments, idKeyedList ?? segments, lists);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in value.EnumerateObject())
            CollectDraftLists(property.Value, path + "." + property.Name, [.. segments, property.Name], idKeyedList, lists);
    }

    // Unlike SameArrayIn, a list absent from both snapshots is new, not changed, and hidden values are
    // restored from the current config by position, so a rotation behind a placeholder is not a change.
    private static bool ListChangedSince(JsonElement root, JsonElement origin, string[] segments)
    {
        var inRoot = TryGetPath(root, segments, out var current);
        var inOrigin = TryGetPath(origin, segments, out var original);
        return inRoot != inOrigin || (inRoot && !JsonElement.DeepEquals(current, original));
    }

    private static void CollectDestructiveArrayPaths(
        JsonElement before, JsonElement after, string path, string[] segments, string[]? idKeyedList, ArrayScan scan)
    {
        if (before.ValueKind == JsonValueKind.Array)
        {
            if (after.ValueKind != JsonValueKind.Array)
            {
                scan.AddRemoval(path, segments, idKeyedList);
            }
            else if (IsIdKeyed(before))
            {
                CollectIdKeyedArrayPaths(before, after, path, segments, idKeyedList, scan);
            }
            else if (!PreservesEntries(before, after))
            {
                scan.AddRemoval(path, segments, idKeyedList);
                // Hidden ids make the list look id-less, but an older Gateway still merges it by id and would keep removed entries.
                scan.RemovesId |= before.EnumerateArray().Any(entry =>
                    entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("id", out _));
                if (ContainsDuplicateIds(after))
                    scan.UnsafeReplaces.Add(path);
            }
            return;
        }
        if (before.ValueKind != JsonValueKind.Object)
            return;
        foreach (var property in before.EnumerateObject())
        {
            // A merge patch keeps keys it omits; a non-object value replaces everything below it.
            if (after.ValueKind != JsonValueKind.Object)
                CollectDestructiveArrayPaths(property.Value, default, path + "." + property.Name, [.. segments, property.Name], idKeyedList, scan);
            else if (after.TryGetProperty(property.Name, out var next))
                CollectDestructiveArrayPaths(property.Value, next, path + "." + property.Name, [.. segments, property.Name], idKeyedList, scan);
        }
    }

    private static void CollectIdKeyedArrayPaths(
        JsonElement before, JsonElement after, string path, string[] segments, string[]? idKeyedList, ArrayScan scan)
    {
        var afterById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var duplicateIds = false;
        foreach (var entry in after.EnumerateArray())
        {
            if (EntryId(entry) is { } id && !afterById.TryAdd(id, entry))
                duplicateIds = true;
        }
        // Gateway merges id-keyed arrays and keeps omitted entries, so removing an id needs a replace.
        var removesId = before.EnumerateArray().Any(entry => !afterById.ContainsKey(EntryId(entry)!));
        scan.RemovesId |= removesId;
        // Leave duplicate ids to the Gateway's duplicate-id rejection, which replacePaths would skip.
        if (duplicateIds)
        {
            scan.MergedPaths.Add(path);
            return;
        }
        if (removesId)
        {
            scan.AddRemoval(path, segments, idKeyedList);
            // A replace skips Gateway's duplicate-id check for the lists inside the surviving entries.
            if (after.EnumerateArray().Any(ContainsDuplicateIds))
                scan.UnsafeReplaces.Add(path);
            return;
        }
        if (!JsonElement.DeepEquals(before, after))
            scan.MergedPaths.Add(path);
        foreach (var entry in before.EnumerateArray())
            CollectDestructiveArrayPaths(entry, afterById[EntryId(entry)!], path + "[]", segments, idKeyedList ?? segments, scan);
    }

    private static bool IsIdKeyed(JsonElement array) =>
        array.EnumerateArray().All(entry => EntryId(entry) is not null);

    private static bool ContainsDuplicateIds(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return value.EnumerateObject().Any(property => ContainsDuplicateIds(property.Value));
        if (value.ValueKind != JsonValueKind.Array)
            return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateArray())
        {
            if (EntryId(entry) is { } id && !ids.Add(id))
                return true;
        }
        return value.EnumerateArray().Any(ContainsDuplicateIds);
    }

    private static string? EntryId(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object &&
        entry.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.String &&
        id.GetString() is { Length: > 0 } value &&
        value != RedactedSentinel
            ? value
            : null;

    // Segments name the outermost array, so nested id-keyed paths are checked as a whole.
    private static bool SameArrayIn(JsonElement root, JsonElement origin, string[] segments)
    {
        var inRoot = TryGetPath(root, segments, out var current);
        var inOrigin = TryGetPath(origin, segments, out var original);
        // A removal path resolves in the snapshot it came from; treat anything else as changed.
        if (!inRoot && !inOrigin)
            return false;
        // Hidden values look the same in both snapshots even if another writer rotated them.
        return inRoot == inOrigin && !ContainsRedaction(current) && JsonElement.DeepEquals(current, original);
    }

    // Gateway restores every hidden value in config.patch from the stored config at the same
    // position, whether or not the array is replaced. A hidden array entry is safe only where it
    // is unchanged at its original index, or is the same id-keyed entry with its hidden values in place.
    private static void CollectShiftedRedactions(JsonElement before, JsonElement after, string path, SortedSet<string> shifted)
    {
        if (after.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in after.EnumerateObject())
            {
                if (before.ValueKind == JsonValueKind.Object && before.TryGetProperty(property.Name, out var original))
                    CollectShiftedRedactions(original, property.Value, path.Length == 0 ? property.Name : path + "." + property.Name, shifted);
            }
            return;
        }
        if (after.ValueKind != JsonValueKind.Array)
            return;
        JsonElement[] entries = before.ValueKind == JsonValueKind.Array ? [.. before.EnumerateArray()] : [];
        var index = 0;
        foreach (var entry in after.EnumerateArray())
        {
            var i = index++;
            if (!ContainsRedaction(entry))
                continue;
            if (i < entries.Length && EntryId(entry) is { } id && EntryId(entries[i]) == id)
                CollectShiftedRedactions(entries[i], entry, path + "[]", shifted);
            else if (i >= entries.Length || !JsonElement.DeepEquals(entry, entries[i]))
                shifted.Add(path);
        }
        // Identical hidden entries look the same, so dropping some of them drops the last
        // positions instead: removing R1 from [R1, R2] sends [S], which Gateway restores as R1.
        var hidden = entries.Where(ContainsRedaction).ToList();
        foreach (var entry in hidden)
        {
            var total = hidden.Count(candidate => JsonElement.DeepEquals(candidate, entry));
            var kept = after.EnumerateArray().Count(candidate => JsonElement.DeepEquals(candidate, entry));
            if (kept > 0 && kept < total)
                shifted.Add(path);
        }
    }

    private static bool ContainsRedaction(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.ValueEquals(RedactedSentinel),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsRedaction),
        JsonValueKind.Object => value.EnumerateObject().Any(property => ContainsRedaction(property.Value)),
        _ => false,
    };

    private static bool PreservesEntries(JsonElement before, JsonElement after)
    {
        if (after.ValueKind != JsonValueKind.Array)
            return false;
        var remaining = after.EnumerateArray().ToList();
        foreach (var entry in before.EnumerateArray())
        {
            var match = remaining.FindIndex(candidate => JsonElement.DeepEquals(candidate, entry));
            if (match < 0)
                return false;
            remaining.RemoveAt(match);
        }
        return true;
    }

    private static bool TryGetPath(JsonElement root, string path, out JsonElement value) =>
        TryGetPath(root, path.Split('.', StringSplitOptions.RemoveEmptyEntries), out value);

    private static bool TryGetPath(JsonElement root, string[] segments, out JsonElement value)
    {
        value = root;
        foreach (var segment in segments)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                return false;
        }
        return true;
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
