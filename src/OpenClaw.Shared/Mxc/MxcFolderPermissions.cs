namespace OpenClaw.Shared.Mxc;

/// <summary>One lexical folder boundary shared by the editor and SDK request builder.</summary>
public sealed record MxcFolderPermission(
    string Path,
    SandboxFolderAccess? Access,
    IReadOnlyList<string> KnownFolders,
    bool IsPreset,
    bool HasOverride,
    bool HasCustomGrant,
    bool HasLegacyBlocked,
    bool IsRuntime,
    string? Error);

/// <summary>Saved effective folder access, not a claim that the OS can execute an operation.</summary>
public sealed record MxcFolderAccess(
    string Path, SandboxFolderAccess? Access, MxcFolderPermission? Source,
    IReadOnlyList<MxcFolderPermission> Exceptions, bool IsProtected);

public static class MxcFolderPermissions
{
    /// <summary>Projects the most-specific saved rule and its exceptions, with immutable protection vetoes.</summary>
    public static MxcFolderAccess Inspect(SettingsData settings, MxcRequestContext context, string path)
    {
        path = NormalizePath(path);
        var rows = Resolve(settings, context);
        var source = rows.Where(row => row.Error is null && row.Access is not null &&
                SandboxPathRules.Within(path, row.Path))
            .OrderByDescending(row => row.Path.Length).FirstOrDefault();
        var protectedRoots = context.ProtectedPaths.Concat(context.ExecutorPrivatePaths).Select(NormalizePath).ToArray();
        if (protectedRoots.Any(root => SandboxPathRules.Within(path, root)))
            return new(path, SandboxFolderAccess.NoAccess, source, [], true);
        var exceptions = rows.Where(row => row.Error is null && row.Access is not null && !SamePath(path, row.Path) &&
                SandboxPathRules.Within(row.Path, path))
            .Select(row => protectedRoots.Any(root => SandboxPathRules.Within(row.Path, root))
                ? row with { Access = SandboxFolderAccess.NoAccess } : row)
            .Where(row => row.Access != source?.Access)
            .Concat(protectedRoots.Where(root => source?.Access != SandboxFolderAccess.NoAccess &&
                    !SamePath(root, path) && SandboxPathRules.Within(root, path))
                .Select(root => new MxcFolderPermission(root, SandboxFolderAccess.NoAccess, [], false, false,
                    false, false, false, null)))
            .DistinctBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(path, source?.Access, source, exceptions, false);
    }

    /// <summary>Sets one boundary, preserving narrower overrides. Use RevokeTree for explicit subtree revocation.</summary>
    public static SettingsData SetAccess(SettingsData settings, MxcRequestContext context, string path, SandboxFolderAccess access)
    {
        path = NormalizePath(path);
        var row = Resolve(settings, context).FirstOrDefault(row => SamePath(path, row.Path)) ??
            new MxcFolderPermission(path, null, [], false, false, false, false, false, null);
        return Edit(settings, row, access);
    }

    /// <summary>Removes subtree allows, retaining denies needed against inherited or preset access.</summary>
    public static SettingsData RevokeTree(SettingsData settings, MxcRequestContext context, string path)
    {
        path = NormalizePath(path);
        var result = MxcRequestBuilder.Snapshot(settings);
        var descendants = Resolve(settings, context).Where(row =>
            !SamePath(row.Path, path) && SandboxPathRules.Within(row.Path, path)).ToArray();
        result.SandboxCustomFolders = (result.SandboxCustomFolders ?? []).Where(folder =>
            folder.Access is not (SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite) ||
            !descendants.Any(row => SamePath(row.Path, folder.Path))).ToList();
        foreach (var row in descendants)
        {
            // Remove hidden known-folder allows too, even beneath a custom deny or unresolved OS folder.
            if (row.KnownFolders.Contains("Documents") && result.SandboxDocumentsAccess is
                SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite)
                result.SandboxDocumentsAccess = null;
            if (row.KnownFolders.Contains("Desktop") && result.SandboxDesktopAccess is
                SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite)
                result.SandboxDesktopAccess = null;
            if (row.KnownFolders.Contains("Downloads") && result.SandboxDownloadsAccess is
                SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite)
                result.SandboxDownloadsAccess = null;
            // A preset child must be neutralized, not exposed again by removing its override.
            if (row.IsPreset && row.Access != SandboxFolderAccess.NoAccess)
                result = SetAccess(result, context, row.Path, SandboxFolderAccess.NoAccess);
        }
        var boundary = Resolve(result, context).FirstOrDefault(row => SamePath(row.Path, path));
        if (boundary?.Access == SandboxFolderAccess.NoAccess) return result;
        if (boundary is not null) result = Edit(result, boundary, null);
        return Inspect(result, context, path).Access is SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite
            ? SetAccess(result, context, path, SandboxFolderAccess.NoAccess) : result;
    }

