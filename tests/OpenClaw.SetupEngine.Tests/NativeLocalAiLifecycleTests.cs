using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Connection.NativeGateway;
using OpenClaw.Shared;
using OpenClaw.Shared.Inference;
using OpenClaw.TestSupport;
using OpenClawTray.Services;

namespace OpenClaw.SetupEngine.Tests;

public sealed class NativeLocalAiLifecycleTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("remote")]
    [InlineData("native")]
    [InlineData("active-native-with-wsl")]
    [InlineData("staged-native-with-wsl")]
    [InlineData("ambiguous")]
    [InlineData("unavailable")]
    public async Task UnboundStartupRequiresAnExplicitWslOwner(string selection)
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var wsl = Record with { Id = "wsl", NativePackageFamilyName = null,
            NativeRuntimeContract = null, SetupManagedDistroName = "fixture-wsl" };
        if (selection is "native" or "active-native-with-wsl") registry.AddOrUpdate(Record);
        if (selection is "remote") registry.AddOrUpdate(Record with
        { IsLocal = false, NativePackageFamilyName = null, NativeRuntimeContract = null });
        if (selection is "native" or "remote" or "active-native-with-wsl") registry.SetActive(Record.Id);
        if (selection is "ambiguous" or "staged-native-with-wsl" or "active-native-with-wsl") registry.AddOrUpdate(wsl);
        if (selection is "ambiguous") registry.AddOrUpdate(wsl with { Id = "second", SetupManagedDistroName = "second" });
        var lifecycle = new LocalAiGatewayLifecycle(new(directory.Path), directory.Path,
            () => selection == "unavailable" ? null : registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        if (selection == "staged-native-with-wsl") lifecycle.Register(Record, new RpcTransport());

        Assert.False(lifecycle.CanStartWslAutomatically);
        Assert.Equal(selection is "native" or "active-native-with-wsl" or "staged-native-with-wsl",
            lifecycle.RequiresNativeSelection);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() =>
            lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default));
        Assert.False(lifecycle.HasNativeBinding);
    }

    [Fact]
    public async Task NativeSelectionChangesReachRuntimeWithoutRetargetingWslOwnership()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var wslRecord = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(wslRecord);
        registry.AddOrUpdate(Record);
        registry.SetActive(wslRecord.Id);
        var wsl = new CountingWsl();
        var lifecycle = new LocalAiGatewayLifecycle(new(directory.Path), directory.Path,
            () => registry, () => null, wsl, NullLogger.Instance);
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = new(directory.Path), EndpointLifecycle = lifecycle }, NullLogger.Instance);
        int changes = 0;
        runtime.SelectionChanged += (_, _) => changes++;
        var transport = new RpcTransport();
        Assert.False(runtime.RequiresNativeSelection);

        lifecycle.Register(Record, transport);
        Assert.True(runtime.RequiresNativeSelection);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() =>
            lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default));
        lifecycle.Release(transport);
        Assert.False(runtime.RequiresNativeSelection);
        Assert.Equal(2, changes);
        await lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default);

        registry.SetActive(Record.Id);
        Assert.True(runtime.RequiresNativeSelection);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() =>
            lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default));
        registry.SetActive(wslRecord.Id);
        Assert.False(runtime.RequiresNativeSelection);
        await lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default);
        Assert.Equal(0, wsl.Calls);
        Assert.Equal(0, transport.Writes);
        Assert.False(lifecycle.HasNativeBinding);
    }

    [Fact]
    public async Task ReceiptlessSetupWithdrawalReleasesOwnershipAndResumesObservation()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);
        var host = new SetupLocalAiHost(
            () => throw new InvalidOperationException("No WSL inspection."),
            () => fixture.Registry, () => runtime,
            ct => new LocalAiManifestStore(fixture.Paths).LoadAsync(ct),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(RepairHardware()),
            () => throw new InvalidOperationException("No publication."),
            nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);

        await host.WithdrawNativeAsync(default);

        Assert.False(fixture.Store.Exists);
        Assert.False(runtime.HasReleasableOwnership);
        Assert.False(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.Equal(LocalAiRuntimeState.NotInstalled, (await runtime.RefreshAsync()).State);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Fact]
    public async Task WslStartupRevalidatesItsPinnedOwnerBeforeAdmission()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var record = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(record);
        var lifecycle = new LocalAiGatewayLifecycle(new(directory.Path), directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        Assert.True(lifecycle.CanStartWslAutomatically);
        await lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default);
        registry.Remove(record.Id);
        registry.AddOrUpdate(record with { Id = "replacement" });
        Assert.False(lifecycle.CanStartWslAutomatically);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() =>
            lifecycle.PrepareStartAsync(LocalAiOnboardingTests.Install(), default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WslHandoffWaitsForManagedRuntimeWithoutStartingIt(bool markedManaged)
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var record = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(record);
        registry.SetActive(record.Id);
        var paths = new LocalAiPaths(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        var install = await SaveWslInstallAsync(paths);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped) with
            { ModelId = null, Ownership = LocalAiOwnership.None });
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            record.Id, GatewayDashboardBinding.Capture(record),
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), "main", 1,
            IdentityBinding: new string('A', 64), SessionKey: "agent:main:main", RequiresManagedLocalAi: markedManaged);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.TrackWslStartup(startup.Task);

        var waiting = lifecycle.WaitForRuntimeAsync(completion, runtime, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy);
        startup.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, runtime.Calls);
    }

    [Theory]
    [InlineData(LocalAiRuntimeState.Failed, false)]
    [InlineData(LocalAiRuntimeState.Conflict, false)]
    [InlineData(LocalAiRuntimeState.Failed, true)]
    [InlineData(LocalAiRuntimeState.Conflict, true)]
    public async Task WslHandoffHandlesTerminalRuntimeAccordingToSelection(
        LocalAiRuntimeState terminalState, bool markedManaged)
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var record = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(record);
        registry.SetActive(record.Id);
        var paths = new LocalAiPaths(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        var install = await SaveWslInstallAsync(paths);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped) with
            { ModelId = null, Ownership = LocalAiOwnership.None });
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            record.Id, GatewayDashboardBinding.Capture(record),
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), "main", 1,
            IdentityBinding: new string('A', 64), SessionKey: "agent:main:main", RequiresManagedLocalAi: markedManaged);
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.TrackWslStartup(startup.Task);

        var waiting = lifecycle.WaitForRuntimeAsync(completion, runtime, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install, terminalState);
        if (markedManaged)
        {
            startup.SetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        else
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(2));
            startup.SetResult();
        }
    }

    [Fact]
    public async Task OrdinaryWslHandoffWithoutOwnedStartupDoesNotWaitForStoppedRuntime()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var record = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(record);
        registry.SetActive(record.Id);
        var paths = new LocalAiPaths(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        var install = await SaveWslInstallAsync(paths);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped));
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            record.Id, GatewayDashboardBinding.Capture(record),
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), "main", 1,
            IdentityBinding: new string('A', 64), SessionKey: "agent:main:main");

        await lifecycle.WaitForRuntimeAsync(completion, runtime, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, runtime.Calls);
    }

    [Fact]
    public async Task OrdinaryRemoteGatewayHandoffDoesNotJoinWslOwnersStartup()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var owner = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        var remote = new GatewayRecord { Id = "remote", Url = "wss://remote.example:18789" };
        registry.AddOrUpdate(owner);
        registry.AddOrUpdate(remote);
        registry.SetActive(remote.Id);
        var paths = new LocalAiPaths(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        var install = await SaveWslInstallAsync(paths);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped));
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.TrackWslStartup(startup.Task);
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            remote.Id, GatewayDashboardBinding.Capture(remote),
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), "main", 1,
            IdentityBinding: new string('A', 64), SessionKey: "agent:main:main");

        await lifecycle.WaitForRuntimeAsync(completion, runtime, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(startup.Task.IsCompleted);
        registry.SetActive(owner.Id);
        var ownedCompletion = completion with
        {
            GatewayId = owner.Id,
            EndpointBinding = GatewayDashboardBinding.Capture(owner)
        };
        var waiting = lifecycle.WaitForRuntimeAsync(ownedCompletion, runtime, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy);
        startup.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task OrdinaryWslHandoffCanVerifyHealthyUnmanagedRouteWhileStartupIsPending()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        var record = new GatewayRecord
        { Id = "wsl", IsLocal = true, Url = "ws://127.0.0.1:18789", SetupManagedDistroName = "fixture-wsl" };
        registry.AddOrUpdate(record);
        registry.SetActive(record.Id);
        var paths = new LocalAiPaths(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        var install = await SaveWslInstallAsync(paths);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy) with
            { ModelId = "other", Ownership = LocalAiOwnership.None });
        var startup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifecycle.TrackWslStartup(startup.Task);
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            record.Id, GatewayDashboardBinding.Capture(record),
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), "main", 1,
            IdentityBinding: new string('A', 64), SessionKey: "agent:main:main");

        await lifecycle.WaitForRuntimeAsync(completion, runtime, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(startup.Task.IsCompleted);
        startup.SetResult();
    }

    private static async Task<LocalAiResolvedInstall> SaveWslInstallAsync(LocalAiPaths paths)
    {
        var original = LocalAiOnboardingTests.Install().Manifest;
        var revision = new string('a', 40);
        var manifest = original with
        {
            RuntimeAssets = [original.ModelAsset with { FileName = "runtime.zip" }],
            ModelId = $"test/model@{revision}",
            ModelAsset = original.ModelAsset with
            { SourceUrl = $"https://huggingface.co/test/model/resolve/{revision}/test.gguf" },
        };
        var store = new LocalAiManifestStore(paths);
        await store.SaveAsync(manifest);
        return (await store.LoadAsync())!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedNoOwnerStartupLeavesLegacyNativeRepairAvailable(bool verified)
    {
        using var directory = new TempDirectory();
        var paths = new LocalAiPaths(directory.Path);
        var store = new LocalAiManifestStore(paths);
        var original = LocalAiOnboardingTests.Install().Manifest;
        var revision = new string('a', 40);
        var manifest = original with
        {
            RuntimeAssets = [original.ModelAsset with { FileName = "runtime.zip" }],
            ModelId = $"test/model@{revision}",
            ModelAsset = original.ModelAsset with
            { SourceUrl = $"https://huggingface.co/test/model/resolve/{revision}/test.gguf" },
        };
        await store.SaveAsync(manifest);
        var before = await File.ReadAllTextAsync(paths.ManifestPath);
        var registry = new GatewayRegistry(directory.Path);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path,
            () => registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = paths, EndpointLifecycle = lifecycle }, NullLogger.Instance);
        Assert.False(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.False(lifecycle.CanStartWslAutomatically);

        // Even a queued/explicit start is rejected before quiesce can mark an
        // unowned route uncertain. No process or Gateway configuration is touched.
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => runtime.EnsureStartedAsync());
        if (!verified)
            Assert.Equal(LocalAiRuntimeState.Failed, (await runtime.RefreshAsync()).State);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => runtime.StopAsync());
        Assert.False(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.Equal(LocalAiOwnership.None, runtime.Snapshot.Ownership);
        Assert.Null(runtime.Snapshot.ProcessId);

        var rpc = new RpcTransport();
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => registry,
            () => runtime, ct => store.LoadAsync(ct), (_, _) => Task.FromResult(verified),
            _ => Task.FromResult(new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
                [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                    DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false)),
            () => throw new InvalidOperationException(), nativeLifecycle: lifecycle);
        host.ConfigureNative(Record, rpc, _ => Task.CompletedTask);
        var observed = await host.ObserveAsync(default);
        Assert.Equal(verified ? LocalAiOnboardingState.StartAndUse : LocalAiOnboardingState.Repair, observed.State);
        if (!verified)
            Assert.Equal(observed.Target, await host.RevalidateReviewAsync(observed, default));
        Assert.False(lifecycle.HasNativeBinding);
        Assert.Equal(0, rpc.Writes);
        Assert.Empty(registry.GetAll());
        Assert.Equal(before, await File.ReadAllTextAsync(paths.ManifestPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRepairRetainsGenuineOwnedOrUncertainRuntime(bool owned)
    {
        using var fixture = new Fixture();
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Failed) with
            {
                Ownership = owned ? LocalAiOwnership.CompanionManaged : LocalAiOwnership.None,
                GatewayRouteRequiresResolution = !owned,
            });
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => fixture.Registry,
            () => runtime, _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install),
            (_, _) => Task.FromResult(false),
            _ => Task.FromResult(new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
                [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                    DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false)),
            () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var observed = await host.ObserveAsync(default);
        Assert.Equal(LocalAiOnboardingState.Repair, observed.State);
        await Assert.ThrowsAsync<LocalAiRepairRequiresStopException>(() => host.RevalidateReviewAsync(observed, default));
        Assert.Equal(owned, runtime.Snapshot.Ownership == LocalAiOwnership.CompanionManaged);
        Assert.Equal(!owned, runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task ReopenedNativeBindingRequiresResolutionAcrossReadOnlyRefresh()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);
        Assert.True(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.True((await runtime.RefreshAsync()).GatewayRouteRequiresResolution);
        Assert.True(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.False(fixture.Lifecycle.CanStartWslAutomatically);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("json")]
    [InlineData("schema")]
    public async Task MissingOrInvalidInstallCanStopOnlyAfterOriginalGatewayConfirmsWithdrawal(string damage)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true, AutomaticRecoveryEnabled = true });
        if (damage != "missing")
            await File.WriteAllTextAsync(fixture.Paths.ManifestPath, damage == "json" ? "{" : "{\"schemaVersion\":999}");
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);
        await fixture.Lifecycle.ResumeAsync(runtime);
        Assert.True((await runtime.RefreshAsync()).GatewayRouteRequiresResolution);
        Assert.Null(runtime.Snapshot.ProcessId);
        var stopped = await runtime.StopAsync();
        Assert.Equal(LocalAiRuntimeState.Stopped, stopped.State);
        Assert.False(stopped.GatewayRouteRequiresResolution);
        Assert.Equal(LocalAiOwnership.None, stopped.Ownership);
        Assert.Equal(LocalAiRuntimeState.Stopped, (await runtime.RefreshAsync()).State);
        Assert.True(fixture.Store.Exists);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.False(fixture.Store.Load()!.AutomaticRecoveryEnabled);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);

        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => fixture.Registry,
            () => runtime, ct => new LocalAiManifestStore(fixture.Paths).LoadAsync(ct),
            (_, _) => Task.FromResult(false), _ => Task.FromResult(RepairHardware()),
            () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var observed = await host.ObserveAsync(default);
        Assert.Equal(damage == "missing" ? LocalAiOnboardingState.SetUp : LocalAiOnboardingState.Repair, observed.State);
        Assert.Equal(observed.Target, await host.RevalidateReviewAsync(observed, default));
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("primary")]
    [InlineData("allowlist")]
    [InlineData("customized-allowlist")]
    [InlineData("identity")]
    [InlineData("offline")]
    public async Task MissingInstallNeverClearsOwnershipWithoutExactWithdrawalProof(string conflict)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true, AutomaticRecoveryEnabled = true });
        if (conflict == "provider") fixture.Rpc.Config["models"]!["providers"]!["llamacpp"] = new JsonObject();
        if (conflict == "primary") fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "changed/model";
        if (conflict == "allowlist") fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model] = new JsonObject();
        if (conflict == "customized-allowlist")
            fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model] = new JsonObject { ["alias"] = "user label" };
        if (conflict == "identity") fixture.Rpc.Route = fixture.Rpc.Route with { IdentityBinding = new string('B', 64) };
        if (conflict == "offline") fixture.Rpc.IsConnected = false;
        var config = fixture.Rpc.Config.ToJsonString();
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => runtime.StopAsync());
        if (conflict == "customized-allowlist")
        {
            Assert.Contains("Do not delete", error.Message);
            Assert.Contains("original installation receipt", error.Message);
            Assert.DoesNotContain("remove its Companion-added allowlist entry", error.Message);
        }
        Assert.True(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.False(fixture.Store.Load()!.AutomaticRecoveryEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ReleaseOwnershipAsync());
        Assert.Equal(config, fixture.Rpc.Config.ToJsonString());
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task PendingBindingWithMissingFilesHydratesStatusAndCanWithdrawBeforeRepair()
    {
        using var fixture = new Fixture();
        var original = fixture.Install.Manifest;
        var revision = new string('a', 40);
        var store = new LocalAiManifestStore(fixture.Paths);
        await store.SaveAsync(original with
        {
            RuntimeAssets = [original.ModelAsset with { FileName = "runtime.zip" }],
            ModelId = $"test/model@{revision}",
            ModelAsset = original.ModelAsset with
            { SourceUrl = $"https://huggingface.co/test/model/resolve/{revision}/test.gguf" },
        });
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true, AutomaticRecoveryEnabled = true });
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);
        await fixture.Lifecycle.ResumeAsync(runtime);
        var observed = await runtime.RefreshAsync();
        Assert.Equal(LocalAiRuntimeState.Failed, observed.State);
        Assert.Equal(original.ModelCatalogId, observed.ModelId);
        Assert.True(observed.GatewayRouteRequiresResolution);
        var stopped = await runtime.StopAsync();
        Assert.Equal(LocalAiRuntimeState.Stopped, stopped.State);
        Assert.False(stopped.GatewayRouteRequiresResolution);
        Assert.True(fixture.Store.Exists);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Null(stopped.ProcessId);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    private static HostHardwareInfo RepairHardware() => new(Architecture.X64, 128L << 30, 100L << 30,
        [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
            DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);

    [Fact]
    public void LegacyBindingRetainsAutomaticRecoveryDefault()
    {
        var oldReceipt = JsonSerializer.SerializeToNode(new LocalAiNativeBinding(
            "gateway", "endpoint", "identity", "llamacpp/model", null, "hash", false))!.AsObject();
        oldReceipt.Remove(nameof(LocalAiNativeBinding.AutomaticRecoveryEnabled));
        Assert.True(oldReceipt.Deserialize<LocalAiNativeBinding>()!.AutomaticRecoveryEnabled);
    }

    [Fact]
    public async Task ExplicitStopPersistsAcrossReconnectsAndNewLifecycleUntilExplicitStart()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        var writes = fixture.Rpc.Writes;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped));
        var reopened = fixture.CreateLifecycle();
        await reopened.ResumeAsync(runtime);
        await reopened.ResumeAsync(runtime);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal(2, runtime.WithdrawOnlyCalls);
        Assert.Equal(writes, fixture.Rpc.Writes);
        Assert.False(fixture.Store.Load()!.AutomaticRecoveryEnabled);
        Assert.True(fixture.Store.Exists);
        await reopened.SetAutomaticRecoveryEnabledAsync(true);
        await reopened.ResumeAsync(runtime);
        Assert.Equal(1, runtime.Calls);
    }

    [Fact]
    public async Task FinishedStoppedWslStartupFailsManagedHandoffWithoutStartingIt()
    {
        foreach (var state in new[] { LocalAiRuntimeState.Stopped, LocalAiRuntimeState.NotInstalled,
            LocalAiRuntimeState.Failed, LocalAiRuntimeState.Conflict })
        {
            var install = LocalAiOnboardingTests.Install();
            var runtime = new LocalAiOnboardingTests.FakeRuntime(
                LocalAiOnboardingTests.RuntimeSnapshot(install, state));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LocalAiGatewayLifecycle.WaitForRecoveryAsync(
                    LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), runtime, () => Task.CompletedTask,
                    deadline.Token, failOnTerminalState: true));
            Assert.Equal(0, runtime.Calls);
        }
    }

    [Fact]
    public async Task HandoffReadsRuntimeAfterOwnedStartupCompletesBeforeTerminalDecision()
    {
        var install = LocalAiOnboardingTests.Install();
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await LocalAiGatewayLifecycle.WaitForRecoveryAsync(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), runtime, () =>
            {
                runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy);
                return Task.CompletedTask;
            }, deadline.Token, failOnTerminalState: true);
        Assert.Equal(0, runtime.Calls);
    }

    [Fact]
    public async Task OrdinaryHandoffJoinsAnAdmittedPinnedRecoveryButDoesNotRequireItsSuccess()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            Record.Id, GatewayDashboardBinding.Capture(Record), fixture.Model, "main", 1,
            IdentityBinding: fixture.Rpc.Route.IdentityBinding, RequiresManagedLocalAi: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Starting))
        {
            OnStartAsync = () => release.Task,
        };
        var original = fixture.Store.Load()!;
        fixture.Store.Save(original with { VerificationEndpoint = fixture.Install.Endpoint });
        Assert.True(fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, default).IsCompletedSuccessfully);
        fixture.Store.Save(original);
        var recovery = fixture.Lifecycle.ResumeAsync(runtime);
        Assert.False(recovery.IsCompleted);
        fixture.Store.Save(original with { VerificationEndpoint = fixture.Install.Endpoint });
        using var cancellation = new CancellationTokenSource();
        var waiting = fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, cancellation.Token);
        try
        {
            Assert.False(waiting.IsCompleted);
            Assert.True(fixture.Lifecycle.WaitForRuntimeAsync(completion with { GatewayId = "other" },
                runtime, cancellation.Token).IsCompletedSuccessfully);
            using var canceled = new CancellationTokenSource();
            var abandoned = fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, canceled.Token);
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.False(recovery.IsCompleted);
            runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Failed);
        }
        finally { release.SetResult(); }
        await recovery;
        await waiting;
        Assert.True(fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, default).IsCompletedSuccessfully);
        Assert.Equal(1, runtime.Calls);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("key")]
    [InlineData("race")]
    [InlineData("second-rejection")]
    public async Task LiveRestartRequiresStableInferenceAndConfirmedWithdrawal(string change)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        ReadMasked(fixture);
        var rpc = fixture.Rpc;
        rpc.Patches.Clear();
        rpc.ConcurrentWrites = 1;
        rpc.ConcurrentWrite = config => config["policy"] = "keep";
        var retained = await fixture.Lifecycle.QuiesceForRepublishAsync(fixture.Install, default);
        Assert.Equal(fixture.Install.Endpoint, retained.RestoreEndpoint);
        var pinned = fixture.Store.Load();
        rpc.VerificationSucceeds = change != "key";
        rpc.ChangeDuringVerification = change == "race";
        if (change == "second-rejection")
        {
            rpc.ConcurrentWrites = 1;
            rpc.ConcurrentWrite = config =>
                config["models"]!["providers"]!["llamacpp"]!["apiKey"] = "operator-edit";
        }
        var result = await fixture.Lifecycle.WithdrawRetainedRouteAsync(fixture.Install, default);

        Assert.Equal(change == "policy", result.Success);
        Assert.Null(result.RestoreEndpoint);
        Assert.Equal(1, rpc.Verifications);
        Assert.Equal("keep", rpc.Config["policy"]!.GetValue<string>());
        Assert.Equal(change == "policy" ? 2 : 1, rpc.Writes);
        var provider = rpc.Config["models"]!["providers"]!["llamacpp"];
        if (change == "policy")
        {
            Assert.Null(provider);
            Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
            Assert.Equal(3, rpc.Writes);
        }
        else if (change == "second-rejection")
        {
            Assert.Equal("operator-edit", provider!["apiKey"]!.GetValue<string>());
            Assert.Equal(2, rpc.Rejections);
            var receipt = fixture.Store.Load()!;
            Assert.NotEqual(rpc.Revision.ToString(), receipt.ConfigHash);
            Assert.Equal(fixture.Install.Endpoint, receipt.VerificationEndpoint);
            var reopened = fixture.CreateLifecycle();
            reopened.Register(Record, rpc);
            rpc.VerificationSucceeds = false;
            Assert.False((await reopened.PublishAsync(fixture.Install)).Success);
            Assert.Equal(2, rpc.Verifications);
            var external = rpc.Config.DeepClone();
            Assert.False((await reopened.QuiesceAsync(fixture.Install)).Success);
            Assert.Equal(receipt, fixture.Store.Load());
            Assert.True(JsonNode.DeepEquals(external, rpc.Config));
            Assert.Equal(2, rpc.Patches.Count);
            Assert.Equal(1, rpc.Writes);
        }
        else
        {
            Assert.NotNull(provider);
            Assert.Equal(pinned, fixture.Store.Load());
            Assert.Single(rpc.Patches);
        }
    }

    [Fact]
    public async Task PinnedRestartPreservesCustomizedAllowlistAndProvider()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        ReadMasked(fixture);
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = config =>
            config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"] = "operator";

        Assert.False((await fixture.Lifecycle.QuiesceForRepublishAsync(fixture.Install, default)).Success);
        var edited = fixture.Rpc.Config.DeepClone();
        Assert.False((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.True(JsonNode.DeepEquals(edited, fixture.Rpc.Config));
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(1, fixture.Rpc.Rejections);
    }

    [Fact]
    public async Task HandoffIgnoresStaleCompletedRecoveryAndJoinsTheNextRecovery()
    {
        var install = LocalAiOnboardingTests.Install();
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped));
        Task recovery = Task.CompletedTask;
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = LocalAiGatewayLifecycle.WaitForRecoveryAsync(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install), runtime, () =>
            {
                if (!recovery.IsCompleted) joined.TrySetResult();
                return recovery;
            }, default);
        Assert.False(waiting.IsCompleted);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recovery = next.Task;
        await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Healthy);
        Assert.False(waiting.IsCompleted);
        next.SetResult();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, runtime.Calls);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task HandoffWaitsForOwnedRuntimeWithoutStartingOrReplayingIt(bool cancel, bool managedUse)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        if (!managedUse)
        {
            Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
            await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
        }
        var writes = fixture.Rpc.Writes;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped));
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            Record.Id, GatewayDashboardBinding.Capture(Record), fixture.Model, "main", 1,
            IdentityBinding: fixture.Rpc.Route.IdentityBinding, RequiresManagedLocalAi: managedUse);
        using var cancellation = new CancellationTokenSource();
        var waiting = fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        else
        {
            runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy);
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, runtime.Calls);
        Assert.Equal(writes, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandoffKeepsManagedRuntimeChecksSeparateFromOrdinaryGatewayVerification(bool managedUse)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        if (!managedUse)
        {
            Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
            await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
        }
        var writes = fixture.Rpc.Writes;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy) with { ModelId = "different" });
        var completion = new GatewayAiSetupCompletion(SetupCompletionIntent.CustodianOnboarding,
            Record.Id, GatewayDashboardBinding.Capture(Record), fixture.Model, "main", 1,
            IdentityBinding: fixture.Rpc.Route.IdentityBinding, RequiresManagedLocalAi: managedUse);
        if (managedUse)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, default));
        else
        {
            await fixture.Lifecycle.WaitForRuntimeAsync(completion, runtime, default);
            var client = new GatewayAiSetupClient(fixture.Rpc, fixture.Model);
            Assert.Equal(fixture.Model, (await SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default)).ModelRef);
            fixture.Rpc.VerificationSucceeds = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default));
        }
        Assert.Equal(0, runtime.Calls);
        Assert.Equal(writes, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinishedUnhealthyRecoveryLeavesOnlyOrdinarySelectionToGatewayVerification(bool managedUse)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var writes = fixture.Rpc.Writes;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Failed));
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var waiting = LocalAiGatewayLifecycle.WaitForRecoveryAsync(fixture.Model, runtime,
            () => recovery.Task, cancellation.Token, requiresManagedLocalAi: managedUse);
        Assert.False(waiting.IsCompleted);
        recovery.SetResult();
        if (managedUse)
        {
            await Task.Delay(150);
            Assert.False(waiting.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        else
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            var client = new GatewayAiSetupClient(fixture.Rpc, fixture.Model);
            Assert.Equal(fixture.Model, (await SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default)).ModelRef);
            fixture.Rpc.VerificationSucceeds = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default));
        }
        Assert.Equal(0, runtime.Calls);
        Assert.Equal(writes, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData("{", false)]
    [InlineData("", false)]
    [InlineData("{}", true)]
    public async Task DetectedSelectionWithInvalidBindingStillVerifiesWithoutManagedRecovery(string contents, bool unreadable)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var client = new GatewayAiSetupClient(fixture.Rpc, fixture.Model, SetupCompletionIntent.CustodianOnboarding);
        var proof = await SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default);
        Assert.False(proof.RequiresManagedLocalAi);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped));
        var writes = fixture.Rpc.Writes;
        File.WriteAllText(fixture.BindingPath, contents);
        using (unreadable ? new FileStream(fixture.BindingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
        {
            await fixture.Lifecycle.WaitForRuntimeAsync(proof, runtime, default);
            var verified = await SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default);
            SetupNativeVerification.RequireSame(proof, new(verified, fixture.Rpc.Route.SessionKey!));
            fixture.Rpc.VerificationSucceeds = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SetupNativeCompletionVerifier.VerifyModelAsync(client, fixture.Model, default));
            await Assert.ThrowsAnyAsync<Exception>(() => fixture.Lifecycle.WaitForRuntimeAsync(
                proof with { RequiresManagedLocalAi = true }, runtime, default));
        }
        Assert.Equal(contents, File.ReadAllText(fixture.BindingPath));
        Assert.Equal(writes, fixture.Rpc.Writes);
        Assert.Equal(0, runtime.Calls);
    }

    [Theory]
    [InlineData(LocalAiRuntimeState.Stopped, LocalAiOwnership.CompanionManaged, "pending")]
    [InlineData(LocalAiRuntimeState.Healthy, LocalAiOwnership.None, "pending")]
    [InlineData(LocalAiRuntimeState.Stopped, LocalAiOwnership.CompanionManaged, "stopped")]
    [InlineData(LocalAiRuntimeState.Healthy, LocalAiOwnership.None, "stopped")]
    [InlineData(LocalAiRuntimeState.Stopped, LocalAiOwnership.CompanionManaged, "endpoint")]
    [InlineData(LocalAiRuntimeState.Stopped, LocalAiOwnership.CompanionManaged, "identity")]
    public async Task DetectedSelectionWithUnconfirmedBindingDoesNotWaitForManagedRuntime(
        LocalAiRuntimeState state, LocalAiOwnership ownership, string bindingState)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var owner = fixture.Store.Load()! with { AutomaticRecoveryEnabled = true };
        fixture.Store.Save(bindingState switch
        {
            "pending" => owner with { Pending = true },
            "stopped" => owner with { AutomaticRecoveryEnabled = false },
            "endpoint" => owner with { EndpointBinding = "another" },
            _ => owner with { IdentityBinding = new string('B', 64) },
        });
        var binding = fixture.Store.Load();
        var writes = fixture.Rpc.Writes;
        fixture.Rpc.OfferDetectedModel = true;
        var client = new GatewayAiSetupClient(fixture.Rpc);
        await client.DetectAsync();
        client.SelectCandidate("existing-model", fixture.Model);
        await client.StartSelectedAsync();
        Assert.True((await client.VerifyAsync()).Ok);
        var proof = client.GetVerifiedCompletion();
        Assert.False(proof.RequiresManagedLocalAi);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, state) with { Ownership = ownership });
        if (bindingState is "pending" or "stopped") await fixture.Lifecycle.ResumeAsync(runtime);
        Assert.Equal(0, runtime.Calls);
        using var cancellation = new CancellationTokenSource();
        var waiting = fixture.Lifecycle.WaitForRuntimeAsync(proof, runtime, cancellation.Token);
        var completed = waiting.IsCompletedSuccessfully;
        cancellation.Cancel();
        try { await waiting; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Assert.True(completed, "Ordinary verified model selection must not join unconfirmed or stopped managed recovery.");
        var reverified = await SetupNativeCompletionVerifier.VerifyModelAsync(
            new GatewayAiSetupClient(fixture.Rpc, proof.ModelRef, proof.Intent), proof.ModelRef, default);
        SetupNativeVerification.RequireSame(proof, new(reverified, fixture.Rpc.Route.SessionKey!));
        Assert.False(reverified.RequiresManagedLocalAi);
        Assert.Equal(2, fixture.Rpc.Verifications);
        Assert.Equal(binding, fixture.Store.Load());
        Assert.Equal(writes, fixture.Rpc.Writes);
        Assert.Equal(0, runtime.Calls);
        fixture.Rpc.VerificationSucceeds = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupNativeCompletionVerifier.VerifyModelAsync(
                new GatewayAiSetupClient(fixture.Rpc, proof.ModelRef, proof.Intent), proof.ModelRef, default));
        fixture.Rpc.VerificationSucceeds = true;
        fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "different/model";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SetupNativeCompletionVerifier.VerifyModelAsync(
                new GatewayAiSetupClient(fixture.Rpc, proof.ModelRef, proof.Intent), proof.ModelRef, default));
        Assert.Throws<SetupNativeOwnershipException>(() => SetupNativeVerification.RequireRoute(
            proof, fixture.Rpc.Route with { GatewayId = "different" }));
        Assert.Throws<SetupNativeOwnershipException>(() => SetupNativeVerification.RequireRoute(
            proof, fixture.Rpc.Route with { IdentityBinding = new string('B', 64) }));
    }

    private static readonly GatewayRecord Record = new()
    {
        Id = "native-local-ai", IsLocal = true, Url = "ws://127.0.0.1:55060",
        NativePackageFamilyName = "OpenClawFoundation.OpenClawGateway_test",
        NativeRuntimeContract = NativeGatewayPackageClient.IsolatedContract,
    };

    [Fact]
    public async Task NativeUseReportsPublicationFromEndpointOwnerBeforeWriteCompletes()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<LocalAiSetupStage>();
        fixture.Rpc.MutationPause = () =>
        {
            Assert.Equal(LocalAiSetupStage.PublishingProvider, stages.Last());
            entered.SetResult();
            return release.Task;
        };
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped))
        {
            StartResult = LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy),
            OnStartWithProgressAsync = async progress =>
            {
                var result = await fixture.Lifecycle.CompleteStartAsync(fixture.Install, default, progress);
                Assert.True(result.Success);
                await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
            }
        };
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => null, () => runtime,
            _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install), (_, _) => Task.FromResult(true),
            _ => Task.FromResult(hardware), () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var intent = new LocalAiInstallAndUseIntent(new(Record.Id, "", new Uri(Record.Url).Port, null, null,
            true, GatewayDashboardBinding.Capture(Record)), fixture.Install.Manifest.ModelCatalogId, fixture.Install.Manifest.RequestedPort);
        var use = new LocalAiOnboardingUse(host);
        var starting = use.UseInstalledAsync(intent, default, new SynchronousProgress<LocalAiSetupStage>(stages.Add));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(starting.IsCompleted);
            Assert.Equal(LocalAiRuntimeState.Healthy, runtime.Snapshot.State);
            Assert.Equal(LocalAiSetupStage.PublishingProvider, stages.Last());
            Assert.Equal(0, fixture.Rpc.Writes);
        }
        finally { release.TrySetResult(); }
        await starting;
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(1, runtime.Calls);
        await use.DrainAsync();
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => use.UseInstalledAsync(intent, default));
    }

    [Fact]
    public async Task SetupRefreshRetrySettlesAUseWhosePublicationReplyWasLost()
    {
        // Setup's first Use lands its write but loses the reply, so the runtime keeps an unresolved
        // route. Refresh retries that start explicitly; it must settle the receipt without a rewrite.
        using var fixture = new Fixture();
        LocalAiOnboardingTests.FakeRuntime? runtime = null;
        runtime = new(LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped))
        {
            OnStartWithProgressAsync = async progress =>
            {
                await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
                var completed = await fixture.Lifecycle.CompleteStartAsync(fixture.Install, default, progress);
                runtime!.Snapshot = completed.Success
                    ? LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy)
                    : LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Failed) with
                    {
                        Ownership = LocalAiOwnership.CompanionManaged,
                    };
            }
        };
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => null, () => runtime,
            _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install), (_, _) => Task.FromResult(true),
            _ => Task.FromResult(hardware), () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var intent = new LocalAiInstallAndUseIntent(new(Record.Id, "", new Uri(Record.Url).Port, null, null,
            true, GatewayDashboardBinding.Capture(Record)), fixture.Install.Manifest.ModelCatalogId, fixture.Install.Manifest.RequestedPort);
        var use = new LocalAiOnboardingUse(host);
        fixture.Rpc.LoseReply = true;

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => use.UseInstalledAsync(intent, default));

        Assert.NotNull(use.Expected);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
        fixture.Rpc.LoseReply = false;

        await ((INativeSetupLocalAiHost)host).RetryIncompleteNativeStartAsync(default, null);

        Assert.Equal(LocalAiRuntimeState.Healthy, runtime.Snapshot.State);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Equal(2, runtime.Calls);
    }

    [Fact]
    public async Task SetupRefreshRetryIsDrainedByTheUseOwnerBeforeSetupReleasesTheGateway()
    {
        // Closing setup drains the Use owner before releasing the Gateway connection. The Refresh
        // retry starts the runtime and can publish, so the owner must track it like the Use.
        using var fixture = new Fixture();
        var retryAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        LocalAiOnboardingTests.FakeRuntime? runtime = null;
        runtime = new(LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped))
        {
            OnStartWithProgressAsync = async progress =>
            {
                if (++starts == 2)
                {
                    retryAdmitted.SetResult();
                    await releaseRetry.Task;
                }
                await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
                var completed = await fixture.Lifecycle.CompleteStartAsync(fixture.Install, default, progress);
                runtime!.Snapshot = completed.Success
                    ? LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy)
                    : LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Failed) with
                    {
                        Ownership = LocalAiOwnership.CompanionManaged,
                        GatewayRouteRequiresResolution = true,
                    };
            }
        };
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => null, () => runtime,
            _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install), (_, _) => Task.FromResult(true),
            _ => Task.FromResult(hardware), () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var intent = new LocalAiInstallAndUseIntent(new(Record.Id, "", new Uri(Record.Url).Port, null, null,
            true, GatewayDashboardBinding.Capture(Record)), fixture.Install.Manifest.ModelCatalogId, fixture.Install.Manifest.RequestedPort);
        var use = new LocalAiOnboardingUse(host);
        fixture.Rpc.LoseReply = true;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => use.UseInstalledAsync(intent, default));
        fixture.Rpc.LoseReply = false;
        Assert.True(runtime.Snapshot.GatewayRouteRequiresResolution);

        var retry = use.RetryIncompleteNativeStartAsync(default);
        await retryAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var drain = use.DrainAsync();

        Assert.False(drain.IsCompleted);
        releaseRetry.SetResult();
        await retry.WaitAsync(TimeSpan.FromSeconds(20));
        await drain.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(LocalAiRuntimeState.Healthy, runtime.Snapshot.State);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task EndpointRecoveryReportsVerificationBeforeProbeWithoutAnotherPublication()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        await recovered.PrepareAsync(fixture.Install, default);
        var stages = new List<LocalAiRuntimeStartStage>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.VerifyResponse = ct =>
        {
            Assert.Equal(LocalAiRuntimeStartStage.VerifyingEndpoint, stages.Last());
            entered.SetResult();
            return response.Task.WaitAsync(ct);
        };
        var completing = recovered.CompleteStartAsync(fixture.Install, default,
            new SynchronousProgress<LocalAiRuntimeStartStage>(stages.Add));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(completing.IsCompleted);
            Assert.Equal(1, fixture.Rpc.Writes);
            Assert.True(fixture.Store.Load()!.Pending);
        }
        finally
        {
            response.TrySetResult(JsonSerializer.SerializeToElement(new { ok = true, modelRef = fixture.Model, latencyMs = 1 }));
        }
        Assert.True((await completing).Success);
        Assert.DoesNotContain(LocalAiRuntimeStartStage.PublishingProvider, stages);
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.False(fixture.Store.Load()!.Pending);
    }

    [Fact]
    public async Task EndpointRecoveryMigratesExactLegacyProviderOnceAfterVerification()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.LoseReply = false;
        // The unconfirmed route is the exact shape an earlier release published.
        var provider = fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.AsObject();
        RemoveEffortMetadata(provider);
        fixture.Rpc.Revision++;
        string credential = fixture.Lifecycle.GetApiKey()!;
        Assert.False(LocalAiGatewayProviderDefinition.MatchesProviderJson(provider.ToJsonString(), fixture.Install, credential));
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        await recovered.PrepareAsync(fixture.Install, default);
        var stages = new List<LocalAiRuntimeStartStage>();

        var result = await recovered.CompleteStartAsync(fixture.Install, default,
            new SynchronousProgress<LocalAiRuntimeStartStage>(stages.Add));

        Assert.True(result.Success, result.Detail);
        Assert.Equal(1, fixture.Rpc.Verifications);
        int verifying = stages.IndexOf(LocalAiRuntimeStartStage.VerifyingEndpoint);
        Assert.InRange(verifying, 0, stages.IndexOf(LocalAiRuntimeStartStage.PublishingProvider) - 1);
        Assert.Equal(2, fixture.Rpc.Writes);
        Assert.False(fixture.Store.Load()!.Pending);
        var migrated = fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!;
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(migrated.ToJsonString(), fixture.Install, credential));
        Assert.Equal(credential, migrated["apiKey"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("gateway")]
    [InlineData("endpoint")]
    [InlineData("model")]
    [InlineData("port")]
    [InlineData("files")]
    [InlineData("lost-reply")]
    public async Task InstallAndUse_ObservesOnceAndNeverReplaysOrSubstitutesTheReviewedSelection(string change)
    {
        using var fixture = new Fixture();
        var inspections = 0;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped))
        {
            StartResult = LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy),
            OnStartWithProgressAsync = async progress =>
            {
                var published = await fixture.Lifecycle.CompleteStartAsync(fixture.Install, default, progress);
                if (!published.Success) throw new InvalidOperationException(published.Detail);
                await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
            },
        };
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(
            () => throw new InvalidOperationException("Native continuation must not resolve WSL."),
            () => null, () => runtime, _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install),
            (_, _) => { inspections++; return Task.FromResult(change != "files"); },
            _ => Task.FromResult(hardware),
            () => throw new InvalidOperationException("Native continuation must not publish through WSL."),
            nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var target = new SetupLocalAiTarget(Record.Id, "", new Uri(Record.Url).Port, null, null,
            true, GatewayDashboardBinding.Capture(Record));
        target = change switch
        {
            "gateway" => target with { GatewayId = "different" },
            "endpoint" => target with { EndpointBinding = "different" },
            _ => target
        };
        var intent = new LocalAiInstallAndUseIntent(target,
            change == "model" ? "different" : fixture.Install.Manifest.ModelCatalogId,
            change == "port" ? 12345 : fixture.Install.Manifest.RequestedPort);
        var use = new LocalAiOnboardingUse(host);
        var stages = new List<LocalAiSetupStage>();
        fixture.Rpc.LoseReply = change == "lost-reply";
        if (change == "none")
        {
            await use.UseInstalledAsync(intent, default, new SynchronousProgress<LocalAiSetupStage>(stages.Add));
            Assert.Equal(intent.Expected, use.Expected);
            Assert.Equal([LocalAiSetupStage.CheckingHardware, LocalAiSetupStage.CheckingFiles,
                LocalAiSetupStage.PreparingGateway, LocalAiSetupStage.StartingRuntime,
                LocalAiSetupStage.CheckingConfiguration, LocalAiSetupStage.PublishingProvider], stages);
        }
        else if (change == "lost-reply")
        {
            await Assert.ThrowsAnyAsync<Exception>(() => use.UseInstalledAsync(intent, default));
            Assert.Equal(intent.Expected, use.Expected);
            Assert.True(fixture.Store.Load()!.Pending);
        }
        else
        {
            await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => use.UseInstalledAsync(intent, default));
            Assert.Null(use.Expected);
        }
        Assert.Equal(1, inspections);
        Assert.Equal(change is "none" or "lost-reply" ? 1 : 0, runtime.Calls);
        Assert.Equal(change is "none" or "lost-reply" ? 1 : 0, fixture.Rpc.Writes);
        Assert.True(intent.IsConsumed);
        await use.DrainAsync();
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => use.UseInstalledAsync(intent, default));
        Assert.Equal(1, inspections);
    }

    [Fact]
    public async Task InstallAndUse_CancellationBeforeAdmissionDoesNotConsumeConsentOrStartAnything()
    {
        using var fixture = new Fixture();
        var host = new SetupLocalAiHost(
            () => throw new InvalidOperationException(), () => null, () => null,
            _ => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            nativeLifecycle: fixture.Lifecycle);
        var intent = new LocalAiInstallAndUseIntent(
            new(Record.Id, "", 55060, null, null, true, GatewayDashboardBinding.Capture(Record)),
            fixture.Install.Manifest.ModelCatalogId, 0);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var use = new LocalAiOnboardingUse(host);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => use.UseInstalledAsync(intent, cancellation.Token));
        Assert.False(intent.IsConsumed);
        Assert.Null(use.Expected);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task StagedObservationAndReviewNeedNoRegistryPublicationWslOrCredential()
    {
        using var fixture = new Fixture();
        var authorizations = 0;
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(
            () => throw new InvalidOperationException("Native observation must not resolve WSL."),
            () => null, () => null, _ => Task.FromResult<LocalAiResolvedInstall?>(null),
            (_, _) => throw new InvalidOperationException("There is no install to inspect."),
            _ => Task.FromResult(hardware),
            () => throw new InvalidOperationException("Observation must not publish."),
            nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => { authorizations++; return Task.CompletedTask; });
        var observed = await host.ObserveAsync(default);
        Assert.Equal(LocalAiOnboardingState.SetUp, observed.State);
        Assert.True(observed.Target!.IsNative);
        Assert.Equal(Record.Id, observed.Target.GatewayId);
        host.ReleaseNative(fixture.Rpc);
        Assert.Equal(observed.Target, await host.RevalidateReviewAsync(observed, default));
        Assert.Equal(2, authorizations);
        Assert.False(fixture.Store.Exists);
        Assert.Null(fixture.Lifecycle.GetApiKey());
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task ExplicitSelectionPublishesAuthenticatedProviderAndRestoresOnlyOwnedFields()
    {
        using var fixture = new Fixture();
        var original = fixture.Rpc.Config.DeepClone();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.Equal(fixture.Lifecycle.GetApiKey(),
            fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"]!.GetValue<string>());
        Assert.Equal(fixture.Model, fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
        Assert.NotNull(fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.True(JsonNode.DeepEquals(original, fixture.Rpc.Config));
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal("cloud/model", fixture.Store.Load()!.PreviousPrimary);
    }

    [Fact]
    public async Task RestartRetainsExactGatewayAndFallbackWithoutRequiringPreviousPageAuthority()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var resumed = fixture.CreateLifecycle();
        fixture.Rpc.Route = fixture.Rpc.Route with { AuthorityId = "new-page-lifetime" };
        resumed.Register(Record, fixture.Rpc);
        Assert.True((await resumed.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal("cloud/model", fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
        Assert.True((await resumed.PublishAsync(fixture.Install)).Success);
    }

    [Fact]
    public async Task EndpointCycleWithdrawsOldPortBeforePublishingReplacement()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        Assert.Null(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.Equal(fixture.Model, fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
        var replacement = fixture.Install with { Endpoint = new Uri("http://127.0.0.1:18809/v1") };
        Assert.True((await fixture.Lifecycle.PublishAsync(replacement)).Success);
        Assert.Equal(replacement.Endpoint.AbsoluteUri,
            fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["baseUrl"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WithdrawalPreservesUnrelatedEditAndRequiresProofOfRedactedCredential(bool redacted, bool verified)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["userPreference"] = "external-edit";
        if (redacted) fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"] =
            LocalAiGatewayProviderDefinition.CliRedactedApiKey;
        fixture.Rpc.VerificationSucceeds = verified;
        fixture.Rpc.Revision++;
        var writes = fixture.Rpc.Writes;
        Assert.Equal(!redacted || verified, (await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal(writes + (!redacted || verified ? 1 : 0), fixture.Rpc.Writes);
        Assert.Equal("external-edit", fixture.Rpc.Config["userPreference"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExplicitInferenceReconcilesUnrelatedChangesAndPreservesThem()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["capabilities"] = new JsonObject { ["native"] = true };
        fixture.Rpc.Revision++;
        await fixture.Lifecycle.ReconcileVerifiedAsync(Record, fixture.Rpc, fixture.Install, default);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.True(fixture.Rpc.Config["capabilities"]!["native"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrRacingInferenceNeverAdoptsNewRevision(bool race)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var ownedHash = fixture.Store.Load()!.ConfigHash;
        fixture.Rpc.Revision++;
        fixture.Rpc.VerificationSucceeds = race;
        fixture.Rpc.ChangeDuringVerification = race;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Lifecycle.ReconcileVerifiedAsync(Record, fixture.Rpc, fixture.Install, default));
        Assert.Equal(ownedHash, fixture.Store.Load()!.ConfigHash);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task LostMutationReplyLeavesDurablePendingStateAndNeverReplays()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.NotNull(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        var resumed = fixture.CreateLifecycle();
        resumed.Register(Record, fixture.Rpc);
        var blocked = await resumed.QuiesceAsync(fixture.Install);
        Assert.False(blocked.Success);
        Assert.Contains(Record.Id, blocked.Detail);
        Assert.Contains("cloud/model", blocked.Detail);
        Assert.Contains(fixture.Install.Endpoint!.ToString(), blocked.Detail);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task RejectedAdmissionDoesNotLeaveAnUnsentMutationPending()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.RejectMutationBeforeDispatch = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task LostPublicationAfterCrashRestoresOnlySameEndpointAndVerifiesWithoutReplayingWrite()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        await recovered.PrepareAsync(fixture.Install, default);
        Assert.Equal(fixture.Install.Endpoint!.Port, recovered.GetRecoveryPort(fixture.Install));
        Assert.True((await recovered.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.True((await recovered.PublishAsync(fixture.Install)).Success);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Null(recovered.GetRecoveryPort(fixture.Install));
    }

    [Fact]
    public async Task FailedInferenceDoesNotAdoptRecoveredPublication()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        await recovered.PrepareAsync(fixture.Install, default);
        fixture.Rpc.VerificationSucceeds = false;
        Assert.False((await recovered.PublishAsync(fixture.Install)).Success);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData("landed", true, false, 1, 1)]
    [InlineData("pre-write", true, false, 0, 2)]
    [InlineData("other-provider", false, true, 0, 1)]
    [InlineData("other-primary", false, true, 0, 1)]
    [InlineData("missing-allowlist", false, true, 0, 1)]
    [InlineData("unverified", false, true, 1, 1)]
    [InlineData("offline", false, true, 0, 1)]
    [InlineData("confirmed-drift", false, false, 0, 1)]
    [InlineData("effort-edited", false, true, 0, 1)]
    [InlineData("older-receipt", false, true, 0, 1)]
    public async Task PublicationReentryReconcilesUnconfirmedWriteFromGatewayReadback(
        string observed, bool success, bool pending, int verifications, int writes)
    {
        // The Gateway applied the publication but its acknowledgement arrived after the wait ended.
        // "confirmed-drift" is an acknowledged route edited elsewhere: readback alone never adopts it.
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = observed != "confirmed-drift";
        Assert.Equal(observed == "confirmed-drift", (await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.LoseReply = false;
        Assert.Equal(observed != "confirmed-drift", fixture.Store.Load()!.Pending);
        if (observed != "confirmed-drift") Assert.False(fixture.Store.Load()!.PendingLegacyProvider);
        var defaults = fixture.Rpc.Config["agents"]!["defaults"]!;
        switch (observed)
        {
            case "effort-edited":
                // An operator removed effort metadata after the write: the result is a valid
                // pre-effort provider, but not the one this receipt sent.
                RemoveEffortMetadata(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.AsObject());
                fixture.Rpc.Revision++;
                break;
            case "older-receipt":
                fixture.Store.Save(fixture.Store.Load()! with { PendingLegacyProvider = null });
                break;
            case "missing-allowlist":
                defaults["models"]!.AsObject().Remove(fixture.Model);
                fixture.Rpc.Revision++;
                break;
            case "unverified":
                fixture.Rpc.VerificationSucceeds = false;
                break;
            case "confirmed-drift":
                fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"] =
                    LocalAiGatewayProviderDefinition.CliRedactedApiKey;
                fixture.Rpc.Revision++;
                break;
            case "pre-write":
                fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
                defaults["model"]!["primary"] = "cloud/model";
                defaults["models"]!.AsObject().Remove(fixture.Model);
                fixture.Rpc.Revision++;
                break;
            case "other-provider":
                fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["baseUrl"] = "http://127.0.0.1:9999/v1";
                fixture.Rpc.Revision++;
                break;
            case "other-primary":
                defaults["model"]!["primary"] = "other/model";
                fixture.Rpc.Revision++;
                break;
            case "offline":
                fixture.Rpc.IsConnected = false;
                break;
        }

        // Re-entry without an explicit endpoint-recovery token, as a runtime refresh republishes.
        var result = await fixture.Lifecycle.PublishAsync(fixture.Install);

        // Only a landed write is adopted, after real inference; a pre-write state is published once more.
        Assert.Equal(success, result.Success);
        Assert.Equal(pending, fixture.Store.Load()!.Pending);
        Assert.Equal(verifications, fixture.Rpc.Verifications);
        Assert.Equal(writes, fixture.Rpc.Writes);
        if (success) Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostLegacyPublicationSettlesWithItsOneWriteWhateverTheSchemaNow(bool stillLegacy)
    {
        // An older Gateway got the pre-effort provider and the reply was lost. After a restart,
        // and even after the Gateway gained effort support, Refresh settles that verified
        // revision without writing again.
        using var fixture = new Fixture();
        fixture.Rpc.LegacySchema = true;
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True(fixture.Store.Load()!.PendingLegacyProvider);
        string revision = fixture.Rpc.Revision.ToString();
        fixture.Rpc.LoseReply = false;
        fixture.Rpc.LegacySchema = stillLegacy;
        var restarted = fixture.CreateLifecycle();
        restarted.Register(Record, fixture.Rpc);

        var result = await restarted.PublishAsync(fixture.Install);

        Assert.True(result.Success, result.Detail);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(revision, fixture.Store.Load()!.ConfigHash);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task PendingWithdrawalIsNeverSettledAsAPublication()
    {
        // A withdrawal that was dispatched but never applied leaves the route in place. Even for a
        // model whose two provider shapes are identical, Refresh must not read that as a landed publish.
        using var fixture = new Fixture
        {
            Install = LocalAiOnboardingTests.Install(OpenClaw.Shared.Inference.Catalog.LocalModelCatalog.Bonsai2ModelId),
        };
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true, PendingLegacyProvider = null });
        fixture.Rpc.Config["agents"]!["defaults"]!["models"]!["cloud/model"]!["alias"] = "edited";
        fixture.Rpc.Revision++;
        int verifications = fixture.Rpc.Verifications, writes = fixture.Rpc.Writes;

        var result = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.False(result.Success);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(verifications, fixture.Rpc.Verifications);
        Assert.Equal(writes, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task RestartResumesALostPublicationOnItsPortAndSettlesItWithoutAWrite()
    {
        // A publication landed but its reply was lost; the app then quit, which stopped llama-server.
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);

        await restart.Lifecycle.ResumeAsync(restart.Runtime);

        // The Gateway provider still points at the old listener: it comes back there, and inference
        // through the Gateway settles the receipt. Only the original, lost write was ever sent.
        Assert.Equal(LocalAiRuntimeState.Healthy, restart.Runtime.Snapshot.State);
        Assert.Equal([fixture.Install.Endpoint!.Port], restart.StartedPorts);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Null(restart.Lifecycle.GetRecoveryPort(fixture.Install));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRecoveryNeverRepublishesARouteWithdrawnAfterAdmission(bool listenerStarting)
    {
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);
        var lifecycle = restart.Lifecycle;
        var pending = fixture.Store.Load()!;
        fixture.Rpc.MutationTokens.Clear();

        using (var admission = await lifecycle.PrepareResumeAsync(fixture.Install, default))
        {
            Assert.NotNull(admission);
            if (listenerStarting)
                Assert.True((await lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);

            fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "cloud/model";
            fixture.Rpc.Revision++;
            var withdrawn = fixture.Rpc.Config.DeepClone();

            var result = listenerStarting
                ? await lifecycle.PublishAsync(fixture.Install)
                : await lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle);
            Assert.Empty(fixture.Rpc.MutationTokens);
            Assert.False(result.Success);
            // A failed start also asks for teardown before the admission is disposed.
            await lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.Teardown);
            Assert.Empty(fixture.Rpc.MutationTokens);
            Assert.Equal(0, fixture.Rpc.Verifications);
            Assert.True(JsonNode.DeepEquals(withdrawn, fixture.Rpc.Config));
            Assert.Equal(pending, fixture.Store.Load());
        }
        Assert.Null(lifecycle.GetRecoveryPort(fixture.Install));
        // Refresh may revisit publication on the retained listener after the admission has ended.
        Assert.False((await lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.Empty(fixture.Rpc.MutationTokens);
        Assert.Equal(pending, fixture.Store.Load());

        if (listenerStarting)
        {
            await lifecycle.PrepareAsync(fixture.Install, default);
            Assert.True((await lifecycle.PublishAsync(fixture.Install)).Success);
            Assert.Equal(fixture.Model, fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
        }
        else
        {
            await lifecycle.SetAutomaticRecoveryEnabledAsync(false);
            Assert.True((await lifecycle.QuiesceAsync(fixture.Install)).Success);
            Assert.Null(fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]);
        }
        Assert.Single(fixture.Rpc.MutationTokens);
        Assert.False(fixture.Store.Load()!.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticRecoveryRequiresAStableVerificationAfterOverlappingUsePreparation(bool changeDuringVerification)
    {
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);
        var lifecycle = restart.Lifecycle;
        fixture.Rpc.MutationTokens.Clear();
        using var admission = await lifecycle.PrepareResumeAsync(fixture.Install, default);
        Assert.NotNull(admission);

        // Setup preflights Use before it queues explicit Start behind the runtime operation gate.
        await lifecycle.PrepareAsync(fixture.Install, default);
        lifecycle.EndEndpointRecovery();
        Assert.Equal(fixture.Install.Endpoint!.Port, lifecycle.GetRecoveryPort(fixture.Install));
        fixture.Rpc.Config["policy"] = "keep";
        fixture.Rpc.Revision++;
        Assert.True((await lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        var pending = fixture.Store.Load();
        fixture.Rpc.ChangeDuringVerification = changeDuringVerification;
        Assert.Equal(!changeDuringVerification, (await lifecycle.PublishAsync(fixture.Install)).Success);

        Assert.Empty(fixture.Rpc.MutationTokens);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Equal("keep", fixture.Rpc.Config["policy"]!.GetValue<string>());
        if (changeDuringVerification)
            Assert.Equal(pending, fixture.Store.Load());
        else
        {
            Assert.False(fixture.Store.Load()!.Pending);
            Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
        }
    }

    [Theory]
    [InlineData("pending-withdrawal")]
    [InlineData("other-port")]
    [InlineData("other-key")]
    [InlineData("other-shape")]
    [InlineData("other-primary")]
    [InlineData("edited-allowlist")]
    [InlineData("other-gateway")]
    [InlineData("unchanged-revision")]
    [InlineData("withdrawn-by-user")]
    public async Task RestartLeavesAnUnprovenPendingRouteWaitingAndStartsNothing(string observed)
    {
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);
        var provider = fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.AsObject();
        var defaults = fixture.Rpc.Config["agents"]!["defaults"]!;
        var binding = fixture.Store.Load()!;
        switch (observed)
        {
            case "pending-withdrawal": fixture.Store.Save(binding with { PendingLegacyProvider = null }); break;
            case "other-port": provider["baseUrl"] = "http://127.0.0.1:9999/v1"; break;
            case "other-key": provider["apiKey"] = "another-key"; break;
            case "other-shape": RemoveEffortMetadata(provider); break;
            case "other-primary": defaults["model"]!["primary"] = "other/model"; break;
            case "edited-allowlist": defaults["models"]![fixture.Model] = new JsonObject { ["alias"] = "mine" }; break;
            case "other-gateway":
                fixture.Registry.AddOrUpdate(Record with { Id = "other-gateway" });
                fixture.Registry.SetActive("other-gateway");
                break;
            case "unchanged-revision": fixture.Store.Save(binding with { ConfigHash = fixture.Rpc.Revision.ToString() }); break;
            case "withdrawn-by-user":
                fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
                defaults["model"]!["primary"] = "cloud/model";
                break;
        }
        if (observed is not ("pending-withdrawal" or "other-gateway" or "unchanged-revision")) fixture.Rpc.Revision++;
        string config = fixture.Rpc.Config.ToJsonString();

        await restart.Lifecycle.ResumeAsync(restart.Runtime);

        // Nothing is quiesced or published, so a manual cleanup is never undone and nothing fails loudly.
        Assert.Empty(restart.StartedPorts);
        Assert.NotEqual(LocalAiRuntimeState.Failed, restart.Runtime.Snapshot.State);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(config, fixture.Rpc.Config.ToJsonString());
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
        Assert.Null(restart.Lifecycle.GetRecoveryPort(fixture.Install));
    }

    [Fact]
    public async Task RestartRecoveryThatFailsVerificationStaysPendingAndIsReadmittedFromReadback()
    {
        // A redacted key matches any listener key, so only inference through the Gateway can settle.
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);
        fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"] = LocalAiGatewayProviderDefinition.CliRedactedApiKey;
        fixture.Rpc.Revision++;
        fixture.Rpc.VerificationSucceeds = false;

        await restart.Lifecycle.ResumeAsync(restart.Runtime);

        Assert.Equal(LocalAiRuntimeState.Failed, restart.Runtime.Snapshot.State);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Null(restart.Lifecycle.GetRecoveryPort(fixture.Install));

        // The next reconnect derives admission again from the Gateway, not from the failed attempt.
        fixture.Rpc.VerificationSucceeds = true;
        await restart.Lifecycle.ResumeAsync(restart.Runtime);

        Assert.Equal(LocalAiRuntimeState.Healthy, restart.Runtime.Snapshot.State);
        Assert.Equal([fixture.Install.Endpoint!.Port, fixture.Install.Endpoint!.Port], restart.StartedPorts);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task ShutdownCancelsTheWaitOfAnInFlightPublication()
    {
        // App exit must not sit through the longer hot-reload wait of a publication in flight.
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.MutationPause = () =>
        {
            fixture.Rpc.MutationPause = null;
            dispatched.SetResult();
            return release.Task;
        };
        var publishing = fixture.Lifecycle.PublishAsync(fixture.Install);
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(fixture.Rpc.MutationTokens[^1].IsCancellationRequested);

        await fixture.Lifecycle.DrainRecoveryAsync();

        Assert.True(fixture.Rpc.MutationTokens[^1].IsCancellationRequested);
        release.SetResult();
        try { await publishing.WaitAsync(TimeSpan.FromSeconds(20)); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task ShutdownCancelsAnAdmittedResumeWaitingForModelReadiness()
    {
        // App exit must not wait up to the startup timeout for a resumed model to become ready.
        using var fixture = new Fixture();
        var restart = await RestartAfterLostPublicationAsync(fixture);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelled = false;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped))
        {
            OnResumeAsync = async ct =>
            {
                waiting.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { cancelled = ct.IsCancellationRequested; }
            },
        };
        var resuming = restart.Lifecycle.ResumeAsync(runtime);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await restart.Lifecycle.DrainRecoveryAsync().WaitAsync(TimeSpan.FromSeconds(20));

        await resuming.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(cancelled);
        Assert.True(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task CancellationWaitsForAnAdmittedReceiptWriteBeforeApplyReturns()
    {
        // The pending receipt is written just before dispatch, under the receipt lease. A
        // cancellation that races it must not let Apply (and the lease) end mid-write.
        using var fixture = new Fixture();
        var configuration = new LocalAiGatewayRpcConfigurationTransport(
            NativeLocalAiGatewayTarget.Capture(Record, fixture.Rpc.Route), fixture.Rpc);
        var snapshot = await configuration.CaptureAsync(default);
        using var cancellation = new CancellationTokenSource();
        using var finish = new ManualResetEventSlim();
        var admit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.Admission = admit.Task;
        configuration.BeforeMutationDispatch = () =>
        {
            writing.SetResult();
            if (!finish.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Receipt write was not released.");
        };
        var patch = JsonSerializer.SerializeToElement(new { models = new { providers = new { llamacpp = new { } } } });
        var applying = configuration.ApplyAsync(snapshot, patch, cancellation.Token);
        admit.SetResult();
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var cancelling = cancellation.CancelAsync();
        bool returnedMidWrite;
        // test-timing-exception: negative probe; Apply must not return while the receipt write is held
        try { returnedMidWrite = await Task.WhenAny(applying, Task.Delay(TimeSpan.FromSeconds(1))) == applying; }
        finally { finish.Set(); }
        await cancelling;
        try { await applying; } catch (OperationCanceledException) { }
        Assert.False(returnedMidWrite);
    }

    [Fact]
    public async Task GuardedPublicationAndEndpointCycleWaitForGatewayHotReloadButTeardownStaysShort()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        // A Gateway busy reloading can reply after more than 15 s, both to a publication and to the
        // withdrawal a start sends first. Shutdown teardown must not wait that long on a silent Gateway.
        Assert.Equal([60_000, 60_000, 60_000, 15_000], fixture.Rpc.MutationTimeouts);
    }

    [Theory]
    [InlineData("publish-policy", true, 1)]
    [InlineData("publish-route-edited", false, 1)]
    [InlineData("publish-provider-edited", false, 1)]
    [InlineData("publish-entry-edited", false, 1)]
    [InlineData("publish-allowlist-edited", false, 1)]
    [InlineData("publish-twice", false, 2)]
    [InlineData("teardown-policy", true, 1)]
    public async Task StaleRejectionAfterAConcurrentWriteIsRetriedOnceWhenTheRouteIsUntouched(
        string scenario, bool success, int rejections)
    {
        // After a restart the file-access policy sync and the Local AI write race. The Gateway applies
        // the first and refuses the second as stale, so nothing of ours was written.
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        if (scenario.StartsWith("teardown", StringComparison.Ordinal))
            Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        string before = fixture.Rpc.Revision.ToString();
        fixture.Rpc.ConcurrentWrites = scenario == "publish-twice" ? 2 : 1;
        fixture.Rpc.ConcurrentWrite = scenario switch
        {
            "publish-route-edited" => config => config["agents"]!["defaults"]!["model"]!["primary"] = "other/model",
            "publish-entry-edited" => config => config["agents"]!["defaults"]!["models"]![fixture.Model] =
                new JsonObject { ["alias"] = "operator" },
            "publish-allowlist-edited" => config => config["agents"]!["defaults"]!.AsObject().Remove("models"),
            "publish-provider-edited" => config => config["models"]!["providers"]!["llamacpp"] =
                new JsonObject { ["baseUrl"] = "http://127.0.0.1:9999/v1" },
            _ => config => config["gateway"] = new JsonObject { ["nodes"] = new JsonObject { ["fileAccess"] = "policy" } },
        };

        var result = scenario.StartsWith("teardown", StringComparison.Ordinal)
            ? await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.Teardown)
            : await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.Equal(success, result.Success);
        Assert.Equal(rejections, fixture.Rpc.Rejections);
        if (scenario == "teardown-policy")
            Assert.Null(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        var binding = fixture.Store.Load()!;
        // A refused write never leaves the receipt unconfirmed.
        Assert.False(binding.Pending);
        if (success) Assert.Equal(fixture.Rpc.Revision.ToString(), binding.ConfigHash);
        if (scenario.EndsWith("-edited", StringComparison.Ordinal)) Assert.Equal(before, binding.ConfigHash);
        if (success) Assert.Equal("policy", fixture.Rpc.Config["gateway"]!["nodes"]!["fileAccess"]!.GetValue<string>());
    }

    [Fact]
    public async Task StaleRetryRefusesAnAllowlistCreatedAfterBind()
    {
        // The receipt recorded no allowlist at bind. A retried publish would add the model to the new
        // allowlist without owning it, so teardown would leave it behind. Refuse the retry instead.
        using var fixture = new Fixture();
        fixture.Rpc.Config["agents"]!["defaults"]!.AsObject().Remove("models");
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.False(fixture.Store.Load()!.AddedAllowlistEntry);
        string before = fixture.Rpc.Revision.ToString();
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = config =>
            config["agents"]!["defaults"]!["models"] = new JsonObject { ["cloud/model"] = new JsonObject() };

        var result = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.False(result.Success);
        Assert.Equal(1, fixture.Rpc.Rejections);
        Assert.Null(fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]);
        Assert.Null(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        var binding = fixture.Store.Load()!;
        Assert.False(binding.Pending);
        Assert.False(binding.AddedAllowlistEntry);
        Assert.Equal(before, binding.ConfigHash);
    }

    [Fact]
    public async Task StaleRetryRefusesAnAllowlistCreatedAfterRejectionReadback()
    {
        using var fixture = new Fixture();
        var defaults = fixture.Rpc.Config["agents"]!["defaults"]!.AsObject();
        defaults.Remove("models");
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var original = fixture.Store.Load()!;
        string? checkedRevision = null;
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = config =>
        {
            config["gateway"] = new JsonObject { ["policy"] = "keep" };
            fixture.Rpc.ReadConfig = _ =>
            {
                // The rejection readback sees only the policy edit. The next read sees a new allowlist.
                checkedRevision = fixture.Rpc.Revision.ToString();
                var snapshot = JsonSerializer.SerializeToElement(new { hash = checkedRevision, config, valid = true });
                fixture.Rpc.ReadConfig = null;
                defaults["models"] = new JsonObject { ["cloud/model"] = new JsonObject() };
                fixture.Rpc.Revision++;
                return Task.FromResult(snapshot);
            };
        };

        var result = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.Equal(1, fixture.Rpc.Rejections);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.False(result.Success);
        Assert.Equal("keep", fixture.Rpc.Config["gateway"]!["policy"]!.GetValue<string>());
        Assert.NotNull(defaults["models"]!["cloud/model"]);
        Assert.Null(defaults["models"]![fixture.Model]);
        Assert.Null(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.NotNull(checkedRevision);
        Assert.Equal(original with { ConfigHash = checkedRevision }, fixture.Store.Load());
    }

    private static void ReadMasked(Fixture fixture) => fixture.Rpc.ReadConfig = _ =>
    {
        // The Gateway reads its provider key back masked, as a real Gateway does.
        var copy = fixture.Rpc.Config.DeepClone().AsObject();
        if (copy["models"]?["providers"]?["llamacpp"] is JsonObject provider && provider.ContainsKey("apiKey"))
            provider["apiKey"] = LocalAiGatewayProviderDefinition.CliRedactedApiKey;
        return Task.FromResult(JsonSerializer.SerializeToElement(new
        { hash = fixture.Rpc.Revision.ToString(), config = copy, valid = true }));
    };

    [Theory]
    [InlineData("first-publish", "unrelated", null)]
    [InlineData("upgrade", "unrelated", null)]
    [InlineData("upgrade", "key-only", LocalAiQuiesceReason.Teardown)]
    [InlineData("upgrade", "key-during-proof", LocalAiQuiesceReason.Teardown)]
    [InlineData("published", "key-only", LocalAiQuiesceReason.Teardown)]
    [InlineData("published", "key-only", LocalAiQuiesceReason.EndpointCycle)]
    [InlineData("republish", "key-only", LocalAiQuiesceReason.EndpointCycle)]
    public async Task StaleRetryBehindAMaskedKeyKeepsAKeyEdit(
        string start, string change, LocalAiQuiesceReason? later)
    {
        // config.get masks the provider key, so a key-only edit by another writer reads as unchanged.
        // The listener accepts only the key it is actually sent; this installation's key proves ownership.
        using var fixture = new Fixture();
        if (start == "upgrade")
        {
            await SeedLegacyPublishedProviderAsync(fixture);
            await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        }
        else await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        if (start is "published" or "republish") Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        int writes = fixture.Rpc.Writes;
        string credential = fixture.Lifecycle.GetApiKey()!;
        ReadMasked(fixture);
        string? Key() => fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]?["apiKey"]?.GetValue<string>();
        fixture.Rpc.VerifyResponse = _ =>
        {
            bool ok = Key() == credential;
            if (change == "key-during-proof" && fixture.Rpc.Rejections == 1)
            {
                // The key is replaced right after the listener proved it.
                fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"] = "placeholder-other-key";
                fixture.Rpc.Revision++;
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            { ok, modelRef = fixture.Model, latencyMs = 1, status = "unavailable", error = "Simulated listener rejection." }));
        };
        string before = fixture.Rpc.Revision.ToString();
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = change == "key-only"
            ? config => config["models"]!["providers"]!["llamacpp"]!["apiKey"] = "placeholder-other-key"
            : config => config["gateway"] = new JsonObject { ["nodes"] = new JsonObject { ["fileAccess"] = "policy" } };

        if (start is "published" or "republish")
        {
            // The race hits the withdrawal itself. Start/resume withdraws for republication; a refresh
            // conflict withdraws with a plain endpoint cycle and never republishes.
            var withdrawn = start == "republish"
                ? await fixture.Lifecycle.QuiesceForRepublishAsync(fixture.Install, default)
                : await fixture.Lifecycle.QuiesceAsync(fixture.Install, later!.Value);

            Assert.Equal(1, fixture.Rpc.Rejections);
            Assert.False(fixture.Store.Load()!.Pending);
            if (start == "republish")
            {
                Assert.True(withdrawn.Success, withdrawn.Detail);
                Assert.Equal(fixture.Install.Endpoint, withdrawn.RestoreEndpoint);
                Assert.Equal("placeholder-other-key", Key());
                Assert.Equal(writes, fixture.Rpc.Writes);
                Assert.Equal(before, fixture.Store.Load()!.ConfigHash);
                Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
                var reopened = fixture.CreateLifecycle();
                reopened.Register(Record, fixture.Rpc);
                Assert.Equal(fixture.Install.Endpoint!.Port, reopened.GetRecoveryPort(fixture.Install));
                await reopened.PrepareStartAsync(fixture.Install, default);
                var retry = await reopened.QuiesceForRepublishAsync(fixture.Install, default);
                Assert.Equal(fixture.Install.Endpoint, retry.RestoreEndpoint);
                Assert.False((await reopened.PublishAsync(fixture.Install)).Success);
                await reopened.SetAutomaticRecoveryEnabledAsync(false);
                Assert.False((await reopened.QuiesceAsync(fixture.Install)).Success);
                Assert.Equal(2, fixture.Rpc.Verifications);
                Assert.Equal(before, fixture.Store.Load()!.ConfigHash);
                Assert.Equal(writes, fixture.Rpc.Writes);
                Assert.Equal("placeholder-other-key", Key());
                return;
            }
            // A stop or a non-republishing cycle is never retried over a masked key: the edit survives.
            Assert.False(withdrawn.Success);
            Assert.Equal(writes, fixture.Rpc.Writes);
            Assert.Equal(before, fixture.Store.Load()!.ConfigHash);
            Assert.Equal("placeholder-other-key", Key());
            return;
        }

        var published = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.Equal(1, fixture.Rpc.Rejections);
        Assert.False(fixture.Store.Load()!.Pending);
        if (change == "unrelated")
        {
            // The stale write is retried once on the new revision.
            Assert.True(published.Success, published.Detail);
            Assert.Equal(1, fixture.Rpc.Writes);
            Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
            Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
                fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.ToJsonString(), fixture.Install, credential));
            Assert.Equal("policy", fixture.Rpc.Config["gateway"]!["nodes"]!["fileAccess"]!.GetValue<string>());
            return;
        }

        // Ownership is unproven: nothing is written and the new revision is not adopted.
        Assert.False(published.Success);
        Assert.True(published.PreserveEndpoint);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(before, fixture.Store.Load()!.ConfigHash);
        Assert.Equal("placeholder-other-key", Key());

        // A later stop or restart keeps the edited provider too.
        var cleanup = await fixture.Lifecycle.QuiesceAsync(fixture.Install, later!.Value);

        Assert.False(cleanup.Success);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal("placeholder-other-key", Key());
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("withdrawn")]
    [InlineData("verification-race")]
    [InlineData("canceled")]
    [InlineData("offline")]
    public async Task StaleMaskedCycleRestoresOnlyTheVerifiedListener(string change)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
        var before = fixture.Store.Load()!;
        ReadMasked(fixture);
        fixture.Rpc.Patches.Clear();
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = config => config["policy"] = "keep";
        var cycle = await fixture.Lifecycle.QuiesceForRepublishAsync(fixture.Install, default);
        Assert.True(cycle.Success, cycle.Detail);
        Assert.Equal(fixture.Install.Endpoint, cycle.RestoreEndpoint);
        Assert.True(Assert.Single(fixture.Rpc.Patches).Rejected);
        Assert.Equal(before.ConfigHash, fixture.Store.Load()!.ConfigHash);
        Assert.NotNull(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.Equal(0, fixture.Rpc.Verifications);

        if (change == "withdrawn")
        {
            fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "cloud/model";
            fixture.Rpc.Revision++;
        }
        var expected = fixture.Rpc.Config.DeepClone();
        fixture.Rpc.ChangeDuringVerification = change == "verification-race";
        fixture.Rpc.VerificationSucceeds = change != "offline";
        if (change == "canceled")
        {
            using var cancellation = new CancellationTokenSource();
            fixture.Rpc.VerifyResponse = _ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<JsonElement>(cancellation.Token);
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                fixture.Lifecycle.PublishAsync(fixture.Install, cancellation.Token));
        }
        else
        {
            var published = await fixture.Lifecycle.PublishAsync(fixture.Install);
            Assert.Equal(change == "policy", published.Success);
        }
        Assert.Equal(change == "withdrawn" ? 0 : 1, fixture.Rpc.Verifications);
        Assert.Equal("keep", fixture.Rpc.Config["policy"]!.GetValue<string>());
        if (change == "policy")
        {
            Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
            Assert.Null(fixture.Lifecycle.GetRecoveryPort(fixture.Install));
            Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
            Assert.Equal(1, fixture.Rpc.Verifications);
        }
        else
        {
            var reopened = fixture.CreateLifecycle();
            reopened.Register(Record, fixture.Rpc);
            Assert.False((await reopened.QuiesceAsync(fixture.Install)).Success);
            Assert.Equal(before.ConfigHash, fixture.Store.Load()!.ConfigHash);
        }
        Assert.True(JsonNode.DeepEquals(expected, fixture.Rpc.Config));
        Assert.Single(fixture.Rpc.Patches);
        if (change == "withdrawn")
        {
            fixture.Rpc.Config["agents"]!["defaults"]!["models"]!.AsObject().Remove(fixture.Model);
            fixture.Rpc.Revision++;
            await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
            Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
            Assert.Single(fixture.Rpc.Patches);
            await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
            Assert.False(fixture.Store.Exists);
        }
    }

    [Fact]
    public async Task ResumeAfterStaleMaskedWithdrawalAndMissingFilesKeepsTheRouteForRecovery()
    {
        // After the app restarts, the published provider reads back masked. Resume first withdraws the
        // route for an endpoint cycle, and the startup file-policy write lands just before it.
        using var fixture = new Fixture();
        var original = fixture.Install.Manifest;
        var revision = new string('a', 40);
        await new LocalAiManifestStore(fixture.Paths).SaveAsync(original with
        {
            RuntimeAssets = [original.ModelAsset with { FileName = "runtime.zip" }],
            ModelId = $"test/model@{revision}",
            ModelAsset = original.ModelAsset with
            { SourceUrl = $"https://huggingface.co/test/model/resolve/{revision}/test.gguf" },
        });
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Store.Save(fixture.Store.Load()! with { AutomaticRecoveryEnabled = true });
        ReadMasked(fixture);
        fixture.Rpc.Patches.Clear();
        fixture.Rpc.ConcurrentWrites = 1;
        fixture.Rpc.ConcurrentWrite = config =>
            config["gateway"] = new JsonObject { ["nodes"] = new JsonObject { ["fileAccess"] = "policy" } };
        await using var runtime = new LlamaServerRuntimeService(new()
        { Paths = fixture.Paths, EndpointLifecycle = fixture.Lifecycle }, NullLogger.Instance);

        await fixture.Lifecycle.ResumeAsync(runtime);

        // The endpoint-cycle withdrawal was refused. A missing listener cannot prove the new revision.
        Assert.Equal(LocalAiRuntimeState.Failed, runtime.Snapshot.State);
        Assert.True(runtime.Snapshot.GatewayRouteRequiresResolution);
        Assert.Single(fixture.Rpc.Patches);
        var withdrawal = JsonNode.Parse(fixture.Rpc.Patches[0].Raw)!;
        Assert.True(fixture.Rpc.Patches[0].Rejected);
        Assert.True(withdrawal["models"]!["providers"]!.AsObject().ContainsKey("llamacpp"));
        Assert.Null(withdrawal["models"]!["providers"]!["llamacpp"]);
        Assert.Null(withdrawal["agents"]);
        Assert.NotNull(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.NotEqual(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
        Assert.Equal(0, fixture.Rpc.Verifications);
        Assert.Equal("policy", fixture.Rpc.Config["gateway"]!["nodes"]!["fileAccess"]!.GetValue<string>());
    }

    [Fact]
    public async Task LandedWithdrawalWithLostReplyCanBeConfirmedAndReleased()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.True(fixture.Store.Load()!.Pending);
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        Assert.True((await recovered.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal(2, fixture.Rpc.Writes);
        await recovered.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Theory]
    [InlineData("none", false, true)]
    [InlineData("policy", false, true)]
    [InlineData("policy", true, true)]
    [InlineData("provider", false, false)]
    [InlineData("primary", false, false)]
    [InlineData("previous-primary", false, false)]
    [InlineData("allowlist", false, false)]
    [InlineData("readback", false, false)]
    [InlineData("stale-base", false, false)]
    [InlineData("lost-ack", false, false)]
    [InlineData("cycled:policy", true, true)]
    [InlineData("withdrawn:policy", true, true)]
    [InlineData("withdrawn:allowlist-readded", true, false)]
    [InlineData("unlisted:policy", true, true)]
    public async Task AcknowledgedWithdrawalAdoptsOnlyUnrelatedConcurrentRevision(
        string interference, bool teardown, bool adopted)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var rpc = fixture.Rpc;
        if (interference.StartsWith("cycled:"))
        {
            // Teardown then only moves the primary (and the owned allowlist entry).
            Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        }
        else if (interference.StartsWith("withdrawn:"))
        {
            // Routing is already withdrawn, so teardown writes only the owned allowlist entry.
            rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
            rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "cloud/model";
            rpc.Revision++;
            await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        }
        else if (interference.StartsWith("unlisted:"))
        {
            // Another client removed the provider and the whole allowlist; teardown's owned
            // entry deletion then recreates an empty allowlist on the Gateway.
            rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
            rpc.Config["agents"]!["defaults"]!.AsObject().Remove("models");
            rpc.Revision++;
            Assert.True(fixture.Store.Load()!.AddedAllowlistEntry);
        }
        interference = interference[(interference.IndexOf(':') + 1)..];
        int acknowledged = rpc.Writes + 1;
        bool injected = false;
        void WritePolicy()
        {
            // The node file-access policy sync writes the same config on connection.
            var plan = OpenClaw.Shared.FileTransfer.GatewayFileAccessPolicy.Plan(
                JsonSerializer.SerializeToElement(rpc.Config), "policy-node");
            rpc.RequestAsync("config.patch", new { raw = plan.Patch!.ToJsonString(),
                baseHash = rpc.Revision.ToString() }, 15000, default).GetAwaiter().GetResult();
        }
        if (interference == "stale-base")
            rpc.MutationPause = () => { if (!injected) { injected = true; WritePolicy(); } return Task.CompletedTask; };
        rpc.LoseReply = interference == "lost-ack";
        rpc.ReadConfig = _ =>
        {
            if (rpc.Writes == acknowledged && !injected && interference != "none")
            {
                injected = true;
                var defaults = rpc.Config["agents"]!["defaults"]!.AsObject();
                switch (interference)
                {
                    case "readback": throw new IOException("Simulated failed readback.");
                    case "policy": WritePolicy(); break;
                    case "provider": rpc.Config["models"]!["providers"]!["llamacpp"] = new JsonObject(); rpc.Revision++; break;
                    case "primary": defaults["model"]!["primary"] = "other/model"; rpc.Revision++; break;
                    case "previous-primary": defaults["model"]!["primary"] = "cloud/model"; rpc.Revision++; break;
                    case "allowlist": defaults["models"]!.AsObject().Remove(fixture.Model); rpc.Revision++; break;
                    case "allowlist-readded": defaults["models"]![fixture.Model] = new JsonObject(); rpc.Revision++; break;
                }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new { hash = rpc.Revision.ToString(), config = rpc.Config, valid = true }));
        };

        var result = await fixture.Lifecycle.QuiesceAsync(fixture.Install,
            teardown ? LocalAiQuiesceReason.Teardown : LocalAiQuiesceReason.EndpointCycle);

        Assert.Equal(adopted, result.Success);
        // A failed readback leaves no newer revision; every other rejection must not adopt one.
        Assert.Equal(adopted || interference == "readback",
            fixture.Store.Load()!.ConfigHash == rpc.Revision.ToString());
        if (!adopted) return;
        Assert.Null(rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.Equal(teardown ? "cloud/model" : fixture.Model,
            rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
        if (interference == "policy")
            Assert.NotNull(rpc.Config["plugins"]!["entries"]!["file-transfer"]);
        rpc.ReadConfig = null;
        rpc.MutationPause = null;
        var resumed = fixture.CreateLifecycle();
        resumed.Register(Record, rpc);
        Assert.True((await resumed.PublishAsync(fixture.Install)).Success);
        Assert.NotNull(rpc.Config["models"]!["providers"]!["llamacpp"]);
    }

    [Fact]
    public async Task AllowlistCreatedBeforeWithdrawalReadbackLeavesNoManagedEntryAfterRelease()
    {
        using var fixture = new Fixture();
        var rpc = fixture.Rpc;
        rpc.Config["agents"]!["defaults"]!.AsObject().Remove("models");
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.False(fixture.Store.Load()!.AddedAllowlistEntry);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        int acknowledged = rpc.Writes + 1;
        bool injected = false;
        rpc.ReadConfig = _ =>
        {
            if (rpc.Writes == acknowledged && !injected)
            {
                injected = true;
                // Another client creates the allowlist with only its own model.
                rpc.Config["agents"]!["defaults"]!["models"] = new JsonObject
                { ["other/model"] = new JsonObject { ["alias"] = "external" } };
                rpc.Revision++;
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(
                new { hash = rpc.Revision.ToString(), config = rpc.Config, valid = true }));
        };

        // LlamaServerRuntimeService publishes only after an accepted endpoint cycle;
        // a rejected cycle is withdrawn through teardown instead.
        var cycled = await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle);
        rpc.ReadConfig = null;
        Assert.True(injected);
        if (cycled.Success) Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);

        Assert.False(fixture.Store.Exists);
        var allowlist = rpc.Config["agents"]!["defaults"]!["models"]!.AsObject();
        Assert.False(allowlist.ContainsKey(fixture.Model));
        Assert.Equal("external", allowlist["other/model"]!["alias"]!.GetValue<string>());
        Assert.Null(rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.Equal("cloud/model", rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedListenerReconcilesUnrelatedEditWithoutReplayingPublication(bool withdrawn)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        if (withdrawn) Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        fixture.Rpc.Config["unrelated"] = "preserved";
        fixture.Rpc.Revision++;
        var writes = fixture.Rpc.Writes;
        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.EndpointCycle)).Success);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.Equal(writes + (withdrawn ? 1 : 0), fixture.Rpc.Writes);
        Assert.Equal(withdrawn ? 0 : 1, fixture.Rpc.Verifications);
        Assert.Equal("preserved", fixture.Rpc.Config["unrelated"]!.GetValue<string>());
        Assert.False(fixture.Store.Load()!.Pending);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("primary")]
    [InlineData("allowlist")]
    public async Task StoppedRecoveryRejectsOwnedFieldEdits(string field)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        if (field == "provider") fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["baseUrl"] = "http://127.0.0.1:9999/v1";
        if (field == "primary") fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "other/model";
        if (field == "allowlist") fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"] = "external";
        fixture.Rpc.Revision++;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => fixture.Lifecycle.PrepareStartAsync(fixture.Install, default));
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task FirstUseAdmissionDoesNotAuthorizeAutomaticStartupBeforePublication()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.False(fixture.Store.Load()!.AutomaticRecoveryEnabled);
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped));
        await fixture.Lifecycle.ResumeAsync(runtime);
        Assert.Equal(0, runtime.Calls);
        Assert.Equal(1, runtime.WithdrawOnlyCalls);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.False(fixture.Store.Load()!.AutomaticRecoveryEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyHostUseReconcilesUnderRuntimeOwnerWithoutLatePublication(bool stopAfterStart)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["unrelated"] = true;
        fixture.Rpc.Revision++;
        var runtime = new LocalAiOnboardingTests.FakeRuntime(
            LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Healthy))
        {
            OnStartAsync = async () =>
            {
                await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
                Assert.True((await fixture.Lifecycle.CompleteStartAsync(fixture.Install, default)).Success);
                await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
            },
        };
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(() => throw new InvalidOperationException(), () => fixture.Registry,
            () => runtime, _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install),
            (_, _) => Task.FromResult(true), _ => Task.FromResult(hardware),
            () => throw new InvalidOperationException(), nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var selected = await host.ObserveAsync(default);
        runtime.AfterStart = () =>
        {
            if (!stopAfterStart)
            {
                var evidence = runtime.Snapshot.ModelEvidence;
                runtime.Snapshot = runtime.Snapshot with
                {
                    UpdatedAtUtc = runtime.Snapshot.UpdatedAtUtc.AddSeconds(1),
                    ModelEvidence = new(evidence.State, evidence.ObservedAtUtc.AddSeconds(1),
                        evidence.Sha256, evidence.SizeBytes, evidence.ServerModelId),
                    GatewayRouteRequiresResolution = false,
                };
                return;
            }
            fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false).GetAwaiter().GetResult();
            Assert.True(fixture.Lifecycle.QuiesceAsync(fixture.Install).GetAwaiter().GetResult().Success);
            runtime.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(fixture.Install, LocalAiRuntimeState.Stopped);
        };
        if (stopAfterStart)
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.UseAsync(selected, default));
        else
            await host.UseAsync(selected, default);
        Assert.Equal(stopAfterStart ? 2 : 1, fixture.Rpc.Writes);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(!stopAfterStart, fixture.Store.Load()!.AutomaticRecoveryEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitReleaseRequiresFreshConfirmedWithdrawal(bool editAfterStop)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default));
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        if (editAfterStop)
        {
            fixture.Rpc.Revision++;
        }
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Fact]
    public async Task TeardownPreservesUserAdoptedAllowlistEntryAndAllowsRelease()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"] = "user label";
        fixture.Rpc.Revision++;
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal("user label", fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"]!.GetValue<string>());
        Assert.False(fixture.Store.Load()!.AddedAllowlistEntry);
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Fact]
    public async Task RebindModel_MovesOwnershipOnlyAfterConfirmedWithdrawal()
    {
        using var fixture = new Fixture();
        LocalAiResolvedInstall next = LocalAiOnboardingTests.Install(OpenClaw.Shared.Inference.Catalog.LocalModelCatalog.Qwen27BModelId);
        int commits = 0;
        Task Commit() { commits++; return Task.CompletedTask; }
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.CommitModelRebindAsync(fixture.Install, next, Commit, default));
        Assert.Equal(0, commits);
        Assert.Equal(fixture.Model, fixture.Store.Load()!.ModelRef);

        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        await fixture.Lifecycle.CommitModelRebindAsync(fixture.Install, next, Commit, default);

        Assert.Equal(1, commits);
        Assert.Equal(LocalAiGatewayProviderDefinition.BuildPrimaryModel(next), fixture.Store.Load()!.ModelRef);
        Assert.Null(fixture.Store.Load()!.RebindFrom);
        Assert.True((await fixture.Lifecycle.PublishAsync(next)).Success);
        Assert.Equal(LocalAiGatewayProviderDefinition.BuildPrimaryModel(next),
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebindModel_InterruptedCommitSettlesToTheCommittedManifest(bool manifestCommitted)
    {
        using var fixture = new Fixture();
        var (next, original) = await QuiesceForSwitchAsync(fixture);
        await LeaveInterruptedJournalAsync(fixture, next);

        // The process stopped mid-commit: the journal names the previous model and a second
        // rebind is refused until a manifest load settles it.
        Assert.NotNull(fixture.Store.Load()!.RebindFrom);
        bool committedAgain = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.CommitModelRebindAsync(
            fixture.Install, next, () => { committedAgain = true; return Task.CompletedTask; }, default));
        Assert.False(committedAgain);

        LocalAiResolvedInstall committed = manifestCommitted ? next : fixture.Install;
        await fixture.Lifecycle.SettleModelRebindAsync(_ => Task.FromResult<LocalAiResolvedInstall?>(committed), default);

        LocalAiNativeBinding settled = fixture.Store.Load()!;
        Assert.Null(settled.RebindFrom);
        Assert.Equal(LocalAiGatewayProviderDefinition.BuildPrimaryModel(committed), settled.ModelRef);
        if (!manifestCommitted)
            Assert.Equal(original.AddedAllowlistEntry, settled.AddedAllowlistEntry);
        Assert.True((await fixture.Lifecycle.PublishAsync(committed)).Success);
    }

    [Fact]
    public async Task RebindModel_FailedManifestCommitRestoresThePreviousModel()
    {
        using var fixture = new Fixture();
        var (next, original) = await QuiesceForSwitchAsync(fixture);

        await Assert.ThrowsAsync<IOException>(() => fixture.Lifecycle.CommitModelRebindAsync(
            fixture.Install, next, () => throw new IOException("disk full"), default));

        LocalAiNativeBinding restored = fixture.Store.Load()!;
        Assert.Equal(fixture.Model, restored.ModelRef);
        Assert.Null(restored.RebindFrom);
        Assert.Equal(original.AddedAllowlistEntry, restored.AddedAllowlistEntry);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
    }

    [Fact]
    public async Task OwnershipObservationDuringModelSwitchCommitLeavesTheJournalToTheCommit()
    {
        using var fixture = new Fixture();
        var (next, _) = await QuiesceForSwitchAsync(fixture);
        NativeLocalAiOwnershipState? observed = null;
        int writes = fixture.Rpc.Writes;

        await fixture.Lifecycle.CommitModelRebindAsync(fixture.Install, next, async () =>
        {
            // Setup readiness observes with the installation it loaded before the switch began.
            byte[] mid = File.ReadAllBytes(fixture.BindingPath);
            observed = await fixture.CreateLifecycle().ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default);
            Assert.Equal(mid, File.ReadAllBytes(fixture.BindingPath));
        }, default);

        Assert.Equal(NativeLocalAiOwnershipState.Unavailable, observed);
        Assert.Equal(writes, fixture.Rpc.Writes);
        LocalAiNativeBinding committed = fixture.Store.Load()!;
        Assert.Equal(LocalAiGatewayProviderDefinition.BuildPrimaryModel(next), committed.ModelRef);
        Assert.Null(committed.RebindFrom);
        Assert.True((await fixture.Lifecycle.PublishAsync(next)).Success);
    }

    [Fact]
    public async Task OwnershipObservationLeavesAnInterruptedSwitchJournalUnsettled()
    {
        using var fixture = new Fixture();
        var (next, _) = await QuiesceForSwitchAsync(fixture);
        byte[] journal = await LeaveInterruptedJournalAsync(fixture, next);
        int writes = fixture.Rpc.Writes;

        var observed = await fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default);

        Assert.Equal(NativeLocalAiOwnershipState.Unavailable, observed);
        Assert.Equal(journal, File.ReadAllBytes(fixture.BindingPath));
        Assert.Equal(writes, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    private static async Task<(LocalAiResolvedInstall Next, LocalAiNativeBinding Original)> QuiesceForSwitchAsync(Fixture fixture)
    {
        LocalAiResolvedInstall next = LocalAiOnboardingTests.Install(OpenClaw.Shared.Inference.Catalog.LocalModelCatalog.Qwen27BModelId);
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        return (next, fixture.Store.Load()!);
    }

    /// <summary>Restores the binding captured mid-commit, as a process that stopped inside the commit leaves it.</summary>
    private static async Task<byte[]> LeaveInterruptedJournalAsync(Fixture fixture, LocalAiResolvedInstall next)
    {
        byte[]? journal = null;
        await fixture.Lifecycle.CommitModelRebindAsync(fixture.Install, next,
            () => { journal = File.ReadAllBytes(fixture.BindingPath); return Task.CompletedTask; }, default);
        File.WriteAllBytes(fixture.BindingPath, journal!);
        return journal!;
    }

    [Fact]
    public async Task SetFallbackModel_RefusesPendingBindingAndUpdatesClearOne()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true });

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.SetFallbackModelAsync("openai/gpt-6", default));

        fixture.Store.Save(fixture.Store.Load()! with { Pending = false });
        await fixture.Lifecycle.SetFallbackModelAsync("openai/gpt-6", default);
        Assert.Equal("openai/gpt-6", fixture.Store.Load()!.PreviousPrimary);
    }

    [Fact]
    public async Task SetPrimaryAndFallbackModel_RefusesPendingBindingBeforeWriting()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { PreviousPrimary = "openai/gpt-5", Pending = true });
        int writes = 0;
        Func<CancellationToken, Task> write = _ => { writes++; return Task.CompletedTask; };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Lifecycle.SetPrimaryAndFallbackModelAsync("openai/gpt-6", write, default));
        // Writing the saved fallback would still strand a published provider, so it is refused too.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Lifecycle.SetPrimaryAndFallbackModelAsync("openai/gpt-5", write, default));
        Assert.Equal(0, writes);

        fixture.Store.Save(fixture.Store.Load()! with { Pending = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.SetPrimaryAndFallbackModelAsync(
            "openai/gpt-6", _ => throw new InvalidOperationException("boom"), default));
        Assert.Equal("openai/gpt-5", fixture.Store.Load()!.PreviousPrimary);

        await fixture.Lifecycle.SetPrimaryAndFallbackModelAsync("openai/gpt-6", write, default);
        Assert.Equal(1, writes);
        Assert.Equal("openai/gpt-6", fixture.Store.Load()!.PreviousPrimary);
    }

    private static Func<CancellationToken, Task> LandThenLoseReply(Fixture fixture, string model) => _ =>
    {
        fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = model;
        fixture.Rpc.Revision++;
        throw new TimeoutException("Simulated lost reply after the Gateway applied the primary.");
    };

    [Theory]
    [InlineData("landed")]
    [InlineData("not-sent")]
    public async Task InterruptedCloudPrimaryWrite_StartAdoptsTheLandedPrimary(string outcome)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Func<CancellationToken, Task> write = outcome == "landed"
            ? LandThenLoseReply(fixture, "openai/gpt-6")
            : _ => throw new InvalidOperationException("Refused before dispatch.");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            fixture.Lifecycle.SetPrimaryAndFallbackModelAsync("openai/gpt-6", write, default));
        Assert.Equal("cloud/model", fixture.Store.Load()!.PreviousPrimary);
        Assert.Equal("openai/gpt-6", fixture.Store.Load()!.UnconfirmedPrimary);

        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        Assert.Equal(outcome == "landed" ? "openai/gpt-6" : "cloud/model", fixture.Store.Load()!.PreviousPrimary);
        Assert.Null(fixture.Store.Load()!.UnconfirmedPrimary);
    }

    [Fact]
    public async Task InterruptedCloudPrimaryWrite_ReleaseConfirmsWithdrawal()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Lifecycle.SetPrimaryAndFallbackModelAsync(
            "openai/gpt-6", LandThenLoseReply(fixture, "openai/gpt-6"), default));

        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Fact]
    public async Task SecondCloudPrimaryWrite_SettlesTheEarlierUnconfirmedWriteFirst()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Lifecycle.SetPrimaryAndFallbackModelAsync(
            "openai/gpt-6", LandThenLoseReply(fixture, "openai/gpt-6"), default));
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Lifecycle.SetPrimaryAndFallbackModelAsync(
            "openai/gpt-7", _ => throw new InvalidOperationException("Refused before dispatch."), default));

        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        Assert.Equal("openai/gpt-6", fixture.Store.Load()!.PreviousPrimary);
        Assert.Null(fixture.Store.Load()!.UnconfirmedPrimary);
    }

    [Fact]
    public async Task SetupRegistrationExcludesExplicitRelease()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.ReleaseOwnershipAsync(default));
        Assert.Contains("Close Local AI setup", error.Message);
        Assert.True(fixture.Store.Exists);
    }

    [Fact]
    public async Task UnchangedRevisionClearsPendingWithoutInferringOrReplaying()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = true });
        var recovered = fixture.CreateLifecycle();
        recovered.Register(Record, fixture.Rpc);
        await recovered.PrepareAsync(fixture.Install, default);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Fact]
    public async Task ActiveNativeRecordDoesNotRetargetAnExistingWslEndpointCycle()
    {
        using var directory = new TempDirectory();
        var registry = new GatewayRegistry(directory.Path);
        registry.AddOrUpdate(Record);
        registry.SetActive(Record.Id);
        var wsl = new CountingWsl();
        var lifecycle = new LocalAiGatewayLifecycle(new(directory.Path), directory.Path,
            () => registry, () => null, wsl, NullLogger.Instance);
        Assert.True(lifecycle.IsNativeMode);
        Assert.True((await lifecycle.QuiesceAsync(LocalAiOnboardingTests.Install())).Success);
        Assert.True((await lifecycle.PublishAsync(LocalAiOnboardingTests.Install())).Success);
        Assert.Equal(2, wsl.Calls);
        Assert.Null(lifecycle.GetApiKey());
    }

    [Fact]
    public async Task ReplacedIdentityCannotAdoptPersistedOwnership()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var resumed = fixture.CreateLifecycle();
        fixture.Rpc.Route = fixture.Rpc.Route with { IdentityBinding = new string('B', 64) };
        resumed.Register(Record, fixture.Rpc);
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => resumed.PrepareAsync(fixture.Install, default));
        Assert.False((await resumed.PublishAsync(fixture.Install)).Success);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task ExistingProviderWithoutOwnershipIsNotAdopted()
    {
        using var fixture = new Fixture();
        fixture.Rpc.Config["models"]!["providers"]!["llamacpp"] = new JsonObject();
        await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() =>
            fixture.Lifecycle.PrepareAsync(fixture.Install, default));
        Assert.False(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task OfflineOriginalGatewayLeavesCleanupUnresolvedWithoutWslFallback()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        var binding = fixture.Store.Load();
        fixture.Lifecycle.Release(fixture.Rpc);
        Assert.False((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal(binding, fixture.Store.Load());
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Fact]
    public async Task CancellationBeforeDispatchCreatesNoOwnershipOrMutation()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Lifecycle.PrepareAsync(fixture.Install, cancellation.Token));
        Assert.False(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternallyWithdrawnRouteCleansOnlyOwnedAllowlistAndReleases(bool edited)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
        fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "cloud/model";
        if (edited) fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"] = "user";
        fixture.Rpc.Revision++;
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);

        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal(edited ? 1 : 2, fixture.Rpc.Writes);
        if (edited)
            Assert.Equal("user", fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]!["alias"]!.GetValue<string>());
        else
            Assert.Null(fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model]);
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("authority")]
    [InlineData("lost-reply")]
    public async Task AllowlistOnlyCleanupRetainsJournalAndAuthorityFences(string failure)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.Config["models"]!["providers"]!.AsObject().Remove("llamacpp");
        fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "cloud/model";
        fixture.Rpc.Revision++;
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(false);
        fixture.Rpc.RejectMutationBeforeDispatch = failure == "authority";
        fixture.Rpc.ConflictAtDispatch = failure == "conflict";
        fixture.Rpc.LoseReply = failure == "lost-reply";

        Assert.False((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.Equal(failure != "authority", fixture.Store.Load()!.Pending);
        Assert.Equal(failure == "lost-reply" ? 2 : 1, fixture.Rpc.Writes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default));
        Assert.True(fixture.Store.Exists);
        fixture.Rpc.RejectMutationBeforeDispatch = false;
        fixture.Rpc.ConflictAtDispatch = false;
        fixture.Rpc.LoseReply = false;
        Assert.True((await fixture.Lifecycle.QuiesceAsync(fixture.Install)).Success);
        Assert.False(fixture.Store.Load()!.Pending);
        await fixture.Lifecycle.ForgetWithdrawnAsync(Record.Id, default);
        Assert.False(fixture.Store.Exists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnershipObservationDoesNotAdoptExistingProvider(bool existing)
    {
        using var fixture = new Fixture();
        if (existing) fixture.Rpc.Config["models"]!["providers"]!["llamacpp"] = new JsonObject();
        var files = Directory.GetFiles(fixture.DirectoryPath, "*", SearchOption.AllDirectories);
        var observed = await fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default);
        Assert.Equal(existing ? NativeLocalAiOwnershipState.MissingReceipt : NativeLocalAiOwnershipState.Unselected, observed);
        Assert.Equal(files, Directory.GetFiles(fixture.DirectoryPath, "*", SearchOption.AllDirectories));
        Assert.False(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OwnershipObservationFindsDurableRecoveryWithoutSettlingIt(bool pending, bool landed)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        if (landed) Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Store.Save(fixture.Store.Load()! with { Pending = pending });
        var before = fixture.Store.Load();
        var files = Directory.GetFiles(fixture.DirectoryPath, "*", SearchOption.AllDirectories);
        var writes = fixture.Rpc.Writes;
        var observed = await fixture.CreateLifecycle().ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default);
        Assert.Equal(pending ? NativeLocalAiOwnershipState.RecoveryRequired : NativeLocalAiOwnershipState.SameOwner, observed);
        Assert.Equal(before, fixture.Store.Load());
        Assert.Equal(files, Directory.GetFiles(fixture.DirectoryPath, "*", SearchOption.AllDirectories));
        Assert.Equal(writes, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("endpoint")]
    [InlineData("identity")]
    [InlineData("model")]
    [InlineData("damaged")]
    [InlineData("allowlist")]
    public async Task OwnershipObservationRejectsInvalidEvidenceWithoutMutation(string change)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var binding = fixture.Store.Load()!;
        fixture.Store.Save(change switch
        {
            "gateway" => binding with { GatewayId = "another" },
            "endpoint" => binding with { EndpointBinding = "another" },
            "identity" => binding with { IdentityBinding = new string('B', 64) },
            "model" => binding with { ModelRef = "llamacpp/another" },
            _ => binding
        });
        if (change == "damaged")
            File.WriteAllText(fixture.BindingPath, "{");
        if (change == "allowlist")
            fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model] = new JsonObject { ["alias"] = "user" };
        var before = File.ReadAllText(fixture.BindingPath);
        var observed = await fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default);
        Assert.Equal(change is "damaged" or "allowlist" ? NativeLocalAiOwnershipState.InvalidReceipt :
            NativeLocalAiOwnershipState.DifferentOwner, observed);
        Assert.Equal(before, File.ReadAllText(fixture.BindingPath));
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Fact]
    public async Task OwnershipObservationDetectsRevisionDriftAndCancellationWithoutSettling()
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.Revision++;
        var before = fixture.Store.Load();
        Assert.Equal(NativeLocalAiOwnershipState.RecoveryRequired,
            await fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, cancellation.Token));
        Assert.Equal(before, fixture.Store.Load());
        Assert.Equal(0, fixture.Rpc.Verifications);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostObservationProjectsDurableOwnershipBeforeOfferingManagement(bool owned)
    {
        using var fixture = new Fixture();
        if (owned)
        {
            await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
            fixture.Store.Save(fixture.Store.Load()! with { Pending = true });
        }
        else fixture.Rpc.Config["models"]!["providers"]!["llamacpp"] = new JsonObject();
        var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
            [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
        var host = new SetupLocalAiHost(
            () => throw new InvalidOperationException("No WSL inspection."),
            () => null, () => null, _ => Task.FromResult<LocalAiResolvedInstall?>(fixture.Install),
            (_, _) => Task.FromResult(true), _ => Task.FromResult(hardware),
            () => throw new InvalidOperationException("No publication."),
            nativeLifecycle: fixture.Lifecycle);
        host.ConfigureNative(Record, fixture.Rpc, _ => Task.CompletedTask);
        var result = await host.ObserveAsync(default);
        Assert.Equal(owned ? LocalAiOnboardingState.Reconcile : LocalAiOnboardingState.ManagementBlocked, result.State);
        Assert.Equal(owned, result.CanUse);
        Assert.False(result.ReplacesDetectedChoice);
        if (!owned)
            await Assert.ThrowsAsync<LocalAiSelectionRejectedException>(() => host.UseAsync(result, default));
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("primary")]
    [InlineData("unrelated")]
    [InlineData("pending")]
    public async Task UnconfirmedRecoveryPreservesIndependentDetectedModel(string change)
    {
        using var fixture = new Fixture();
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        if (change == "provider")
            fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["baseUrl"] = "http://127.0.0.1:9999/v1";
        if (change == "primary")
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = "other/model";
        if (change == "pending")
            fixture.Store.Save(fixture.Store.Load()! with { Pending = true });
        else fixture.Rpc.Revision++;
        var binding = fixture.Store.Load();
        var host = fixture.CreateObservationHost();
        var observed = await host.ObserveAsync(default);
        Assert.Equal(LocalAiOnboardingState.Reconcile, observed.State);
        Assert.True(observed.CanUse);
        Assert.False(observed.ReplacesDetectedChoice);
        var view = AiSetupPresentationModel.Create(new()
        {
            Candidates = [new("existing-model", "Existing model", "", fixture.Model, true)],
            ManualProviders = [], Workspace = "workspace", SetupComplete = true
        }, Enum.GetValues<GatewayAiSetupChoiceKind>().ToHashSet(), gatewayId: Record.Id,
            localGatewayId: observed.ReplacesDetectedChoice ? observed.Target?.GatewayId : null,
            localModelRef: observed.ReplacesDetectedChoice ? observed.ModelRef : null);
        Assert.Single(view.Candidates);
        Assert.Equal(binding, fixture.Store.Load());
        Assert.Equal(1, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
        if (change is "provider" or "primary")
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => fixture.Lifecycle.PrepareAsync(fixture.Install, default));
    }

    [Fact]
    public async Task ConnectionLostDuringObservationRetainsNativeTargetAndCanRefresh()
    {
        using var fixture = new Fixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Rpc.ReadConfig = _ => { started.SetResult(); return reply.Task; };
        await using var observation = new LocalAiOnboardingObservation(fixture.CreateObservationHost());
        var refresh = observation.RefreshAsync();
        await started.Task;
        reply.SetException(new GatewayConnectionLostException(null, null));
        await refresh;
        Assert.Equal(LocalAiOnboardingState.ManagementBlocked, observation.Snapshot.State);
        Assert.True(observation.Snapshot.Target!.IsNative);
        Assert.Equal(Record.Id, observation.Snapshot.Target.GatewayId);
        Assert.Equal("LocalOwnershipUnavailable", observation.Snapshot.ReasonKey);
        Assert.True(observation.Snapshot.CanRefresh);
        Assert.False(observation.Snapshot.ReplacesDetectedChoice);
        fixture.Rpc.ReadConfig = null;
        await observation.RefreshAsync();
        Assert.Equal(NativeLocalAiOwnershipState.Unselected, observation.Snapshot.NativeOwnership);
        Assert.Equal(Record.Id, observation.Snapshot.Target!.GatewayId);
        Assert.False(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
        Assert.Equal(0, fixture.Rpc.Verifications);
    }

    [Fact]
    public async Task CallerCancellationDuringConnectionLossStillPropagates()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Rpc.ReadConfig = _ =>
        {
            cancellation.Cancel();
            return Task.FromException<JsonElement>(new GatewayConnectionLostException(null, null));
        };
        await Assert.ThrowsAsync<GatewayConnectionLostException>(() =>
            fixture.Lifecycle.ObserveOwnershipAsync(Record, fixture.Rpc, fixture.Install, cancellation.Token));
        Assert.False(fixture.Store.Exists);
        Assert.Equal(0, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a concurrent unrelated write wins the upgrade once; the retry publishes
    public async Task NativeRecoveryMigratesExactLegacyQwenProviderAfterInference(bool stale)
    {
        using var fixture = new Fixture();
        await SeedLegacyPublishedProviderAsync(fixture);
        string credential = fixture.Lifecycle.GetApiKey()!;

        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        Assert.Equal(fixture.Install.Endpoint!.Port, fixture.Lifecycle.GetRecoveryPort(fixture.Install));
        if (stale)
        {
            fixture.Rpc.ConcurrentWrites = 1;
            fixture.Rpc.ConcurrentWrite = config =>
                config["gateway"] = new JsonObject { ["nodes"] = new JsonObject { ["fileAccess"] = "policy" } };
        }
        var published = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.True(published.Success, published.Detail);
        Assert.Equal(stale ? 1 : 0, fixture.Rpc.Rejections);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Equal(1, fixture.Rpc.Writes);
        // The verified recovery ends once its publication succeeds, also through the retry.
        Assert.Null(fixture.Lifecycle.GetRecoveryPort(fixture.Install));
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.ToJsonString(),
            fixture.Install, credential));
        Assert.Equal(credential,
            fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!["apiKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task NativeTeardownAcceptsExactLegacyQwenProvider()
    {
        using var fixture = new Fixture();
        await SeedLegacyPublishedProviderAsync(fixture);

        var result = await fixture.Lifecycle.QuiesceAsync(fixture.Install, LocalAiQuiesceReason.Teardown);

        Assert.True(result.Success, result.Detail);
        Assert.Null(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRecoveryPreservesRouteForReconciliationAfterSchemaOrReadbackFailure(bool failReadback)
    {
        using var fixture = new Fixture();
        await SeedLegacyPublishedProviderAsync(fixture);
        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        fixture.Rpc.FailSchema = !failReadback;
        if (failReadback)
        {
            fixture.Rpc.ReadConfig = _ =>
            {
                if (fixture.Rpc.Writes > 0)
                {
                    fixture.Rpc.ReadConfig = null;
                    throw new IOException("Readback connection interrupted.");
                }
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                { hash = fixture.Rpc.Revision.ToString(), config = fixture.Rpc.Config, valid = true }));
            };
        }

        var failed = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.False(failed.Success);
        Assert.True(failed.PreserveEndpoint);
        Assert.Equal(1, fixture.Rpc.Verifications);
        Assert.Equal(failReadback ? 1 : 0, fixture.Rpc.Writes);
        Assert.False(fixture.Store.Load()!.Pending);
        Assert.Equal(fixture.Rpc.Revision.ToString(), fixture.Store.Load()!.ConfigHash);
        string provider = fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]!.ToJsonString();
        Assert.Equal(failReadback, LocalAiGatewayProviderDefinition.MatchesProviderJson(
            provider, fixture.Install, fixture.Lifecycle.GetApiKey()));
        Assert.Equal(fixture.Model,
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());

        fixture.Rpc.FailSchema = false;
        Assert.True((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        Assert.Equal(1, fixture.Rpc.Writes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)] // two concurrent writes win both guarded attempts
    public async Task NativeMigrationUnconfirmedWriteRetainsRouteAndReceipt(bool persisted, bool staleTwice)
    {
        using var fixture = new Fixture();
        await SeedLegacyPublishedProviderAsync(fixture);
        await fixture.Lifecycle.PrepareStartAsync(fixture.Install, default);
        fixture.Rpc.RejectMutationBeforeDispatch = !persisted && !staleTwice;
        fixture.Rpc.LoseReply = persisted;
        if (staleTwice)
        {
            fixture.Rpc.ConcurrentWrites = 2;
            fixture.Rpc.ConcurrentWrite = config =>
                config["gateway"] = new JsonObject { ["nodes"] = new JsonObject { ["fileAccess"] = "policy" } };
        }

        var failed = await fixture.Lifecycle.PublishAsync(fixture.Install);

        Assert.False(failed.Success);
        Assert.True(failed.PreserveEndpoint);
        Assert.Equal(persisted ? 1 : 0, fixture.Rpc.Writes);
        Assert.Equal(persisted, fixture.Store.Load()!.Pending);
        Assert.NotNull(fixture.Rpc.Config["models"]!["providers"]!["llamacpp"]);
        Assert.Equal(fixture.Model,
            fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>());
    }

    private static async Task SeedLegacyPublishedProviderAsync(Fixture fixture)
    {
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        var provider = JsonNode.Parse(LocalAiGatewayProviderDefinition.BuildProviderJson(
            fixture.Install, fixture.Lifecycle.GetApiKey()!))!.AsObject();
        RemoveEffortMetadata(provider);
        fixture.Rpc.Config["models"]!["providers"]!["llamacpp"] = provider;
        fixture.Rpc.Config["agents"]!["defaults"]!["model"]!["primary"] = fixture.Model;
        fixture.Rpc.Config["agents"]!["defaults"]!["models"]![fixture.Model] = new JsonObject();
        fixture.Rpc.Revision++;
    }

    private static void RemoveEffortMetadata(JsonObject provider)
    {
        var model = ((JsonArray)provider["models"]!)[0]!.AsObject();
        var compat = model["compat"]!.AsObject();
        compat.Remove("supportsReasoningEffort");
        compat.Remove("supportedReasoningEfforts");
        compat.Remove("reasoningEffortMap");
        model.Remove("thinkingLevelMap");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory _directory = new();
        public LocalAiPaths Paths => new(_directory.Path);
        public string DirectoryPath => _directory.Path;
        public string BindingPath => Path.Combine(_directory.Path, "LocalAI", "gateway-binding.json");
        public LocalAiResolvedInstall Install { get; init; } = LocalAiOnboardingTests.Install();
        public string Model => LocalAiGatewayProviderDefinition.BuildPrimaryModel(Install);
        public RpcTransport Rpc { get; } = new();
        public LocalAiNativeBindingStore Store { get; }
        public LocalAiGatewayLifecycle Lifecycle { get; }
        public GatewayRegistry Registry { get; }
        public Fixture()
        {
            Registry = new(_directory.Path);
            Registry.AddOrUpdate(Record);
            Registry.SetActive(Record.Id);
            Store = new(new(_directory.Path));
            Lifecycle = CreateLifecycle();
            Lifecycle.Register(Record, Rpc);
        }
        public LocalAiGatewayLifecycle CreateLifecycle() => new(new(_directory.Path), _directory.Path,
            () => Registry, () => null, new ForbiddenWsl(), NullLogger.Instance);
        public SetupLocalAiHost CreateObservationHost()
        {
            var hardware = new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
                [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30,
                    DriverVersion: "615.0", CudaMajorVersion: 13, StableId: "GPU-test")], false);
            var host = new SetupLocalAiHost(
                () => throw new InvalidOperationException("No WSL inspection."),
                () => null, () => null, _ => Task.FromResult<LocalAiResolvedInstall?>(Install),
                (_, _) => Task.FromResult(true), _ => Task.FromResult(hardware),
                () => throw new InvalidOperationException("No publication."),
                nativeLifecycle: Lifecycle);
            host.ConfigureNative(Record, Rpc, _ => Task.CompletedTask);
            return host;
        }
        public void Dispose() => _directory.Dispose();
    }

    // Publishes with a lost reply after automatic intent was recorded, then returns the app as it starts again.
    private static async Task<RestartedApp> RestartAfterLostPublicationAsync(Fixture fixture)
    {
        await fixture.Lifecycle.PrepareAsync(fixture.Install, default);
        fixture.Rpc.LoseReply = true;
        Assert.False((await fixture.Lifecycle.PublishAsync(fixture.Install)).Success);
        fixture.Rpc.LoseReply = false;
        await fixture.Lifecycle.SetAutomaticRecoveryEnabledAsync(true);
        Assert.False(fixture.Store.Load()!.PendingLegacyProvider);
        return new(fixture);
    }

    // A fresh lifecycle over the same receipt, and a runtime that resumes as LlamaServerRuntimeService
    // does at this boundary: admission, the endpoint-cycle quiesce, a listener on the recovery port
    // (0 is a new automatic port), then publication. The admission ends before the resume returns.
    private sealed class RestartedApp
    {
        public RestartedApp(Fixture fixture)
        {
            Lifecycle = fixture.CreateLifecycle();
            Lifecycle.Register(Record, fixture.Rpc);
            ILocalAiEndpointLifecycle endpoint = Lifecycle;
            var install = fixture.Install;
            Runtime = new(LocalAiOnboardingTests.RuntimeSnapshot(install, LocalAiRuntimeState.Stopped))
            {
                OnStartAsync = async () =>
                {
                    using var admission = await endpoint.PrepareResumeAsync(install, default);
                    if (admission is null) return;
                    int port = Lifecycle.GetRecoveryPort(install) ?? 0;
                    bool healthy = (await endpoint.QuiesceAsync(install, LocalAiQuiesceReason.EndpointCycle)).Success;
                    if (healthy)
                    {
                        StartedPorts.Add(port);
                        healthy = (await endpoint.PublishAsync(install)).Success;
                    }
                    Runtime!.Snapshot = LocalAiOnboardingTests.RuntimeSnapshot(install,
                        healthy ? LocalAiRuntimeState.Healthy : LocalAiRuntimeState.Failed);
                },
            };
        }
        public LocalAiGatewayLifecycle Lifecycle { get; }
        public LocalAiOnboardingTests.FakeRuntime Runtime { get; }
        public List<int> StartedPorts { get; } = [];
    }

    private sealed class ForbiddenWsl : ILocalAiEndpointLifecycle
    {
        public Task<LocalAiEndpointLifecycleResult> QuiesceAsync(LocalAiResolvedInstall install,
            LocalAiQuiesceReason reason = LocalAiQuiesceReason.Teardown, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Native flow must never call WSL.");
        public Task<LocalAiEndpointLifecycleResult> PublishAsync(LocalAiResolvedInstall install,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Native flow must never call WSL.");
    }

    private sealed class CountingWsl : ILocalAiEndpointLifecycle
    {
        public int Calls { get; private set; }
        public Task<LocalAiEndpointLifecycleResult> QuiesceAsync(LocalAiResolvedInstall install,
            LocalAiQuiesceReason reason = LocalAiQuiesceReason.Teardown, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(LocalAiEndpointLifecycleResult.Ok()); }
        public Task<LocalAiEndpointLifecycleResult> PublishAsync(LocalAiResolvedInstall install,
            CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(LocalAiEndpointLifecycleResult.Ok()); }
    }

    private sealed class RpcTransport : IGatewayAiSetupTransport
    {
        public GatewayAiSetupRoute Route { get; set; } = new(Record.Id, "main", "page-authority",
            GatewayDashboardBinding.Capture(Record), new string('A', 64), "agent:main:main");
        public long Generation => 1;
        public bool IsConnected { get; set; } = true;
        public bool OfferDetectedModel { get; set; }
        public bool FailSchema { get; set; }
        public bool LegacySchema { get; set; }
        public Task? Admission { get; set; }
        public List<CancellationToken> MutationTokens { get; } = [];
        public IReadOnlyCollection<string> Methods => OfferDetectedModel
            ? ["config.get", "config.patch", "openclaw.setup.verify", "openclaw.setup.detect", "openclaw.setup.activate"]
            : FailSchema || LegacySchema
                ? ["config.get", "config.patch", "openclaw.setup.verify", "config.schema"]
                : ["config.get", "config.patch", "openclaw.setup.verify"];
        public IReadOnlyCollection<string> OperatorScopes => ["operator.admin"];
        public JsonObject Config { get; } = JsonNode.Parse("""
            {"models":{"providers":{}},"agents":{"defaults":{"model":{"primary":"cloud/model"},"models":{"cloud/model":{"alias":"keep"}}}}}
            """)!.AsObject();
        public int Revision { get; set; }
        public int Writes { get; private set; }
        public bool LoseReply { get; set; }
        public bool VerificationSucceeds { get; set; } = true;
        public bool ChangeDuringVerification { get; set; }
        public int Verifications { get; private set; }
        public bool RejectMutationBeforeDispatch { get; set; }
        public bool ConflictAtDispatch { get; set; }
        public int ConcurrentWrites { get; set; }
        public Action<JsonObject>? ConcurrentWrite { get; set; }
        public int Rejections { get; private set; }
        public List<(string Raw, bool Rejected)> Patches { get; } = [];
        public Func<CancellationToken, Task<JsonElement>>? ReadConfig { get; set; }
        public Func<CancellationToken, Task<JsonElement>>? VerifyResponse { get; set; }
        public Func<Task>? MutationPause { get; set; }
        public List<int> MutationTimeouts { get; } = [];
        public Task<JsonElement> RequestMutationAsync(string method, object parameters, int timeoutMs,
            CancellationToken ct, Action? beforeDispatch = null)
        {
            ct.ThrowIfCancellationRequested();
            MutationTimeouts.Add(timeoutMs);
            MutationTokens.Add(ct);
            if (RejectMutationBeforeDispatch) throw new InvalidOperationException("Admission failed before dispatch.");
            if (Admission is { } admission)
                return AdmitThenRequestAsync(admission, method, parameters, timeoutMs, ct, beforeDispatch);
            beforeDispatch?.Invoke();
            return MutationPause is { } pause ? FinishPausedMutationAsync(pause, method, parameters, timeoutMs) :
                RequestAsync(method, parameters, timeoutMs, CancellationToken.None);
        }
        private async Task<JsonElement> AdmitThenRequestAsync(Task admission, string method, object parameters,
            int timeoutMs, CancellationToken ct, Action? beforeDispatch)
        {
            await admission;
            ct.ThrowIfCancellationRequested();
            beforeDispatch?.Invoke();
            return await RequestAsync(method, parameters, timeoutMs, CancellationToken.None);
        }
        private async Task<JsonElement> FinishPausedMutationAsync(Func<Task> pause, string method, object parameters, int timeoutMs)
        {
            await pause();
            return await RequestAsync(method, parameters, timeoutMs, CancellationToken.None);
        }
        public Task<JsonElement> RequestAsync(string method, object parameters, int timeoutMs, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (method == "config.schema" && LegacySchema)
                return Task.FromResult(JsonSerializer.SerializeToElement(new { schema = new { } }));
            if (method == "config.schema")
                throw new IOException("Schema connection interrupted.");
            if (method == "config.get" && ReadConfig is { } readConfig) return readConfig(ct);
            if (method == "openclaw.setup.detect" && OfferDetectedModel)
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    candidates = new[] { new { kind = "existing-model", label = "Existing Local AI",
                        modelRef = Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>() } },
                    manualProviders = Array.Empty<object>(), workspace = "test", setupComplete = true,
                    configuredModel = Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>(),
                }));
            if (method == "openclaw.setup.activate" && OfferDetectedModel)
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    ok = true,
                    modelRef = Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>(),
                    gatewayRestartRequired = false,
                }));
            if (method == "openclaw.setup.verify")
            {
                Verifications++;
                if (VerifyResponse is { } verify) return verify(ct);
                if (ChangeDuringVerification) Revision++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    ok = VerificationSucceeds,
                    modelRef = Config["agents"]!["defaults"]!["model"]!["primary"]!.GetValue<string>(),
                    latencyMs = 1, status = "unavailable", error = "Simulated inference failure.",
                }));
            }
            if (method == "config.patch")
            {
                var payload = JsonSerializer.SerializeToElement(parameters);
                if (ConflictAtDispatch) Revision++;
                Patches.Add((payload.GetProperty("raw").GetString()!, ConcurrentWrites > 0));
                if (ConcurrentWrites > 0)
                {
                    // Another writer lands first; the Gateway then refuses this stale base, writing nothing.
                    ConcurrentWrites--;
                    ConcurrentWrite?.Invoke(Config);
                    Revision++;
                    Rejections++;
                    throw GatewayRequestErrors.Create(
                        "config changed since last load; re-run config.get and retry", "INVALID_REQUEST", null);
                }
                if (payload.GetProperty("baseHash").GetString() != Revision.ToString())
                    throw new InvalidOperationException("Configuration hash conflict.");
                Assert.Equal(Revision.ToString(), payload.GetProperty("baseHash").GetString());
                Merge(Config, JsonNode.Parse(payload.GetProperty("raw").GetString()!)!.AsObject());
                Revision++;
                Writes++;
                if (LoseReply) throw new IOException("Simulated lost reply after persistence.");
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { hash = Revision.ToString(), config = Config, valid = true }));
        }
        private static void Merge(JsonObject target, JsonObject patch)
        {
            foreach (var pair in patch)
            {
                if (pair.Value is null) target.Remove(pair.Key);
                else if (pair.Value is JsonObject child && target[pair.Key] is JsonObject existing) Merge(existing, child);
                else target[pair.Key] = pair.Value.DeepClone();
            }
        }
    }
}
