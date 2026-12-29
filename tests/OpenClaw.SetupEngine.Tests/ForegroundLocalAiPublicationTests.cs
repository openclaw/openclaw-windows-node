// Exercises Setup's foreground Use through the real runtime, lifecycle and WSL provider.
// Run: dotnet test tests\OpenClaw.SetupEngine.Tests --filter FullyQualifiedName~ForegroundLocalAiPublicationTests
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenClaw.Connection;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using OpenClawTray.Services;

namespace OpenClaw.SetupEngine.Tests;

public sealed class ForegroundLocalAiPublicationTests
{
    [Theory]
    [InlineData("selection")]
    [InlineData("owner")]
    [InlineData("loopback-owner")]
    [InlineData("loopback-selection")]
    [InlineData("listener")]
    [InlineData("during-validation")]
    [InlineData("after-write")]
    [InlineData("cancel")]
    [InlineData("loopback-stable")]
    [InlineData("stable")]
    [InlineData("automatic")]
    public async Task Startup_PublishesOnlyForTheAdmittedForegroundTarget(string change)
    {
        using var directory = new TempDirectory();
        var paths = new LocalAiPaths(directory.Path);
        var store = await PrepareInstallAsync(paths, directory.Path);
        var registry = new GatewayRegistry(directory.Path);
        var address = change.StartsWith("loopback", StringComparison.Ordinal)
            ? "ws://127.0.0.1:18889" : "wss://gateway.tailnet.ts.net";
        registry.AddOrUpdate(new() { Id = "local", IsLocal = true, SetupManagedDistroName = "Managed", Url = address });
        registry.AddOrUpdate(new() { Id = "remote", Url = "wss://remote.example" });
        registry.SetActive("local");
        registry.Save();
        var port = 18889;
        var resolver = new LocalAiSetupRouteResolver(() => registry, directory.Path, directory.Path, "Managed",
            (_, _) => new(true, "local", address, true, true, true, "Managed", true, 0, []),
            (_, _, _, _) => Task.FromResult<int?>(port), activeSetup: new SetupConfig());
        var gateway = new GatewayCommands();
        var provider = new LocalAiGatewayProviderCoordinator(gateway, NullLogger.Instance);
        var lifecycle = new LocalAiGatewayLifecycle(paths, directory.Path, () => registry, () => null,
            provider, NullLogger.Instance);
        var process = new PausedRouter();
        await using var runtime = new LlamaServerRuntimeService(
            new() { Paths = paths, EndpointLifecycle = lifecycle, ResolveChildProcessPath = path => path },
            NullLogger.Instance, process, process, process, process);
        var host = new SetupLocalAiHost(() => resolver.ResolveAsync(), () => registry, () => runtime,
            ct => store.LoadAsync(ct), (_, _) => Task.FromResult(true),
            _ => Task.FromResult(new HostHardwareInfo(Architecture.X64, 128L << 30, 100L << 30,
                [new(GpuVendor.Nvidia, "Test GPU", 96L << 30, 80L << 30, DriverVersion: "615.0",
                    CudaMajorVersion: 13, StableId: "GPU-test")], false)), () => provider, nativeLifecycle: lifecycle);
        var selected = await host.ObserveAsync(default);
        Assert.True(selected.CanUse);
        var use = new LocalAiOnboardingUse(host);
        using var cancel = new CancellationTokenSource();
        Task starting = change == "automatic" ? runtime.ResumeAsync() : use.UseAsync(selected, cancel.Token);
        if (await Task.WhenAny(process.Probing.Task, starting) == starting)
        {
            await starting;
            Assert.Fail($"Did not reach the startup probe: {runtime.Snapshot.Detail}");
        }
        int before = gateway.Restarts;
        if (change is "selection" or "loopback-selection" or "automatic")
        {
            registry.SetActive("remote");
            registry.Save();
        }
        if (change is "owner" or "loopback-owner")
        {
            var disk = new GatewayRegistry(directory.Path);
            disk.Load();
            disk.AddOrUpdate(disk.GetActive()! with { SetupManagedDistroName = "AnotherDistro" });
            disk.Save();
        }
        if (change == "listener") port++;
        if (change == "during-validation") gateway.Validated = () => port++;
        if (change == "after-write") gateway.Applied = () => port++;
        if (change == "cancel") cancel.Cancel();
        process.Release.SetResult();

        var error = await Record.ExceptionAsync(() => starting);
        if (change == "cancel")
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.Equal(0, gateway.Writes);
            Assert.Equal(before + 1, gateway.Restarts);
            Assert.True(process.HasExited);
            Assert.False(runtime.Snapshot.GatewayRouteRequiresResolution);
            return;
        }
        if (change is "stable" or "loopback-stable" or "automatic")
        {
            Assert.Null(error);
            Assert.Equal(LocalAiRuntimeState.Healthy, runtime.Snapshot.State);
            Assert.Equal(1, gateway.Writes);
            Assert.Equal(before + 1, gateway.Restarts);
            await runtime.StopAsync();
            Assert.Empty(gateway.Settings);
            Assert.Equal(before + 2, gateway.Restarts);
            return;
        }
        Assert.Equal(change == "after-write" ? 1 : 0, gateway.Writes);
        Assert.Equal(before, gateway.Restarts);
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal("local", use.Expected?.GatewayId);
        Assert.True(runtime.Snapshot.GatewayRouteRequiresResolution);
        if (change == "after-write")
        {
            // A matching config on disk is not evidence that the Gateway adopted the write.
            var retry = await runtime.EnsureStartedAsync();
            Assert.NotEqual(LocalAiRuntimeState.Healthy, retry.State);
            Assert.True(retry.GatewayRouteRequiresResolution);
            Assert.NotEqual(LocalAiRuntimeState.Healthy, (await runtime.RestartAsync()).State);
            Assert.Equal(before, gateway.Restarts);
        }
        await runtime.StopAsync();
        Assert.Empty(gateway.Settings);
        Assert.Equal(before + 1, gateway.Restarts);
        if (change == "after-write")
        {
            gateway.Applied = null;
            Assert.Equal(LocalAiRuntimeState.Healthy, (await runtime.EnsureStartedAsync()).State);
            Assert.Equal(2, gateway.Writes);
        }
    }

    private static async Task<LocalAiManifestStore> PrepareInstallAsync(LocalAiPaths paths, string root)
    {
        var plan = LocalAiInstallRecoveryTests.CatalogPlan();
        var source = Assert.IsType<HuggingFaceRevisionSource>(plan.Model.Weights.Source);
        var cache = Path.Combine(root, "cache");
        Assert.True(HuggingFaceHubCache.TryGetSnapshotPaths(cache, source.RepositoryId, source.RevisionSha,
            plan.Model.Weights.RelativePath, out var model, out _, out var error), error);
        var manifest = LocalAiInstallRecoveryTests.CreateManifest(root, plan, "GPU-test") with
        {
            SchemaVersion = LocalAiInstallManifest.HubCacheReceiptSchemaVersion,
            ModelCacheRoot = cache, CachedModelPath = model,
        };
        var store = new LocalAiManifestStore(paths);
        await store.SaveAsync(manifest);
        var executable = store.ResolveAndValidate(manifest).ExecutablePath;
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllText(executable, "fixture");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(executable)!,
            LlamaRuntimeCatalog.ServerImplementationLibraryName), "fixture");
        File.WriteAllText(model, "fixture");
        return store;
    }

    private sealed class PausedRouter : ILlamaServerRuntimePlatform, ILocalAiManagedProcessHost,
        ILocalAiManagedProcess, ILlamaServerClient, OpenClaw.Connection.LocalAi.ILocalAiModelFileVerifier
    {
        public TaskCompletionSource Probing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => 4201;
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
        public bool HasExited { get; private set; } = true;
        public WindowsTcpListenerSnapshotResult CaptureListeners() => new(HasExited ? [] :
            [new(IPAddress.Loopback, 18803, ProcessId, "llama-server", null, StartedAtUtc.UtcDateTime)], true, true);
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => throw new InvalidOperationException();
        public Task<ILocalAiManagedProcess> StartProcessAsync(LocalAiProcessStartSpec spec,
            Action<LocalAiManagedProcessExit> exited, CancellationToken ct)
        {
            HasExited = false;
            return Task.FromResult<ILocalAiManagedProcess>(this);
        }
        public async Task<LlamaServerRouterProbeResult> ProbeManagedModelAsync(Uri endpoint, string modelAlias,
            string expectedModelPath, CancellationToken cancellationToken)
        {
            Probing.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(true, LocalAiModelAvailabilityState.Verified, expectedModelPath, null);
        }
        public Task<LocalAiVerifiedModelLease?> TryOpenAsync(string cacheRoot, string candidatePath,
            long expectedSizeBytes, Sha256Digest expectedSha256, CancellationToken ct) =>
            Task.FromResult<LocalAiVerifiedModelLease?>(new(new MemoryStream(), candidatePath));
        public Task StopAsync(TimeSpan timeout, CancellationToken ct) { HasExited = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class GatewayCommands : ILocalAiGatewayConfigurationTransport
    {
        public Dictionary<string, string> Settings { get; } = [];
        public int Writes { get; private set; }
        public int Restarts { get; private set; }
        public Action? Validated { get; set; }
        public Action? Applied { get; set; }
        private static Task<LocalAiGatewayCommandOutcome> Result(int exit = 0, string stdout = "", string stderr = "") =>
            Task.FromResult(new LocalAiGatewayCommandOutcome(new(exit, stdout, stderr, false, false), null));
        public Task<LocalAiGatewayCommandOutcome> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
        {
            if (args is ["gateway", "restart"]) Restarts++;
            else if (args is ["config", "unset", var key]) Settings.Remove(key);
            else if (args is ["config", "get", var path, "--json"])
                return Settings.TryGetValue(path, out var value) ? Result(stdout: value)
                    : Result(1, stderr: $"Config path not found: {path}");
            else throw new InvalidOperationException("Unexpected command.");
            return Result();
        }
        public Task<LocalAiGatewayCommandOutcome> ValidateBatchAsync(string batch, CancellationToken ct)
        {
            Validated?.Invoke();
            return Result();
        }
        public Task<LocalAiGatewayCommandOutcome> ApplyBatchAsync(string batch, CancellationToken ct)
        {
            Writes++;
            using var json = JsonDocument.Parse(batch);
            foreach (var entry in json.RootElement.EnumerateArray())
                Settings[entry.GetProperty("path").GetString()!] = entry.GetProperty("value").GetRawText();
            Applied?.Invoke();
            return Result();
        }
    }
}