    /// <summary>Uses the execution path's metadata admission and physical protection rules before a UI saves a boundary.</summary>
    public static void ValidateEditablePath(string path, MxcRequestContext context) =>
        ValidateEditablePath(path, context, MxcFolderAdmission.ReadMetadata);

    /// <summary>Validates an allow, deny, or removal (null) against the execution admission contract.</summary>
    public static void ValidateEditablePath(string path, MxcRequestContext context, SandboxFolderAccess? access) =>
        ValidateEditablePath(path, context, access, MxcFolderAdmission.ReadMetadata);

    internal static void ValidateEditablePath(string path, MxcRequestContext context,
        Func<string, MxcFolderAdmission.Metadata?> readMetadata) =>
        ValidateEditablePath(path, context, SandboxFolderAccess.ReadWrite, readMetadata);

    internal static void ValidateEditablePath(string path, MxcRequestContext context, SandboxFolderAccess? access,
        Func<string, MxcFolderAdmission.Metadata?> readMetadata)
    {
        if (access is not null and not SandboxFolderAccess.ReadOnly and not SandboxFolderAccess.ReadWrite and not SandboxFolderAccess.NoAccess)
            throw new ArgumentOutOfRangeException(nameof(access));
        path = NormalizePath(path);
        if (SamePath(path, Path.GetPathRoot(path)!))
            throw new NotSupportedException("Volume roots cannot be shared. Select a non-root folder.");
        if (SamePath(path, context.WindowsDirectory) || SamePath(path, context.SystemDirectory))
            throw new NotSupportedException("Windows runtime access cannot be edited.");
        MxcFolderAdmission.Validate(path, readMetadata);
        var protectedPaths = MxcPhysicalPaths.ProtectedPaths(context.ProtectedPaths, readMetadata);
        var privatePaths = MxcPhysicalPaths.ProtectedPaths(context.ExecutorPrivatePaths, readMetadata);
        if (privatePaths.Any(root => SandboxPathRules.Within(path, NormalizePath(root))) ||
            (access is SandboxFolderAccess.ReadOnly or SandboxFolderAccess.ReadWrite &&
                protectedPaths.Any(root => SandboxPathRules.Within(path, NormalizePath(root)))))
            throw new NotSupportedException("Protected and executor-private folders cannot be shared.");
        if (access == SandboxFolderAccess.NoAccess)
        {
            var parent = Path.GetDirectoryName(path);
            if (parent is null || readMetadata(parent) is not { } metadata ||
                (metadata.Attributes & FileAttributes.Directory) == 0 || !MxcFolderAdmission.IsAdmissible(parent, metadata))
                throw new NotSupportedException(
                    $"The parent of No access folder '{path}' is unavailable. Restore that exact location and retry.");
        }
    }

