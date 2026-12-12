using OpenClaw.Shared;
using OpenClaw.Shared.Mxc;
using OpenClaw.Shared.Telemetry;
using OpenClaw.TestSupport;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public sealed class MxcCompanionPackagePathsTests
{
    private const string Local = @"C:\Users\fixture\AppData\Local";
    private static readonly MxcCompanionPackage Store = new(
        "OpenClawFoundation.OpenClaw", "CN=4BA40A7A-B719-4C40-BF91-84AF4F1136FC",
        "OpenClawFoundation.OpenClaw_0123456789abc");
    private static readonly MxcCompanionPackage Dev = new(
        "OpenClawFoundation.OpenClaw.Dev", "CN=OpenClaw Local Development",
        "OpenClawFoundation.OpenClaw.Dev_abcdef0123456");

    private static MxcRequestContext Context => new()
    {
        WindowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        SystemDirectory = Environment.SystemDirectory,
        UserFolders = [],
        ProtectedPaths =
        [
            Path.Combine(Local, "OpenClawTray"),
            Path.Combine(Local, "OpenClawTray-Dev"),
            @"C:\Users\fixture\AppData\Roaming\OpenClawTray",
            @"C:\Users\fixture\AppData\Roaming\OpenClawTray-Dev",
        ],
    };

    private static string[] Expected(MxcCompanionPackage package, string leaf, string local = Local) =>
        new[] { "Roaming", "Local" }.Select(folder =>
            Path.Combine(local, "Packages", package.FamilyName, "LocalCache", folder, leaf)).ToArray();

    private static string[] RuntimeRoots(MxcCompanionPackage package, string local = Local) =>
        new[] { "Runs", "FileWorkerCache" }.Select(leaf =>
            Path.Combine(local, "Packages", package.FamilyName, "LocalCache", "Local", "OpenClawMxc", leaf)).ToArray();
    private static string RuntimeNamespace(MxcCompanionPackage package, string local = Local) =>
        Path.Combine(local, "Packages", package.FamilyName, "LocalCache", "Local", "OpenClawMxc");

    [Fact]
    public void CurrentScratchRoot_ConfirmedNoPackageDoesNotReadPackageOrKnownFolder() =>
        Assert.Null(MxcCompanionPackagePaths.CurrentScratchRoot(15700,
            () => throw new InvalidOperationException("No package may be read."),
            () => throw new InvalidOperationException("No package path is needed.")));

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(122, false)]
    [InlineData(122, true)]
    public void CurrentScratchRoot_ConfirmedPackageUsesValidatedPhysicalRoot(int status, bool development)
    {
        var package = development ? Dev : Store;
        Assert.Equal(Path.Combine(Local, "Packages", package.FamilyName, "LocalCache", "Local", "OpenClawMxc", "Runs"),
            MxcCompanionPackagePaths.CurrentScratchRoot(status, () => package, () => Local));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(87)]
    public void CurrentScratchRoot_UnknownStatusNeverSelectsUnpackagedDefault(int status) =>
        Assert.Throws<NotSupportedException>(() => MxcCompanionPackagePaths.CurrentScratchRoot(status,
            () => throw new InvalidOperationException("Unconfirmed identity must not be read."),
            () => throw new InvalidOperationException("Unconfirmed storage must not be read.")));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentScratchRoot_LookupFailureNeverReturnsDefault(bool failIdentity) =>
        Assert.Throws<IOException>(() => MxcCompanionPackagePaths.CurrentScratchRoot(122,
            () => failIdentity ? throw new IOException("identity failure") : Store,
            () => throw new IOException("known-folder failure")));

    [Fact]
    public void ScratchRoot_RejectsUnexpectedIdentityOrPath()
    {
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.ScratchRoot(
            Store with { Publisher = Dev.Publisher }, Local));
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.ScratchRoot(
            Store with { FamilyName = @"..\foreign" }, Local));
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.ScratchRoot(Store, @"C:\"));
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.ScratchRoot(Store, "relative"));
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.CurrentScratchRoot(122,
            () => Store with { IsFramework = true }, () => Local));
        Assert.Throws<InvalidOperationException>(() => MxcCompanionPackagePaths.CurrentScratchRoot(122,
            () => Dev with { IsResourcePackage = true }, () => Local));
    }

    [Fact]
    public void EmptyInventory_PreservesDefaultProtectionWithoutRequiringAPackageOrLocalPath()
    {
        var original = Context;
        var snapshot = MxcCompanionPackagePaths.Capture(original, () => [],
            () => throw new InvalidOperationException("No package path is needed."));

        Assert.Equal(original.ProtectedPaths, snapshot.ProtectedPaths);
        Assert.Equal(original.WindowsDirectory, snapshot.WindowsDirectory);
        Assert.Equal(original.SystemDirectory, snapshot.SystemDirectory);
        Assert.NotSame(original.ProtectedPaths, snapshot.ProtectedPaths);
        Assert.Equal(original.ExecutorPrivatePaths, snapshot.ExecutorPrivatePaths);
        Assert.NotSame(original.ExecutorPrivatePaths, snapshot.ExecutorPrivatePaths);
        Assert.Equal(original.PlatformRuntimeNamespaces, snapshot.PlatformRuntimeNamespaces);
        Assert.NotSame(original.PlatformRuntimeNamespaces, snapshot.PlatformRuntimeNamespaces);
    }

    [Fact]
    public void UnrelatedAndWrongPublisherAndNonAppPackages_AreNotCompanion()
    {
        MxcCompanionPackage[] inventory =
        [
            Store with { Name = "OpenClawFoundation.OpenClaw.Other", FamilyName = "../unrelated" },
            Store with { Publisher = Dev.Publisher },
            Dev with { Publisher = Store.Publisher },
            Store with { Publisher = Store.Publisher + ", O=Other" },
            Dev with { Name = "OpenClawFoundation.OpenClaw.Dev.Patch" },
            Store with { Name = "OpenClawFoundation.OpenClawGateway" },
            Store with { IsFramework = true },
            Dev with { IsResourcePackage = true },
        ];

        var snapshot = MxcCompanionPackagePaths.Capture(Context, () => inventory, () => Local);
        Assert.Equal(Context.ProtectedPaths, snapshot.ProtectedPaths);
        Assert.Empty(snapshot.ExecutorPrivatePaths);
        Assert.Empty(snapshot.PlatformRuntimeNamespaces);
    }

    [Fact]
    public void BothRegistrations_AddOnlyTheirFourPrivateStateLeaves()
    {
        var snapshot = MxcCompanionPackagePaths.Capture(Context, () => [Store, Dev], () => Local);
        var expected = Context.ProtectedPaths.Concat(Expected(Store, "OpenClawTray"))
            .Concat(Expected(Dev, "OpenClawTray-Dev"));

        Assert.Equal(expected, snapshot.ProtectedPaths);
        Assert.Equal(RuntimeRoots(Store).Concat(RuntimeRoots(Dev)), snapshot.ExecutorPrivatePaths);
        Assert.Equal(new[] { RuntimeNamespace(Store), RuntimeNamespace(Dev) }, snapshot.PlatformRuntimeNamespaces);
        Assert.All(snapshot.ProtectedPaths.Skip(4), path => Assert.Contains(@"\LocalCache\", path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleRegistration_UsesWindowsReportedFamilyRatherThanAPublisherHash(bool development)
    {
        var package = development ? Dev : Store;
        var expected = Expected(package, development ? "OpenClawTray-Dev" : "OpenClawTray");
        var snapshot = MxcCompanionPackagePaths.Capture(Context, () => [package], () => Local);

        Assert.Equal(Context.ProtectedPaths.Concat(expected), snapshot.ProtectedPaths);
    }

    [Fact]
    public void DuplicateRegistrations_DeduplicatePathsWithWindowsCaseSemantics()
    {
        var snapshot = MxcCompanionPackagePaths.Capture(Context,
            () => [Store, Store with { FamilyName = Store.FamilyName.ToUpperInvariant() }, Dev, Dev],
            () => Local);

        Assert.Equal(8, snapshot.ProtectedPaths.Count);
        Assert.Equal(4, snapshot.ExecutorPrivatePaths.Count);
        Assert.Equal(2, snapshot.PlatformRuntimeNamespaces.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("OpenClawFoundation.OpenClaw_")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789abcd")]
    [InlineData("OpenClawFoundation.OpenClaw.Dev_0123456789abc")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab.")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab ")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab*")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab:")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab/")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789ab\\")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789abé")]
    [InlineData("OpenClawFoundation.OpenClaw_0123456789abc\\..\\Other")]
    public void MalformedMatchingFamily_BlocksInsteadOfCombiningAnUnsafeComponent(string? family)
    {
        var error = Assert.Throws<NotSupportedException>(() => MxcCompanionPackagePaths.Capture(
            Context, () => [Dev, Store with { FamilyName = family! }], () => Local));
        Assert.Contains("Companion package-state protection", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"C:\")]
    public void InvalidResolvedLocalPath_Blocks(string local)
    {
        Assert.Throws<NotSupportedException>(() => MxcCompanionPackagePaths.Capture(
            Context, () => [Store], () => local));
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("partial-inventory")]
    [InlineData("local-path")]
    public void ResolutionErrors_FailClosedVisiblyWithoutPartialProtection(string failure)
    {
        var error = Assert.Throws<NotSupportedException>(() => MxcCompanionPackagePaths.Capture(Context,
            () => failure switch
            {
                "inventory" => throw new UnauthorizedAccessException("fixture inventory failure"),
                "partial-inventory" => PartialInventory(),
                _ => [Store],
            },
            () => failure == "local-path" ? throw new IOException("fixture known-folder failure") : Local));

        Assert.Contains("Companion package-state protection could not be resolved", error.Message);
        Assert.NotNull(error.InnerException);
    }

    private static IEnumerable<MxcCompanionPackage> PartialInventory()
    {
        yield return Store;
        throw new IOException("fixture enumeration failure after a matching package");
    }

    [Fact]
    public void FreshCapture_ObservesNewInstallAndDetachesMutableInputs()
    {
        var inventory = new List<MxcCompanionPackage> { Store };
        var originalPaths = Context.ProtectedPaths.ToList();
        var originalRuntime = new List<string> { @"C:\fixture\runtime" };
        var originalNamespaces = new List<string> { @"C:\fixture\platform-runtime" };
        var folders = new List<MxcUserFolder> { new("Profile", @"C:\Users\fixture") };
        var original = Context with { ProtectedPaths = originalPaths, UserFolders = folders,
            ExecutorPrivatePaths = originalRuntime, PlatformRuntimeNamespaces = originalNamespaces };
        var first = MxcCompanionPackagePaths.Capture(original, () => inventory, () => Local);
        inventory.Add(Dev);
        var second = MxcCompanionPackagePaths.Capture(original, () => inventory, () => Local);
        originalPaths.Clear();
        originalRuntime.Clear();
        originalNamespaces.Clear();
        folders.Clear();

        Assert.Equal(6, first.ProtectedPaths.Count);
        Assert.Equal(8, second.ProtectedPaths.Count);
        Assert.Single(first.UserFolders);
        Assert.Single(second.UserFolders);
        Assert.Equal(3, first.ExecutorPrivatePaths.Count);
        Assert.Equal(5, second.ExecutorPrivatePaths.Count);
        Assert.Contains(@"C:\fixture\runtime", first.ExecutorPrivatePaths);
        Assert.Equal(2, first.PlatformRuntimeNamespaces.Count);
        Assert.Equal(3, second.PlatformRuntimeNamespaces.Count);
        Assert.Contains(@"C:\fixture\platform-runtime", first.PlatformRuntimeNamespaces);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.ProtectedPaths).Add("mutation"));
        Assert.Throws<NotSupportedException>(() => ((IList<MxcUserFolder>)first.UserFolders).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.ExecutorPrivatePaths).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<string>)first.PlatformRuntimeNamespaces).Clear());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Builder_PreservesFutureStateAndRuntimeDeniesWithOwnedPackageScratch(bool initializedDevRuntime)
    {
        using var fixture = new TempDirectory("mxc-companion-paths-");
        var local = fixture.Combine("Local");
        var leaves = Expected(Store, "OpenClawTray", local).Concat(Expected(Dev, "OpenClawTray-Dev", local)).ToArray();
        foreach (var leaf in leaves)
            Directory.CreateDirectory(Path.GetDirectoryName(leaf)!);
        var devRuntime = Path.Combine(local, "Packages", Dev.FamilyName, "LocalCache", "Local", "OpenClawMxc");
        if (initializedDevRuntime) Directory.CreateDirectory(devRuntime);
        var scratch = Path.Combine(local, "Packages", Store.FamilyName, "LocalCache", "Local", "OpenClawMxc", "Runs", "owned");
        Directory.CreateDirectory(scratch);
        var settings = fixture.Combine("settings");
        var snapshot = MxcCompanionPackagePaths.Capture(Context with { ProtectedPaths = [settings] },
            () => [Store, Dev], () => local);
        var command = new CommandRequest { Argv = [Path.Combine(Environment.SystemDirectory, "whoami.exe")] };

        var request = MxcRequestBuilder.Build(command, new(), settings, scratch, snapshot);

        var devDenies = initializedDevRuntime ? RuntimeRoots(Dev, local) : new[] { devRuntime };
        Assert.Equal(leaves.Prepend(settings).Concat(RuntimeRoots(Store, local)).Concat(devDenies).Append(devRuntime)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(),
            request.Filesystem!.DeniedPaths.Order());
        Assert.Equal(scratch, Assert.Single(request.Filesystem.ReadwritePaths));
        Assert.Null(request.Environment);
        Assert.All(leaves, leaf => Assert.False(Directory.Exists(leaf)));
        Assert.Throws<NotSupportedException>(() => MxcRequestBuilder.Build(command,
            new() { SandboxCustomFolders = [new() { Path = leaves[0], Access = SandboxFolderAccess.ReadWrite }] },
            settings, scratch, snapshot));
    }

    [Fact]
    public void RegisteredRuntimeRoots_RejectCoveringAndDescendantGrantsWithoutBlockingOwnScratch()
    {
        using var fixture = new TempDirectory("mxc-companion-runtime-");
        var local = fixture.Combine("Local");
        var roots = RuntimeRoots(Store, local).Concat(RuntimeRoots(Dev, local)).ToArray();
        foreach (var root in roots) Directory.CreateDirectory(Path.Combine(root, "child"));
        var scratch = Path.Combine(roots[0], "owned", "scratch");
        Directory.CreateDirectory(scratch);
        var settingsDirectory = fixture.Combine("settings");
        var context = MxcCompanionPackagePaths.Capture(Context with { ProtectedPaths = [settingsDirectory] },
            () => [Store, Dev], () => local);
        var settings = new SettingsData { SandboxCustomFolders =
        [
            new() { Path = Path.Combine(local, "Packages"), Access = SandboxFolderAccess.ReadWrite },
        ] };
        var command = new CommandRequest { Argv = [Path.Combine(Environment.SystemDirectory, "whoami.exe")] };
        var request = MxcRequestBuilder.Build(command, settings, settingsDirectory, scratch, context);
        Assert.Contains(scratch, request.Filesystem!.ReadwritePaths);
        foreach (var root in roots)
        {
            Assert.Contains(root, request.Filesystem.DeniedPaths);
            var cwd = new CommandRequest { Argv = command.Argv, Cwd = Path.Combine(root, "child") };
            Assert.Contains("Executor runtime folders", Assert.Throws<NotSupportedException>(() =>
                MxcRequestBuilder.Build(cwd, settings, settingsDirectory, scratch, context)).Message);
            var image = new CommandRequest { Argv = [Path.Combine(root, "child", "tool.exe")] };
            Assert.Contains("Executor runtime folders", Assert.Throws<NotSupportedException>(() =>
                MxcRequestBuilder.Build(image, settings, settingsDirectory, scratch, context)).Message);
            settings.SandboxCustomFolders.Add(new() { Path = Path.Combine(root, "child"), Access = SandboxFolderAccess.ReadWrite });
            Assert.Contains("private", Assert.Throws<NotSupportedException>(() =>
                MxcRequestBuilder.Build(command, settings, settingsDirectory, scratch, context)).Message);
            settings.SandboxCustomFolders.RemoveAt(settings.SandboxCustomFolders.Count - 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OtherPackageUploadsStayPrivateWhileSelectedUploadsKeepManagedPolicy(bool development)
    {
        using var fixture = new TempDirectory("mxc-companion-uploads-");
        var local = fixture.Combine("Local");
        var selected = development ? Dev : Store;
        var other = development ? Store : Dev;
        var selectedRoot = RuntimeNamespace(selected, local);
        var otherRoot = RuntimeNamespace(other, local);
        var uploads = Path.Combine(selectedRoot, "Uploads-fixture");
        var otherUploads = Path.Combine(otherRoot, "Uploads-fixture");
        Directory.CreateDirectory(uploads);
        Directory.CreateDirectory(otherUploads);
        var scratch = Path.Combine(selectedRoot, "Runs", "owned", "scratch");
        Directory.CreateDirectory(scratch);
        var settingsDirectory = fixture.Combine("settings");
        var context = MxcCompanionPackagePaths.Capture(Context with { ProtectedPaths = [settingsDirectory] },
            () => [Store, Dev], () => local);
        var settings = new SettingsData { SandboxCustomFolders =
        [
            new() { Path = Path.Combine(local, "Packages"), Access = SandboxFolderAccess.ReadWrite },
        ] };
        var resources = MxcRequestBuilder.ComposeResources(settings, settingsDirectory, scratch, context,
            MxcFolderAdmission.ReadMetadata);
        Assert.Contains(otherRoot, resources.DataAccess.ExecutorPrivatePaths);
        Assert.DoesNotContain(selectedRoot, resources.DataAccess.ExecutorPrivatePaths);
        Assert.Equal(SandboxFolderAccess.NoAccess, resources.DataAccess.EffectiveAccess(otherUploads));
        var ordinary = ManagedUploadPolicy.Apply(resources, uploads, owned: true, mutate: false);
        Assert.Equal(SandboxFolderAccess.ReadOnly, ordinary.DataAccess.EffectiveAccess(uploads));
        var upload = ManagedUploadPolicy.Apply(resources, uploads, owned: true, mutate: true);
        Assert.Equal(SandboxFolderAccess.ReadWrite, upload.DataAccess.EffectiveAccess(uploads));
        Assert.Throws<NotSupportedException>(() =>
            ManagedUploadPolicy.Apply(resources, otherUploads, owned: true, mutate: true));

        settings.SandboxCustomFolders.Add(new() { Path = otherUploads, Access = SandboxFolderAccess.NoAccess });
        var redundantDeny = MxcRequestBuilder.ComposeResources(settings, settingsDirectory, scratch, context,
            MxcFolderAdmission.ReadMetadata);
        Assert.Equal(SandboxFolderAccess.NoAccess, redundantDeny.DataAccess.EffectiveAccess(otherUploads));
        Assert.Equal(SandboxFolderAccess.ReadOnly,
            ManagedUploadPolicy.Apply(redundantDeny, uploads, owned: true, mutate: false).DataAccess.EffectiveAccess(uploads));
        foreach (var access in new[] { SandboxFolderAccess.ReadOnly, SandboxFolderAccess.ReadWrite })
        {
            settings.SandboxCustomFolders[^1] = new() { Path = otherUploads, Access = access };
            Assert.Contains("private", Assert.Throws<NotSupportedException>(() =>
                MxcRequestBuilder.ComposeResources(settings, settingsDirectory, scratch, context,
                    MxcFolderAdmission.ReadMetadata)).Message);
        }
        settings.SandboxCustomFolders[^1] = new()
        { Path = Path.Combine(selectedRoot, "Runs"), Access = SandboxFolderAccess.NoAccess };
        Assert.Contains("private", Assert.Throws<NotSupportedException>(() =>
            MxcRequestBuilder.ComposeResources(settings, settingsDirectory, scratch, context,
                MxcFolderAdmission.ReadMetadata)).Message);
    }

    [Fact]
    public async Task Runner_RefreshesInventoryPerCommandAndBlocksFailuresBeforeNativeAdmission()
    {
        using var fixture = new TempDirectory("mxc-companion-context-");
        var inventoryCalls = 0;
        var runner = new MxcCommandRunner(() => new(), () => fixture.Combine("settings"),
            () => new(true, false, true, [], isolationTier: "base-container", supportsProtectedPathDenies: true),
            spawn: _ => throw new InvalidOperationException("Native spawn must not run."),
            probe: _ => throw new InvalidOperationException("Native admission must not run."),
            scratchRoot: fixture.Combine("runs"),
            contextProvider: () => MxcCompanionPackagePaths.Capture(Context, () =>
            {
                inventoryCalls++;
                return PartialInventory();
            }, () => Local));
        var command = new CommandRequest { Argv = [Path.Combine(Environment.SystemDirectory, "whoami.exe")] };

        for (var i = 0; i < 2; i++)
        {
            var result = await runner.RunAsync(command);
            Assert.Equal(-1, result.ExitCode);
            Assert.Equal(NodeToolExecutionMode.Sandbox, result.ExecutionMode);
            Assert.Equal(NodeToolErrorCategory.SandboxDenied, result.ErrorCategory);
            Assert.Contains("Companion package-state protection could not be resolved", result.Stderr);
        }
        Assert.Equal(2, inventoryCalls);
        Assert.Empty(Directory.GetDirectories(fixture.Combine("runs")));
    }

    [Fact]
    public void NodeFactory_InjectsFreshWindowsContextAndKeepsPackageDiscoveryOutOfShared()
    {
        // retirement_condition: replace when NodeService composition is executable without WinUI.
        var root = TestRepositoryPaths.GetRepositoryRoot();
        var node = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Services", "NodeService.cs"));
        var factoryStart = node.IndexOf("private ICommandRunner BuildSystemRunRunner()", StringComparison.Ordinal);
        var factoryEnd = node.IndexOf("private NodeSandboxExecutor? _sandboxExecutor", factoryStart, StringComparison.Ordinal);
        Assert.Contains("contextProvider: () => MxcWindowsRequestContext.Capture(settingsDirectory)",
            node[factoryStart..factoryEnd]);
        Assert.Contains("_settings?.SandboxPolicies", node[factoryStart..factoryEnd]);
        Assert.Contains("_sandboxExecutor ??= new NodeSandboxExecutor(", node[factoryStart..factoryEnd]);
        Assert.Contains("return new MxcCommandRunner(_sandboxExecutor)", node[factoryStart..factoryEnd]);
        Assert.Contains("PlatformScratchRootProvider = MxcWindowsRequestContext.GetPackagedScratchRoot,",
            node[factoryStart..factoryEnd]);
        Assert.DoesNotContain("GetPackagedScratchRoot()", node[factoryStart..factoryEnd]);
        var adapter = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Tray.WinUI", "Services", "MxcWindowsRequestContext.cs"));
        Assert.Contains("new PackageManager().FindPackagesForUser(string.Empty)", adapter);
        Assert.Contains("MxcRequestContext.Capture(settingsDirectory), EnumeratePackages, UnredirectedLocalAppData", adapter);
        Assert.Contains("KF_FLAG_NO_PACKAGE_REDIRECTION = 0x00010000", adapter);
        var inventoryStart = adapter.IndexOf("private static IEnumerable<MxcCompanionPackage> EnumeratePackages()", StringComparison.Ordinal);
        Assert.True(inventoryStart >= 0);
        Assert.DoesNotContain("Package.Current", adapter[inventoryStart..]);
        Assert.DoesNotContain("PackageHelper", adapter);
        Assert.Contains("GetCurrentPackageFullName(ref length, IntPtr.Zero)", adapter);
        Assert.Contains("MxcCompanionPackagePaths.CurrentScratchRoot(status, CurrentPackage, UnredirectedLocalAppData)", adapter);
        Assert.Contains("var package = global::Windows.ApplicationModel.Package.Current;", adapter);
        Assert.Contains("new(id.Name, id.Publisher, id.FamilyName, package.IsFramework, package.IsResourcePackage)", adapter);
        var runner = File.ReadAllText(Path.Combine(root, "src", "OpenClaw.Shared", "Mxc", "NodeSandboxExecutor.cs"));
        Assert.DoesNotContain("Windows.Management.Deployment", runner);
        Assert.DoesNotContain("PackageManager", runner);
    }
}
