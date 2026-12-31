using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Mxc.Sdk.V1;
using OpenClaw.Shared.Commands;

namespace OpenClaw.Shared.Mxc;

/// <summary>Builds the complete SDK policy without expanding caller-selected cwd or environment.</summary>
public static class MxcRequestBuilder
{
    public static SettingsData Snapshot(SettingsData settings) => settings with
    {
        SandboxCustomFolders = settings.SandboxCustomFolders?
            .Select(f => new SandboxCustomFolder { Path = f.Path, Access = f.Access }).ToList(),
    };

    public static string Fingerprint(SettingsData settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            settings.SystemRunFilesystemScope,
            settings.SystemRunAllowOutbound,
            settings.SandboxClipboard,
            settings.SandboxDocumentsAccess,
            settings.SandboxDownloadsAccess,
            settings.SandboxDesktopAccess,
            settings.SandboxCustomFolders,
            settings.SandboxTimeoutMs,
            settings.SandboxMaxOutputBytes,
            settings.SandboxUploadStagingPath,
            settings.SandboxMaxTransferBytes,
        })));

    public static ContainerRequest Build(
        CommandRequest command,
        SettingsData settings,
        string settingsDirectory,
        string scratchDirectory,
        MxcRequestContext? context = null)
        => Build(command, settings, settingsDirectory, scratchDirectory, context, MxcFolderAdmission.ReadMetadata);

    internal static ContainerRequest Build(
        CommandRequest command,
        SettingsData settings,
        string settingsDirectory,
        string scratchDirectory,
        MxcRequestContext? context,
        Func<string, MxcFolderAdmission.Metadata?> readMetadata,
        Func<string, MxcFolderAdmission.Metadata?>? readPhysicalMetadata = null,
        NodeSandboxResources? admittedResources = null)
    {
        context ??= MxcRequestContext.Capture(settingsDirectory);
        if (command.Env is { Count: > 0 })
            throw new NotSupportedException("Custom environment variables are not bound to command approval.");
        if (command.Argv is not { Count: > 0 })
            throw new NotSupportedException("MXC requires the approved executable argv.");
        if (!Path.IsPathFullyQualified(command.Argv[0]))
            throw new NotSupportedException("The approved executable must have a fully qualified path.");
        var image = ValidateExecutable(command.Argv[0]);
        if (Path.GetExtension(image).Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(image).Equals(".bat", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Batch files require an explicitly approved canonical cmd carrier.");

        var resources = admittedResources ?? ComposeResources(settings, settingsDirectory, scratchDirectory, context,
            readMetadata, readPhysicalMetadata);
        var cwd = string.IsNullOrWhiteSpace(command.Cwd) ? Normalize(scratchDirectory) : Normalize(command.Cwd);
        if ((!string.IsNullOrWhiteSpace(command.Cwd) &&
                resources.DataAccess.ExecutorPrivatePaths.Any(d => Within(cwd, d))) ||
            resources.DataAccess.ExecutorPrivatePaths.Any(d => Within(image, d)))
            throw new NotSupportedException("Executor runtime folders cannot be selected as command data, executables or working folders.");
        MxcFolderAdmission.Validate(cwd, readMetadata);
        if (resources.DataAccess.ProtectedPaths.Any(d => Within(cwd, d)) ||
            MxcFolderPermissions.EffectiveAccess(cwd, resources.ReadonlyPaths, resources.ReadwritePaths,
                resources.DeniedPaths) is null or SandboxFolderAccess.NoAccess)
            throw new NotSupportedException("The working folder is outside the granted scope. Grant it in Node Sandbox settings before retrying.");
        if (resources.DataAccess.ProtectedPaths.Any(d => Within(image, d)) ||
            MxcFolderPermissions.EffectiveAccess(image, resources.ReadonlyPaths, resources.ReadwritePaths,
                resources.DeniedPaths) is null or SandboxFolderAccess.NoAccess)
            throw new NotSupportedException("The approved executable is outside the granted scope. Grant its tools folder before retrying.");

        return CreateRequest(command.Argv, cwd, settings, resources);
    }

    internal static NodeSandboxResources ComposeResources(
        SettingsData settings, string settingsDirectory, string scratchDirectory, MxcRequestContext context,
        Func<string, MxcFolderAdmission.Metadata?> readMetadata,
        Func<string, MxcFolderAdmission.Metadata?>? readPhysicalMetadata = null,
        string? fixedWorkerDirectory = null)
    {
        var scope = settings.SystemRunFilesystemScope ?? SystemRunFilesystemScope.SelectedFolders;
        if (!Enum.IsDefined(scope)) throw new NotSupportedException("The file access scope is unsupported. Review Node Sandbox settings.");
        var scratch = Normalize(scratchDirectory);
        var protectedDenies = MxcPhysicalPaths.ProtectedPaths(context.ProtectedPaths.Append(settingsDirectory),
                readPhysicalMetadata ?? MxcFolderAdmission.ReadMetadata)
            .Select(ProtectedBoundary).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Unlike immutable sensitive roots, this namespace has executor-issued child grants.
        // Caller data still vetoes the entire logical/physical namespace independently.
        var otherNamespaces = context.PlatformRuntimeNamespaces.Select(Normalize)
            .Where(path => !Within(scratch, path)).ToArray();
        var privateDenies = MxcPhysicalPaths.ProtectedPaths(context.ExecutorPrivatePaths.Concat(otherNamespaces),
                readPhysicalMetadata ?? MxcFolderAdmission.ReadMetadata)
            .Select(ProtectedBoundary).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ro = new List<string>();
        var rw = new List<string>();
        var userDenies = new List<string>();
        if (scope is SystemRunFilesystemScope.UserFilesReadOnly or SystemRunFilesystemScope.UserFilesReadWrite)
        {
            _ = context.RequireFolder("Profile");
        }
        foreach (var folder in MxcFolderPermissions.Resolve(settings, context))
        {
            if (folder.Access is not null && folder.Error is not null)
                throw new NotSupportedException(
                    $"{string.Join(", ", folder.KnownFolders)} {folder.Path}: {folder.Error} Review Node Sandbox settings and retry.");
            if (folder.Access is not null && privateDenies.Any(p => Within(Normalize(folder.Path), p)) &&
                (folder.Access != SandboxFolderAccess.NoAccess ||
                    !otherNamespaces.Any(p => Within(Normalize(folder.Path), p))))
                throw new NotSupportedException("Executor runtime folders are private and cannot be overridden in Node Sandbox settings.");
            if (folder.Access == SandboxFolderAccess.NoAccess)
                userDenies.Add(Normalize(folder.Path));
            else
                AddFolder(folder.Path, folder.Access, ro, rw);
        }

        var windows = Normalize(context.WindowsDirectory);
        var runtimePaths = new[] { windows, Normalize(context.SystemDirectory) }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var infrastructureRo = runtimePaths.ToList();
        if (fixedWorkerDirectory is not null) infrastructureRo.Add(Normalize(fixedWorkerDirectory));
        var infrastructureRw = new[] { scratch };
        foreach (var path in ro.Concat(rw).Concat(infrastructureRo).Concat(infrastructureRw))
        {
            if (protectedDenies.Any(d => Within(path, d)))
                throw new NotSupportedException("A selected folder is protected. Choose No access for the conflicting grant in Node Sandbox settings.");
            if (IsVolumeRoot(path))
                throw new NotSupportedException("Volume roots are not an allowed file-access boundary. Select a non-root folder.");
            MxcFolderAdmission.Validate(path, readMetadata);
        }
        foreach (var path in userDenies)
        {
            if (IsVolumeRoot(path))
                throw new NotSupportedException("Volume roots are not an allowed file-access boundary. Select a non-root folder.");
            // User denies never move up to a missing ancestor: that would deny unrelated folders.
            // Admission rejects remapping aliases, so these exact logical boundaries are also physical.
            MxcFolderAdmission.Validate(path, readMetadata);
            var parent = Path.GetDirectoryName(path);
            if (parent is null || readMetadata(parent) is not { } metadata ||
                (metadata.Attributes & FileAttributes.Directory) == 0 || !MxcFolderAdmission.IsAdmissible(parent, metadata))
                throw new NotSupportedException(
                    $"The parent of No access folder '{path}' is unavailable. Restore that exact location and retry.");
        }

        return new(new(ro, rw, userDenies, protectedDenies, privateDenies), new(infrastructureRo, infrastructureRw));
    }

    internal static ContainerRequest CreateRequest(IReadOnlyList<string> argv, string cwd,
        SettingsData settings, NodeSandboxResources resources)
    {
        return new ContainerRequest(RenderArgv(argv))
        {
            Containment = new Containment.ProcessContainer
            {
                LearningMode = false,
                Ui = new ProcessContainerUiPolicy
                {
                    Isolation = ProcessContainerUiIsolation.Container,
                    DesktopSystemControl = false,
                    SystemSettings = ProcessContainerSystemSettings.None,
                    Ime = false,
                },
            },
            Filesystem = new FilesystemPolicy
            {
                ReadonlyPaths = resources.ReadonlyPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                ReadwritePaths = resources.ReadwritePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                DeniedPaths = resources.DeniedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                ClearPolicyOnExit = true,
            },
            Network = new NetworkPolicy
            {
                Egress = new NetworkEgressPolicy { Default = settings.SystemRunAllowOutbound ? NetworkAction.Allow : NetworkAction.Deny },
                Ingress = new NetworkIngressPolicy { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny },
            },
            Ui = new UiPolicy
            {
                // PowerShell initializes Win32k even without a window. Keep API compatibility
                // inside the container; desktop/job, clipboard and input restrictions are separate.
                Disable = false,
                Clipboard = settings.SandboxClipboard switch
                {
                    SandboxClipboardMode.Read => ClipboardPolicy.Read,
                    SandboxClipboardMode.Write => ClipboardPolicy.Write,
                    SandboxClipboardMode.Both => ClipboardPolicy.All,
                    _ => ClipboardPolicy.None,
                },
                AllowInputInjection = false,
            },
            WorkingDirectory = cwd,
        };
    }

    internal static string RenderArgv(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) throw new NotSupportedException("Approved executable argv is required.");
        if (argv.Any(a => a is null || a.Contains('\0')))
            throw new NotSupportedException("Command arguments cannot be null or contain NUL.");
        if (CanonicalCmdCarrier.IsCmdExecutable(argv[0]))
        {
            if (argv.Any(a => a.Contains('\r') || a.Contains('\n')))
                throw new NotSupportedException("Cmd arguments cannot contain line breaks.");
            if (SelectsCmdCommandMode(argv))
            {
                if (!CanonicalCmdCarrier.TryGetCanonicalPayload(argv, out var payload))
                    throw new NotSupportedException("Only the canonical cmd /d /s /c carrier can be transported.");
                return $"{Quote(argv[0])} {argv[1]} {argv[2]} {argv[3]} \"{payload}\"";
            }
        }

        return string.Join(" ", argv.Select(Quote));
    }

    private static bool SelectsCmdCommandMode(IReadOnlyList<string> argv)
    {
        // cmd scans its raw tail, including switches embedded in otherwise unrecognized text.
        return argv.Skip(1).Any(argument =>
            argument.Contains("/c", StringComparison.OrdinalIgnoreCase) ||
            argument.Contains("/k", StringComparison.OrdinalIgnoreCase) ||
            argument.Contains("/r", StringComparison.OrdinalIgnoreCase));
    }

    internal static string ValidateExecutable(string image)
    {
        if (!Path.IsPathFullyQualified(image))
            throw new NotSupportedException("The approved executable must have a fully qualified path.");
        if (image.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(component => component is not ("." or "..") &&
                (component.EndsWith('.') || component.EndsWith(' '))))
            throw new NotSupportedException("Executable paths cannot contain trailing dot or space aliases.");
        return Normalize(image);
    }

    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
            return argument;
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\') { slashes++; continue; }
            result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            result.Append(ch);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static List<string> ProtectedPaths(string settingsDirectory)
        => MxcRequestContext.Capture(settingsDirectory).ProtectedPaths
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static void AddFolder(string path, SandboxFolderAccess? access, List<string> ro, List<string> rw)
    {
        if (access is null or SandboxFolderAccess.Blocked) return;
        if (!Enum.IsDefined(access.Value)) throw new NotSupportedException("A folder has an unsupported access value. Review its permissions.");
        if (string.IsNullOrWhiteSpace(path)) throw new NotSupportedException("A selected folder could not be resolved.");
        (access == SandboxFolderAccess.ReadWrite ? rw : ro).Add(Normalize(path));
    }

    private static string Normalize(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new NotSupportedException("Folder grants and working folders must be fully qualified.");
        try { return MxcFolderAdmission.NormalizeIdentity(path); }
        catch (ArgumentException ex)
        {
            throw new NotSupportedException(
                "A folder or executable path is invalid. Review Node Sandbox settings and retry.", ex);
        }
    }

    private static string ProtectedBoundary(string path)
    {
        var boundary = Normalize(path);
        // PSEC accepts a missing leaf, but not missing parents. Deny the first missing
        // ancestor instead of creating host folders or dropping future protection.
        while (Path.GetDirectoryName(boundary) is { Length: > 0 } parent)
        {
            try
            {
                _ = File.GetAttributes(parent);
                return boundary;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                boundary = parent;
            }
        }
        throw new NotSupportedException("A protected path has no available parent. Review Node Sandbox settings.");
    }

    private static bool IsVolumeRoot(string path) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!),
        Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase);

    internal static bool Within(string path, string parent) =>
        string.Equals(path, parent, StringComparison.OrdinalIgnoreCase) ||
        (!IsVolumeRoot(parent) && path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));

    public static bool LegacyGrantWasFiltered(string path, string settingsDirectory)
    {
        try
        {
            var normalized = Normalize(path);
            return IsVolumeRoot(normalized) ||
                ProtectedPaths(settingsDirectory).Any(d => Within(normalized, d) || Within(d, normalized));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return true; }
    }

    public static string ResolveDownloadsFolder() => MxcRequestContext.Downloads();
}
