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
    // A legacy placeholder such as "***" is not this mask and is never restored.
    private const string RedactedSentinel = "__OPENCLAW_REDACTED__";

    private static readonly HashSet<string> RedactionSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "[REDACTED]",
        "<redacted>",
        "***",
        "*****",
        "********",
    };

    private static bool IsRedactionSentinel(string? value) =>
        value != null && RedactionSentinels.Contains(value.Trim());

    private static bool IsNativeGatewayRedactionMask(string? value) =>
        string.Equals(value, RedactedSentinel, StringComparison.Ordinal);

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

    public static string? FindUneditedRedactionSentinel(
        JsonElement updated,
        IEnumerable<string> editedPaths,
        JsonElement baseDocument,
        IEnumerable<string>? replacePaths = null)
    {
        var edited = new HashSet<string>(editedPaths, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(replacePaths ?? [], StringComparer.Ordinal);
        return FindBlockedRedactionSentinel(
            updated, baseDocument, "", edited, baseDocument, updated, null, replaced, false, false);
    }

    public static JsonElement OmitUntouchedRedactionSentinels(
        JsonElement document,
        IEnumerable<string> editedPaths) =>
        OmitUntouchedRedactionSentinels(document, editedPaths, document);

    /// <summary>
    /// Removes untouched placeholders that Gateway keeps when the key is absent. Lists named in
    /// <paramref name="replacePaths"/> are replaced wholesale, so an absent key there would delete
    /// the stored secret; those lists are sent unchanged and Gateway restores their native masks.
    /// </summary>
    public static JsonElement OmitUntouchedRedactionSentinels(
        JsonElement document,
        IEnumerable<string> editedPaths,
        JsonElement baseDocument,
        IEnumerable<string>? replacePaths = null)
    {
        var node = JsonNode.Parse(document.GetRawText());
        if (node is null)
            return document.Clone();

        var edited = new HashSet<string>(editedPaths, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(replacePaths ?? [], StringComparer.Ordinal);
        var arraysToDrop = new List<ArrayLocation>();
        RemoveUntouchedRedactionSentinels(
            node, "", edited, baseDocument, document, baseDocument, null, null, arraysToDrop, replaced);
        foreach (var array in arraysToDrop)
            array.Parent.Remove(array.Key);

        using var rewritten = JsonDocument.Parse(node.ToJsonString());
        return rewritten.RootElement.Clone();
    }

    private static string? FindBlockedRedactionSentinel(
        JsonElement updated,
        JsonElement baseDocument,
        string path,
        HashSet<string> edited,
        JsonElement baseRoot,
        JsonElement submittedRoot,
        string? outermostNonIdArray,
        HashSet<string> replaced,
        bool arrayElement,
        bool secretRefId)
    {
        if (updated.ValueKind == JsonValueKind.Object)
        {
            var baseObject = baseDocument.ValueKind == JsonValueKind.Object
                ? baseDocument
                : default;
            var loadedSecretRef = IsSecretRefShape(baseObject);
            foreach (var property in updated.EnumerateObject())
            {
                var childPath = string.IsNullOrEmpty(path) ? property.Name : $"{path}.{property.Name}";
                var childBase = default(JsonElement);
                if (baseObject.ValueKind == JsonValueKind.Object)
                    baseObject.TryGetProperty(property.Name, out childBase);
                // Gateway masks every value under localService.env by path, so a
                // source and id pair there are environment variables, not a SecretRef.
                var hit = FindBlockedRedactionSentinel(
                    property.Value, childBase, childPath, edited, baseRoot, submittedRoot, outermostNonIdArray, replaced,
                    false, loadedSecretRef && property.Name.Equals("id", StringComparison.Ordinal) &&
                        !childPath.Contains("localService.env.", StringComparison.OrdinalIgnoreCase));
                if (hit != null)
                    return hit;
            }
        }
        else if (updated.ValueKind == JsonValueKind.Array)
        {
            var idKeyed = baseDocument.ValueKind == JsonValueKind.Array && ArrayIsIdKeyed(baseDocument);
            var nextOuter = outermostNonIdArray;
            if (nextOuter is null && baseDocument.ValueKind == JsonValueKind.Array && !idKeyed && path.Length > 0)
                nextOuter = path;
            JsonElement[]? loadedItems = null;
            Dictionary<string, int>? loadedIds = null;
            var index = 0;
            foreach (var item in updated.EnumerateArray())
            {
                var childPath = $"{path}[{index}]";
                var childBase = default(JsonElement);
                var namedBase = default(JsonElement);
                if (idKeyed && TryGetObjectId(item, out var id) &&
                    TryFindArrayItemById(baseDocument, id, out var matched))
                {
                    childBase = matched;
                }
                else if (!idKeyed && baseDocument.ValueKind == JsonValueKind.Array)
                {
                    loadedItems ??= baseDocument.EnumerateArray().ToArray();
                    if (index < loadedItems.Length)
                        childBase = loadedItems[index];
                    // A masked id puts the list in position order, but an entry whose visible
                    // id names one other loaded entry may be that entry, so check it against both.
                    if (EntryId(item) is { } visibleId &&
                        (loadedIds ??= IndexUniqueIds(loadedItems)).TryGetValue(visibleId, out var named) &&
                        named != index)
                    {
                        namedBase = loadedItems[named];
                    }
                }

                var hit = namedBase.ValueKind == JsonValueKind.Undefined
                    ? null
                    : FindBlockedRedactionSentinel(
                        item, namedBase, childPath, edited, baseRoot, submittedRoot, nextOuter, replaced, true, false);
                hit ??= FindBlockedRedactionSentinel(
                    item, childBase, childPath, edited, baseRoot, submittedRoot, nextOuter, replaced, true, false);
                index++;
                if (hit != null)
                    return hit;
            }
        }
        else if (updated.ValueKind == JsonValueKind.String &&
                 IsRedactionSentinel(updated.GetString()))
        {
            var loadedSentinel = baseDocument.ValueKind == JsonValueKind.String &&
                                 IsRedactionSentinel(baseDocument.GetString());
            // __OPENCLAW_REDACTED__ stays out of the Channels sentinel set.
            // A direct edit of a credential that replaces that mask with a
            // legacy placeholder is the same refusal as the parent-object edit.
            if (edited.Contains(path))
            {
                return IsCredentialPath(path)
                    || LoadedNativeMaskOutsideSecretRefId(baseDocument, secretRefId)
                    || ReplacesGatewayMask(baseDocument, updated.GetString())
                    ? path
                    : null;
            }

            if (HasAncestorEdit(edited, path) &&
                !SameSentinel(baseDocument, updated.GetString()) &&
                (IsCredentialPath(path) ||
                 LoadedNativeMaskOutsideSecretRefId(baseDocument, secretRefId) ||
                 ReplacesGatewayMask(baseDocument, updated.GetString())))
            {
                return path;
            }

            // Object fields and id-keyed array fields can be left out of the
            // patch. Gateway keeps the stored secret for an absent key. An array
            // whose entries lack stable ids is replaced wholesale, so an indexed
            // edit inside that array cannot drop the masked credential safely.
            if (ShouldOmitUntouchedSentinel(path))
            {
                // A replaced list is written as sent, so this placeholder cannot be left out.
                if (IsUnderReplacePath(path, replaced))
                    return path;

                if (outermostNonIdArray != null && EditedPathInsideArray(edited, outermostNonIdArray))
                    return path;

                return null;
            }

            if (!loadedSentinel || !IsCredentialPath(path))
                return null;

            // An untouched list of credential strings is left out whole, like an untouched
            // list of objects without ids, so Gateway keeps the stored list.
            if (arrayElement &&
                !IsUnderReplacePath(path, replaced) &&
                outermostNonIdArray != null &&
                !EditedPathInsideArray(edited, outermostNonIdArray))
            {
                return null;
            }

            return path;
        }

        return null;
    }

    private static string LeafName(string path)
    {
        var name = path;
        var bracket = name.LastIndexOf('[');
        if (bracket >= 0 && name.EndsWith("]", StringComparison.Ordinal))
            name = name[..bracket];
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    private static bool IsCredentialPath(string path)
    {
        var name = LeafName(path);

        return name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("webhook", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
            GatewayKeyName.IsMatch(name) ||
            name.Equals("key", StringComparison.OrdinalIgnoreCase);
    }

    // Gateway's sensitive-path patterns for key names, so an unmasked value such as an
    // environment reference on private_key gets the same refusal as privateKey.
    private static readonly System.Text.RegularExpressions.Regex GatewayKeyName = new(
        "(?:api|encrypt|private).?key|serviceaccount(?:ref)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool ShouldOmitUntouchedSentinel(string path)
    {
        if (!path.Contains('[', StringComparison.Ordinal))
            return true;

        // A masked array element is not a property we can drop. A credential
        // field on an item inside the array is.
        return IsCredentialPath(path) && !path.EndsWith(']');
    }

    private static void RemoveUntouchedRedactionSentinels(
        JsonNode node,
        string path,
        HashSet<string> edited,
        JsonElement baseRoot,
        JsonElement submittedRoot,
        JsonElement loadedNode,
        string? outermostNonIdArray,
        ArrayLocation? outermostArray,
        List<ArrayLocation> arraysToDrop,
        HashSet<string> replaced)
    {
        if (node is JsonObject obj)
        {
            var loadedObject = loadedNode.ValueKind == JsonValueKind.Object ? loadedNode : default;
            var removals = new List<string>();
            foreach (var property in obj)
            {
                var childPath = string.IsNullOrEmpty(path) ? property.Key : $"{path}.{property.Key}";
                if (IsUnderReplacePath(childPath, replaced))
                    continue;

                var loadedChild = default(JsonElement);
                if (loadedObject.ValueKind == JsonValueKind.Object)
                    loadedObject.TryGetProperty(property.Key, out loadedChild);

                if (property.Value is JsonValue value &&
                    value.TryGetValue<string>(out var text) &&
                    (IsRedactionSentinel(text) ||
                     IsNativeGatewayRedactionMask(text)) &&
                    !edited.Contains(childPath) &&
                    ShouldOmitUntouchedSentinel(childPath))
                {
                    // Leave a native mask on a non-credential leaf, including a
                    // SecretRef id. The gateway uses that mask to restore the
                    // stored id or to refuse a provider change.
                    if (IsNativeGatewayRedactionMask(text) &&
                        !IsCredentialPath(childPath))
                    {
                        continue;
                    }

                    if (!IsCredentialPath(childPath) && !LoadedValueIsSentinel(loadedChild))
                        continue;

                    if (HasAncestorEdit(edited, childPath) && !SameSentinel(loadedChild, text))
                        continue;

                    if (outermostArray is null)
                        removals.Add(property.Key);
                    else if (outermostNonIdArray is null ||
                        !EditedPathInsideArray(edited, outermostNonIdArray))
                    {
                        arraysToDrop.Add(outermostArray.Value);
                    }

                    continue;
                }

                var childOuter = outermostNonIdArray;
                var childArray = outermostArray;
                if (childArray is null &&
                    property.Value is JsonArray &&
                    loadedChild.ValueKind == JsonValueKind.Array &&
                    !ArrayIsIdKeyed(loadedChild))
                {
                    childOuter = childPath;
                    childArray = new ArrayLocation(obj, property.Key);
                }

                if (property.Value is not null)
                    RemoveUntouchedRedactionSentinels(
                        property.Value,
                        childPath,
                        edited,
                        baseRoot,
                        submittedRoot,
                        loadedChild,
                        childOuter,
                        childArray,
                        arraysToDrop,
                        replaced);
            }

            foreach (var key in removals)
                obj.Remove(key);
        }
        else if (node is JsonArray array)
        {
            var loadedArray = loadedNode.ValueKind == JsonValueKind.Array ? loadedNode : default;
            var idKeyed = loadedArray.ValueKind == JsonValueKind.Array && ArrayIsIdKeyed(loadedArray);
            var nextOuter = outermostNonIdArray;
            if (nextOuter is null && loadedArray.ValueKind == JsonValueKind.Array && !idKeyed && path.Length > 0)
                nextOuter = path;
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is not JsonNode item)
                    continue;

                var loadedItem = default(JsonElement);
                if (idKeyed &&
                    item is JsonObject itemObject &&
                    itemObject["id"] is JsonValue idValue &&
                    idValue.TryGetValue<string>(out var id) &&
                    TryFindArrayItemById(loadedArray, id, out var matched))
                {
                    loadedItem = matched;
                }
                else if (!idKeyed &&
                    loadedArray.ValueKind == JsonValueKind.Array &&
                    index < loadedArray.GetArrayLength())
                {
                    loadedItem = loadedArray[index];
                }

                var itemPath = $"{path}[{index}]";
                if (item is JsonValue element &&
                    element.TryGetValue<string>(out var elementText) &&
                    IsRedactionSentinel(elementText))
                {
                    if (outermostArray is not null &&
                        nextOuter is not null &&
                        !edited.Contains(itemPath) &&
                        IsCredentialPath(itemPath) &&
                        LoadedValueIsSentinel(loadedItem) &&
                        !(HasAncestorEdit(edited, itemPath) && !SameSentinel(loadedItem, elementText)) &&
                        !EditedPathInsideArray(edited, nextOuter))
                    {
                        arraysToDrop.Add(outermostArray.Value);
                    }

                    continue;
                }

                RemoveUntouchedRedactionSentinels(
                    item,
                    itemPath,
                    edited,
                    baseRoot,
                    submittedRoot,
                    loadedItem,
                    nextOuter,
                    outermostArray,
                    arraysToDrop,
                    replaced);
            }
        }
    }

    // Gateway formats a replace path with "[]" for list entries, for example "agents.list[].tools".
    private static bool IsUnderReplacePath(string path, HashSet<string> replaced)
    {
        if (replaced.Count == 0)
            return false;

        var normalized = System.Text.RegularExpressions.Regex.Replace(path, @"\[\d+\]", "[]");
        foreach (var replacePath in replaced)
        {
            if (normalized.Equals(replacePath, StringComparison.Ordinal))
                return true;
            if (normalized.Length > replacePath.Length &&
                normalized.StartsWith(replacePath, StringComparison.Ordinal) &&
                normalized[replacePath.Length] is '.' or '[')
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct ArrayLocation(JsonObject Parent, string Key);

    // Same entry ids as PrepareSave: a masked id cannot identify its entry, so the list is matched by position.
    private static bool ArrayIsIdKeyed(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array && IsIdKeyed(array);

    private static bool EditedPathInsideArray(HashSet<string> edited, string arrayPath)
    {
        foreach (var path in edited)
        {
            if (path.Equals(arrayPath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (path.StartsWith(arrayPath + "[", StringComparison.OrdinalIgnoreCase))
                return true;
            if (IsAncestorEdit(path, arrayPath))
                return true;
        }

        return false;
    }

    private static bool HasAncestorEdit(HashSet<string> edited, string path)
    {
        foreach (var editedPath in edited)
        {
            if (IsAncestorEdit(editedPath, path))
                return true;
        }

        return false;
    }

    private static bool IsAncestorEdit(string editedPath, string arrayPath)
    {
        if (editedPath.Length == 0 || editedPath.Length >= arrayPath.Length)
            return false;
        if (!arrayPath.StartsWith(editedPath, StringComparison.OrdinalIgnoreCase))
            return false;

        var boundary = arrayPath[editedPath.Length];
        return boundary is '.' or '[';
    }

    private static bool SameSentinel(JsonElement loaded, string? submitted) =>
        loaded.ValueKind == JsonValueKind.String &&
        string.Equals(loaded.GetString(), submitted, StringComparison.Ordinal);

    // Gateway masks values by schema hints and path patterns, not only by credential names.
    // A SecretRef id names the secret rather than holding it, so it stays editable.
    private static bool LoadedNativeMaskOutsideSecretRefId(JsonElement loaded, bool secretRefId) =>
        loaded.ValueKind == JsonValueKind.String &&
        IsNativeGatewayRedactionMask(loaded.GetString()) &&
        !secretRefId;

    // Same shape test as Gateway's isSecretRefShape: a string source and a string id.
    private static bool IsSecretRefShape(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("source", out var source) &&
        source.ValueKind == JsonValueKind.String &&
        value.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.String;

    // A legacy placeholder must not replace a SecretRef object whose id is still masked.
    // Ordinary string fields may still store a mask literal.
    private static bool ReplacesGatewayMask(JsonElement loaded, string? submitted)
    {
        if (!IsRedactionSentinel(submitted) || SameSentinel(loaded, submitted))
            return false;

        return loaded.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
            ContainsGatewayMask(loaded);
    }

    private static bool ContainsGatewayMask(JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                var text = node.GetString();
                return IsNativeGatewayRedactionMask(text) || IsRedactionSentinel(text);
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (ContainsGatewayMask(property.Value))
                        return true;
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    if (ContainsGatewayMask(item))
                        return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static bool LoadedValueIsSentinel(JsonElement loaded) =>
        loaded.ValueKind == JsonValueKind.String &&
        IsRedactionSentinel(loaded.GetString());

    private static bool TryGetObjectId(JsonElement item, out string id)
    {
        id = "";
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("id", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        id = idElement.GetString() ?? "";
        return id.Length > 0;
    }

    private static bool TryFindArrayItemById(JsonElement array, string id, out JsonElement item)
    {
        foreach (var candidate in array.EnumerateArray())
        {
            if (TryGetObjectId(candidate, out var candidateId) &&
                string.Equals(candidateId, id, StringComparison.Ordinal))
            {
                item = candidate;
                return true;
            }
        }

        item = default;
        return false;
    }

    // Maps each id that names exactly one loaded entry to that entry's index.
    private static Dictionary<string, int> IndexUniqueIds(JsonElement[] items)
    {
        var unique = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicated = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < items.Length; index++)
        {
            if (EntryId(items[index]) is not { } id || duplicated.Contains(id))
                continue;
            if (!unique.TryAdd(id, index))
            {
                unique.Remove(id);
                duplicated.Add(id);
            }
        }

        return unique;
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