    /// <summary>
    /// Explicit paths replace known-folder overrides, which replace preset entries at the
    /// same normalized path. Equal-priority conflicts prefer No access, then read-only.
    /// Parent/child specificity is enforced by the SDK, not flattened here.
    /// </summary>
    public static IReadOnlyList<MxcFolderPermission> Resolve(SettingsData settings, MxcRequestContext? context)
    {
        var entries = new List<(string Path, string? Name, SandboxFolderAccess? Access, int Priority, string? Error)>();
        var broad = settings.SystemRunFilesystemScope is SystemRunFilesystemScope.UserFilesReadOnly or SystemRunFilesystemScope.UserFilesReadWrite;
        if (broad && context is not null)
        {
            var access = settings.SystemRunFilesystemScope == SystemRunFilesystemScope.UserFilesReadWrite
                ? SandboxFolderAccess.ReadWrite : SandboxFolderAccess.ReadOnly;
            foreach (var folder in context.UserFolders)
            {
                if (folder.IsOptional && folder.Path is null && folder.Error is null) continue;
                entries.Add((folder.Path ?? "", folder.Name, access, 0, folder.Error));
            }
        }
        AddKnown("Documents", settings.SandboxDocumentsAccess);
        AddKnown("Desktop", settings.SandboxDesktopAccess);
        AddKnown("Downloads", settings.SandboxDownloadsAccess);
        foreach (var folder in settings.SandboxCustomFolders ?? [])
            entries.Add((folder.Path ?? "", null, folder.Access, 2, null));

        var groups = new Dictionary<string, List<(string Path, string? Name, SandboxFolderAccess? Access, int Priority, string? Error)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var normalized = entry;
            if (context is not null || entry.Name is null || entry.Path.Length > 0)
            {
                try { normalized.Path = NormalizePath(entry.Path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                { normalized.Error ??= ex.Message; }
            }
            if (entry.Access is { } value && !Enum.IsDefined(value))
                normalized.Error = "A folder has an unsupported access value. Review its permissions.";
            var key = string.IsNullOrWhiteSpace(normalized.Path) && entry.Name is not null
                ? "known:" + entry.Name : normalized.Path;
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.Add(normalized);
        }

        return groups.Values.Select(group =>
        {
            // The SDK's same-path RO rule also applies to its fixed Windows runtime entries.
            var runtime = context is not null && new[] { context.WindowsDirectory, context.SystemDirectory }
                .Any(path => SamePath(path, group[0].Path));
            var active = group.Where(e => e.Access is not null and not SandboxFolderAccess.Blocked).ToArray();
            var priority = active.Length == 0 ? -1 : active.Max(e => e.Priority);
            var selected = active.Where(e => e.Priority == priority).ToArray();
            var access = selected.Length == 0 ? (SandboxFolderAccess?)null :
                selected.Any(e => e.Access == SandboxFolderAccess.NoAccess) ? SandboxFolderAccess.NoAccess :
                selected.Any(e => e.Access == SandboxFolderAccess.ReadOnly) ? SandboxFolderAccess.ReadOnly : selected[0].Access;
            var error = active.Length > 0 ? active.Select(e => e.Error).FirstOrDefault(e => e is not null) :
                runtime ? null : group.Select(e => e.Error).FirstOrDefault(e => e is not null);
            if (runtime && access == SandboxFolderAccess.NoAccess)
                error = "Windows runtime access cannot be denied. Review Node Sandbox settings.";
            return new MxcFolderPermission(group[0].Path, runtime && access != SandboxFolderAccess.NoAccess ? SandboxFolderAccess.ReadOnly : access,
                group.Where(e => e.Name is not null).Select(e => e.Name!).Distinct().Order(StringComparer.Ordinal).ToArray(),
                group.Any(e => e.Priority == 0), group.Any(e => e.Priority > 0),
                group.Any(e => e.Priority == 2), group.Any(e => e.Access == SandboxFolderAccess.Blocked),
                runtime, error);
        }).ToArray();

        void AddKnown(string name, SandboxFolderAccess? access)
        {
            if (access is null) return;
            var folder = context?.UserFolders.FirstOrDefault(f => f.Name == name);
            entries.Add((folder?.Path ?? "", name, access, 1, folder?.Error));
        }
    }

    /// <summary>Edits only represented overrides in a detached snapshot. Null resets/removes an override, never denies a folder.</summary>
    public static SettingsData Edit(SettingsData settings, MxcFolderPermission row, SandboxFolderAccess? access)
    {
        if (access is not null and not SandboxFolderAccess.ReadOnly and not SandboxFolderAccess.ReadWrite and not SandboxFolderAccess.NoAccess)
            throw new ArgumentOutOfRangeException(nameof(access));
        if (row.IsRuntime && access is not null)
            throw new InvalidOperationException("Windows runtime access is read-only.");
        var result = MxcRequestBuilder.Snapshot(settings);
        var hasKnownField = false;
        foreach (var name in row.KnownFolders)
        {
            switch (name)
            {
                case "Documents": result.SandboxDocumentsAccess = access; hasKnownField = true; break;
                case "Desktop": result.SandboxDesktopAccess = access; hasKnownField = true; break;
                case "Downloads": result.SandboxDownloadsAccess = access; hasKnownField = true; break;
            }
        }
        var folders = (result.SandboxCustomFolders ?? []).Where(f => !SamePath(f.Path, row.Path)).ToList();
        if (access is { } value && (row.HasCustomGrant || !hasKnownField))
            folders.Add(new() { Path = NormalizePath(row.Path), Access = value });
        result.SandboxCustomFolders = folders;
        return result;
    }

    /// <summary>SDK path specificity, including user denies. Callers must separately veto immutable protected roots.</summary>
    public static SandboxFolderAccess? EffectiveAccess(string path, IEnumerable<string> readOnly,
        IEnumerable<string> readWrite, IEnumerable<string> userDenied)
    {
        var boundaries = readWrite.Select(p => (Path: p, Access: SandboxFolderAccess.ReadWrite))
            .Concat(readOnly.Select(p => (Path: p, Access: SandboxFolderAccess.ReadOnly)))
            .Concat(userDenied.Select(p => (Path: p, Access: SandboxFolderAccess.NoAccess)));
        // Iteration order gives equal paths the SDK's deny > RO > RW precedence.
        return SandboxPathRules.Effective(path, boundaries);
    }

    public static bool SamePath(string left, string right)
    {
        try { return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return string.Equals(left, right, StringComparison.OrdinalIgnoreCase); }
    }

    public static string NormalizePath(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new NotSupportedException("Folder grants must be fully qualified.");
        return MxcFolderAdmission.NormalizeIdentity(path);
    }
}
