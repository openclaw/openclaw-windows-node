using OpenClaw.Connection;
using OpenClaw.Shared;
using OpenClawTray.Services;
using System.Text.Json;

namespace OpenClaw.Tray.Tests;

public sealed class OnboardingChatBootstrapperTests : IDisposable
{
    private const string CompletionTimeoutVariable = "OPENCLAW_TRAY_TEST_ONBOARDING_BOOTSTRAP_TIMEOUT_SECONDS";
    // Hang guard for the bootstrap send and its run completion. It is also the bootstrapper's
    // completion deadline, so keep it long: a loaded runner can delay test steps for seconds.
    private static readonly TimeSpan CompletionTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(CompletionTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);

    private readonly string _settingsDir;

    public OnboardingChatBootstrapperTests()
    {
        _settingsDir = Path.Combine(Directory.GetCurrentDirectory(), "test-artifacts", "bootstrapper-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_settingsDir);
    }

    public void Dispose()
    {
        // slopwatch-ignore: SW003 Test cleanup or fixture teardown is best-effort and must not hide the test outcome.
        try { Directory.Delete(_settingsDir, true); } catch { }
    }

    [Fact]
    public async Task BootstrapAsync_SendsOnceAndConsumesGate_OnCompletedRun()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-1", SessionKey = "agent:main:main" } };

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-1");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_ConsumesGate_WhenCompletionArrivesSynchronouslyDuringSend()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-sync", SessionKey = "agent:main:main" },
            FinalRunIdRaisedDuringSend = "run-sync"
        };

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_DoesNotConsumeGate_WhenSendFails()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { SendException = new InvalidOperationException("rejected") };

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(10));

        Assert.False(result);
        Assert.Equal(1, client.SendCount);
        Assert.False(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_ConsumesGate_WhenSendIsAcknowledgedButCompletionTimesOut()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-timeout" } };

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));

        Assert.False(result);
        Assert.Equal(1, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_TerminalSendFailure_LeavesTheGateForARetry()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-rejected", Status = "error", Error = "rejected" },
        };

        var first = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));
        var second = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));

        Assert.False(first);
        Assert.False(second);
        Assert.Equal(2, client.SendCount);
        Assert.False(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_AcknowledgedSend_DoesNotSendTheHelloAgain()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-timeout" } };

        var first = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));
        var second = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromMilliseconds(25));

        Assert.False(first);
        Assert.True(second);
        Assert.Equal(1, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SkipsPromptAndMarksBootstrapped_WhenRegistryHasExistingGatewayWithSharedToken()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListResponse = CreateAgentFilesList("SOUL.md")
        };

        var registryDir = Path.Combine(_settingsDir, "registry-existing");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-existing",
            Url = "ws://192.168.1.10:18789",
            SharedGatewayToken = "existing-shared-token"
        });

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromSeconds(5), registry: registry);

        Assert.True(result, "Should return true when existing gateway is detected.");
        Assert.Equal(0, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap, "Gate should be marked so the check doesn't repeat.");
    }

    [Fact]
    public async Task BootstrapAsync_SkipsInactiveCorruptIdentityAndUsesHealthyActiveGateway()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListResponse = CreateAgentFilesList("SOUL.md")
        };
        var registryDir = Path.Combine(_settingsDir, "registry-stale-corrupt");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "stale-corrupt",
            Url = "wss://stale.example.com"
        });
        var staleIdentityDir = registry.GetIdentityDirectory("stale-corrupt");
        Directory.CreateDirectory(staleIdentityDir);
        File.WriteAllText(Path.Combine(staleIdentityDir, "device-key-ed25519.json"), "{");
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "healthy-active",
            Url = "wss://healthy.example.com"
        });
        var healthyIdentity = new DeviceIdentity(registry.GetIdentityDirectory("healthy-active"));
        healthyIdentity.Initialize();
        healthyIdentity.StoreDeviceTokenForRole("operator", "healthy-device-token");
        registry.SetActive("healthy-active");

        var result = await OnboardingChatBootstrapper.BootstrapAsync(
            client,
            settings,
            TimeSpan.FromSeconds(5),
            registry: registry);

        Assert.True(result);
        Assert.Equal(0, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SkipsPromptAndMarksBootstrapped_WhenRegistryHasExistingGatewayWithBootstrapToken()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListResponse = CreateAgentFilesList("MEMORY.md")
        };

        var registryDir = Path.Combine(_settingsDir, "registry-bootstrap");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-bootstrap",
            Url = "ws://my-gateway:18789",
            BootstrapToken = "existing-bootstrap-token"
        });

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromSeconds(5), registry: registry);

        Assert.True(result);
        Assert.Equal(0, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_DoesNotSendPrompt_WhenExistingGatewayWorkspaceProbeTimesOut()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { IsConnectedToGateway = true };

        var registryDir = Path.Combine(_settingsDir, "registry-probe-timeout");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-existing-timeout",
            Url = "ws://192.168.1.10:18789",
            SharedGatewayToken = "existing-shared-token"
        });

        var result = await OnboardingChatBootstrapper.BootstrapAsync(
            client,
            settings,
            TimeSpan.FromSeconds(5),
            registry: registry,
            existingWorkspaceProbeTimeout: TimeSpan.FromMilliseconds(10));

        Assert.False(result);
        Assert.Equal(0, client.SendCount);
        Assert.False(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_DoesNotSendPrompt_WhenExistingGatewayWorkspaceProbeFails()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListException = new InvalidOperationException("agents.files.list unsupported")
        };

        var registryDir = Path.Combine(_settingsDir, "registry-probe-failure");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-existing-failure",
            Url = "ws://192.168.1.10:18789",
            SharedGatewayToken = "existing-shared-token"
        });

        var result = await OnboardingChatBootstrapper.BootstrapAsync(
            client,
            settings,
            TimeSpan.FromSeconds(5),
            registry: registry,
            existingWorkspaceProbeTimeout: TimeSpan.FromMilliseconds(10));

        Assert.False(result);
        Assert.Equal(0, client.SendCount);
        Assert.False(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_UsesSettingsInstanceDirectory_WhenCheckingExistingGatewayConnection()
    {
        var settings = new SettingsManager(_settingsDir) { GatewayUrl = "wss://remote.example.com:443" };
        var identity = new DeviceIdentity(_settingsDir);
        identity.Initialize();
        identity.StoreDeviceTokenForRole("operator", "operator-device-token");
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListResponse = CreateAgentFilesList("SOUL.md")
        };

        var registryDir = Path.Combine(_settingsDir, "registry-empty-with-legacy-token");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);

        var result = await OnboardingChatBootstrapper.BootstrapAsync(
            client,
            settings,
            TimeSpan.FromSeconds(5),
            registry: registry);

        Assert.True(result);
        Assert.Equal(0, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SendsBootstrapPrompt_WhenFreshSetupRegistryHasCredentialButWorkspaceIsEmpty()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-fresh-credentialed" },
            AgentFilesListResponse = CreateAgentFilesList()
        };

        var registryDir = Path.Combine(_settingsDir, "registry-fresh-credentialed");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-fresh",
            Url = "ws://localhost:18789",
            BootstrapToken = "fresh-bootstrap-token",
            IsLocal = true
        });

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout, registry: registry);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-fresh-credentialed");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SendsBootstrapPrompt_WhenGatewayReportsMarkerFilesMissing()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-missing-markers" },
            AgentFilesListResponse = JsonDocument.Parse("""
                {
                  "agentId": "main",
                  "files": [
                    {"name": "AGENTS.md", "missing": true, "expectedAbsent": false},
                    {"name": "SOUL.md", "missing": true, "expectedAbsent": true},
                    {"name": "USER.md", "missing": true, "expectedAbsent": true},
                    {"name": "BOOTSTRAP.md", "missing": true, "expectedAbsent": false},
                    {"name": "MEMORY.md", "missing": true, "expectedAbsent": true}
                  ]
                }
                """).RootElement.Clone()
        };

        var registryDir = Path.Combine(_settingsDir, "registry-missing-markers");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-missing",
            Url = "ws://127.0.0.1:19031",
            SharedGatewayToken = "proof-shared-token",
            IsLocal = false
        });

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout, registry: registry);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-missing-markers");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SkipsPrompt_WhenGatewayReportsMarkerFileNotMissing()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            IsConnectedToGateway = true,
            AgentFilesListResponse = JsonDocument.Parse("""
                {"agentId":"main","files":[{"name":"SOUL.md","missing":false}]}
                """).RootElement.Clone()
        };
        var registryDir = Path.Combine(_settingsDir, "registry-present-marker");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-present",
            Url = "ws://127.0.0.1:19031",
            SharedGatewayToken = "proof-shared-token"
        });

        var result = await OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromSeconds(5), registry: registry);

        Assert.True(result);
        Assert.Equal(0, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SendsBootstrapPrompt_WhenFreshSetupWorkspaceOnlyHasSeedSoulFile()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-fresh-seed-soul" },
            AgentFilesListResponse = CreateAgentFilesList("soul.md")
        };

        var registryDir = Path.Combine(_settingsDir, "registry-fresh-seed-soul");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-fresh-seed",
            Url = "ws://localhost:18789",
            BootstrapToken = "fresh-bootstrap-token",
            IsLocal = true
        });

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout, registry: registry);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-fresh-seed-soul");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_IgnoresOtherAgentFileList_WhenCheckingForExistingWorkspace()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-main-empty" },
            FinalRunIdRaisedDuringSend = "run-main-empty",
            AgentFilesListResponses =
            [
                CreateAgentFilesListForAgent("sidecar", "SOUL.md"),
                CreateAgentFilesList()
            ]
        };

        var registryDir = Path.Combine(_settingsDir, "registry-agent-filter");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-filter",
            Url = "ws://localhost:18789",
            BootstrapToken = "fresh-bootstrap-token",
            IsLocal = true
        });

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, TimeSpan.FromSeconds(5), registry: registry);
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SendsBootstrapPrompt_WhenRegistryIsEmptyAndGatewayIsNew()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-new" } };

        var registryDir = Path.Combine(_settingsDir, "registry-empty");
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        // Registry has no records — this is a true first-run scenario.

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout, registry: registry);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-new");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.Equal(OnboardingChatBootstrapper.Message, client.LastMessage);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_SendsBootstrapPrompt_WhenNoRegistryProvided()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-noregistry" } };

        var task = OnboardingChatBootstrapper.BootstrapAsync(client, settings, CompletionTimeout);
        // Raise the completion once the hatching send is observed, not after a fixed delay: a loaded
        // runner can hold this test's continuation past the bootstrapper's completion deadline.
        await client.Sent.Task.WaitAsync(CompletionTimeout);
        Assert.False(task.IsCompleted);
        client.RaiseFinalAssistant("run-noregistry");
        var result = await task;

        Assert.True(result);
        Assert.Equal(1, client.SendCount);
        Assert.True(settings.HasInjectedFirstRunBootstrap);
    }

    [Fact]
    public async Task BootstrapAsync_ReportsCompletion_WhenItArrivesBeforeTheExpiredWaitResumes()
    {
        // A completion that is already recorded when the wait resumes must win over the deadline.
        // On a busy thread pool the deadline timer can resume the wait before the queued
        // completion continuation runs; the queued context reproduces that ordering exactly.
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-late-resume" } };
        var context = new QueuedSynchronizationContext();
        using var stop = new CancellationTokenSource();

        var task = StartUnder(context, () => OnboardingChatBootstrapper.BootstrapAsync(
            client, settings, ShortDeadline, stop.Token));
        try
        {
            await WaitForHeldResumeAsync(context, task);
            client.RaiseFinalAssistant("run-late-resume");
            context.Drain();

            Assert.True(await task.WaitAsync(CompletionTimeout));
            Assert.Equal(1, client.SendCount);
        }
        finally
        {
            await FinishSuspendedBootstrapAsync(context, task, stop);
        }
    }

    [Fact]
    public async Task BootstrapAsync_UsesWorkspaceList_WhenItArrivesBeforeTheExpiredProbeResumes()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient
        {
            Result = new ChatSendResult { RunId = "run-late-probe" },
            FinalRunIdRaisedDuringSend = "run-late-probe",
        };
        var registry = CreateFreshCredentialRegistry("registry-late-probe");
        var context = new QueuedSynchronizationContext();
        using var stop = new CancellationTokenSource();

        var task = StartUnder(context, () => OnboardingChatBootstrapper.BootstrapAsync(
            client, settings, CompletionTimeout, stop.Token, registry, existingWorkspaceProbeTimeout: ShortDeadline));
        try
        {
            await WaitForHeldResumeAsync(context, task);
            client.RaiseAgentFilesList(CreateAgentFilesList());
            context.Drain();

            Assert.True(await task.WaitAsync(CompletionTimeout));
            Assert.Equal(1, client.SendCount);
        }
        finally
        {
            await FinishSuspendedBootstrapAsync(context, task, stop);
        }
    }

    [Fact]
    public async Task BootstrapAsync_DoesNotSendPrompt_WhenWorkspaceListArrivesAfterCancellation()
    {
        var settings = new SettingsManager(_settingsDir);
        var client = new FakeOperatorGatewayClient { Result = new ChatSendResult { RunId = "run-cancelled-probe" } };
        var registry = CreateFreshCredentialRegistry("registry-cancelled-probe");
        var context = new QueuedSynchronizationContext();
        using var stop = new CancellationTokenSource();

        var task = StartUnder(context, () => OnboardingChatBootstrapper.BootstrapAsync(
            client, settings, CompletionTimeout, stop.Token, registry, existingWorkspaceProbeTimeout: CompletionTimeout));
        try
        {
            Assert.False(task.IsCompleted);
            stop.Cancel();
            await WaitForHeldResumeAsync(context, task);
            client.RaiseAgentFilesList(CreateAgentFilesList());
            context.Drain();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(CompletionTimeout));
            Assert.Equal(0, client.SendCount);
            Assert.False(settings.HasInjectedFirstRunBootstrap);
        }
        finally
        {
            await FinishSuspendedBootstrapAsync(context, task, stop);
        }
    }

    // Long enough for the synchronous fake path (including the settings save) to reach its wait.
    private static readonly TimeSpan ShortDeadline = TimeSpan.FromSeconds(2);

    private GatewayRegistry CreateFreshCredentialRegistry(string name)
    {
        var registryDir = Path.Combine(_settingsDir, name);
        Directory.CreateDirectory(registryDir);
        var registry = new GatewayRegistry(registryDir);
        registry.AddOrUpdate(new GatewayRecord
        {
            Id = "gw-" + name,
            Url = "ws://localhost:18789",
            BootstrapToken = "fresh-bootstrap-token",
            IsLocal = true
        });
        return registry;
    }

    private static Task<T> StartUnder<T>(SynchronizationContext context, Func<Task<T>> start)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            return start();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static async Task WaitForHeldResumeAsync(QueuedSynchronizationContext context, Task task)
    {
        var posted = context.WaitForPostAsync(CompletionTimeout);
        await Task.WhenAny(posted, task);
        Assert.False(task.IsCompleted, "Bootstrap finished before its wait resumed; its deadline expired before the wait started.");
        Assert.True(await posted, "Bootstrap's wait did not resume.");
    }

    // Finishes a bootstrap a failed assertion left suspended, so its static in-flight gate is released.
    private static async Task FinishSuspendedBootstrapAsync(QueuedSynchronizationContext context, Task task, CancellationTokenSource stop)
    {
        stop.Cancel();
        context.Drain();
        while (!task.IsCompleted && await context.WaitForPostAsync(CompletionTimeout))
            context.Drain();
        if (task.IsFaulted)
            _ = task.Exception;
    }

    // Holds posted continuations until the test drains them, so the test decides when a wait resumes.
    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        private readonly SemaphoreSlim _posted = new(0);

        public Task<bool> WaitForPostAsync(TimeSpan timeout) => _posted.WaitAsync(timeout);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Enqueue((callback, state));
            _posted.Release();
        }

        public void Drain()
        {
            while (_callbacks.TryDequeue(out var callback))
                callback.Callback(callback.State);
        }
    }
    private static JsonElement CreateAgentFilesList(params string[] fileNames)
        => CreateAgentFilesListForAgent("main", fileNames);

    private static JsonElement CreateAgentFilesListForAgent(string agentId, params string[] fileNames)
    {
        var files = string.Join(
            ",",
            fileNames.Select(name => $$"""{"name":{{JsonSerializer.Serialize(name)}},"exists":true}"""));
        return JsonDocument.Parse($$"""{"agentId":{{JsonSerializer.Serialize(agentId)}},"files":[{{files}}]}""").RootElement.Clone();
    }

#pragma warning disable CS0067
    private sealed class FakeOperatorGatewayClient : IOperatorGatewayClient
    {
        public int SendCount { get; private set; }
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? LastMessage { get; private set; }
        public Exception? SendException { get; init; }
        public ChatSendResult Result { get; init; } = new();
        public string? FinalRunIdRaisedDuringSend { get; init; }
        public bool IsConnectedToGateway { get; init; } = true;
        public JsonElement? AgentFilesListResponse { get; init; }
        public IReadOnlyList<JsonElement>? AgentFilesListResponses { get; init; }
        public Exception? AgentFilesListException { get; init; }
        public string? OperatorDeviceId => "operator";
        public IReadOnlyList<string> GrantedOperatorScopes => Array.Empty<string>();
        public string? MainSessionKey { get; init; } = "main";
        public bool HasHandshakeSnapshot { get; init; } = true;

        public event EventHandler<OpenClawNotification>? NotificationReceived;
        public event EventHandler<AgentActivity>? ActivityChanged;
        public event EventHandler<ChannelHealth[]>? ChannelHealthUpdated;
        public event EventHandler<SessionInfo[]>? SessionsUpdated;
        public event EventHandler<GatewayUsageInfo>? UsageUpdated;
        public event EventHandler<GatewayUsageStatusInfo>? UsageStatusUpdated;
        public event EventHandler<GatewayCostUsageInfo>? UsageCostUpdated;
        public event EventHandler<GatewayNodeInfo[]>? NodesUpdated;
        public event EventHandler<SessionsPreviewPayloadInfo>? SessionPreviewUpdated;
        public event EventHandler<SessionCommandResult>? SessionCommandCompleted;
        public event EventHandler<GatewaySelfInfo>? GatewaySelfUpdated;
        public event EventHandler<JsonElement>? CronListUpdated;
        public event EventHandler<JsonElement>? CronStatusUpdated;
        public event EventHandler<JsonElement>? CronRunsUpdated;
        public event EventHandler<JsonElement>? ConfigUpdated;
        public event EventHandler<JsonElement>? ConfigSchemaUpdated;
        public event EventHandler<AgentEventInfo>? AgentEventReceived;
        public event EventHandler<PairingListInfo>? NodePairListUpdated;
        public event EventHandler<DevicePairingListInfo>? DevicePairListUpdated;
        public event EventHandler<ModelsListInfo>? ModelsListUpdated;
        public event EventHandler<PresenceEntry[]>? PresenceUpdated;
        public event EventHandler<JsonElement>? AgentsListUpdated;
        public event EventHandler<JsonElement>? AgentFilesListUpdated;
        public event EventHandler<JsonElement>? AgentFileContentUpdated;
        public event EventHandler<AgentEventInfo>? ChatEventReceived;
        public event EventHandler<ConnectionStatus>? StatusChanged;
        public event EventHandler<string>? AuthenticationFailed;
        public event EventHandler<DeviceTokenReceivedEventArgs>? DeviceTokenReceived;
        public event EventHandler? HandshakeSucceeded;

        public Task SendChatMessageAsync(string message, string? sessionKey = null) => SendChatMessageForRunAsync(message, sessionKey);

        public Task<ChatHistoryInfo> RequestChatHistoryAsync(string? sessionKey = null, int timeoutMs = 15000) =>
            Task.FromResult(new ChatHistoryInfo { SessionKey = sessionKey ?? "" });

        public Task<ChatSendResult> SendChatMessageForRunAsync(string message, string? sessionKey = null)
        {
            SendCount++;
            LastMessage = message;
            Sent.TrySetResult();
            if (SendException != null) throw SendException;
            if (!string.IsNullOrWhiteSpace(FinalRunIdRaisedDuringSend))
                RaiseFinalAssistant(FinalRunIdRaisedDuringSend);
            return Task.FromResult(Result);
        }

        public void RaiseAgentFilesList(JsonElement payload) => AgentFilesListUpdated?.Invoke(this, payload.Clone());

        public void RaiseFinalAssistant(string runId)
        {
            using var doc = JsonDocument.Parse("""{"state":"final"}""");
            ChatEventReceived?.Invoke(this, new AgentEventInfo
            {
                RunId = runId,
                Stream = "assistant",
                Data = doc.RootElement.Clone()
            });
        }

        public void SetUserRules(IReadOnlyList<UserNotificationRule>? rules) { }
        public void SetPreferStructuredCategories(bool value) { }
        public Task CheckHealthAsync() => Task.CompletedTask;
        public Task RequestSessionsAsync(string? agentId = null) => Task.CompletedTask;
        public Task RequestUsageAsync() => Task.CompletedTask;
        public Task RequestNodesAsync() => Task.CompletedTask;
        public Task RequestUsageStatusAsync() => Task.CompletedTask;
        public Task RequestUsageCostAsync(int days = 30) => Task.CompletedTask;
        public Task RequestSessionPreviewAsync(string[] keys, int limit = 12, int maxChars = 240) => Task.CompletedTask;
        public Task<bool> PatchSessionAsync(string key, string? model = null, string? thinkingLevel = null, string? verboseLevel = null) => Task.FromResult(false);
        public Task<bool> ResetSessionAsync(string key) => Task.FromResult(false);
        public Task<bool> DeleteSessionAsync(string key, bool deleteTranscript = true) => Task.FromResult(false);
        public Task<bool> CompactSessionAsync(string key, int maxLines = 400) => Task.FromResult(false);
        public Task RequestCronListAsync() => Task.CompletedTask;
        public Task RequestCronStatusAsync() => Task.CompletedTask;
        public Task<bool> RunCronJobAsync(string jobId, bool force = true) => Task.FromResult(false);
        public Task<CronRunRequestResult> RunCronJobDetailedAsync(string jobId, bool force = true, int timeoutMs = 12000) =>
            Task.FromResult(CronRunRequestResult.NotAccepted("not implemented"));
        public Task<bool> RemoveCronJobAsync(string jobId) => Task.FromResult(false);
        // Stubbed for interface compliance — not exercised by these tests.
        public Task<bool> AddCronJobAsync(object jobDefinition) => Task.FromResult(false);
        public Task<bool> UpdateCronJobAsync(string id, object patch) => Task.FromResult(false);
        public Task RequestCronRunsAsync(string? id = null, int limit = 20, int offset = 0) => Task.CompletedTask;
        public Task<bool> UpdateSkillAsync(string skillId) => Task.FromResult(false);
        public Task RequestConfigAsync() => Task.CompletedTask;
        public Task RequestConfigSchemaAsync() => Task.CompletedTask;
        public Task<bool> SetConfigAsync(string path, object value) => Task.FromResult(false);
        public Task<bool> PatchConfigAsync(JsonElement fullConfig, string? baseHash) => Task.FromResult(false);
        public Task<ConfigPatchResult> PatchConfigDetailedAsync(JsonElement fullConfig, string? baseHash, int timeoutMs = 15000, IReadOnlyList<string>? replacePaths = null, bool requireReplacePaths = false) =>
            Task.FromResult(new ConfigPatchResult { Ok = false, Error = "stub" });
        public Task RequestAgentsListAsync() => Task.CompletedTask;
        public Task RequestAgentFilesListAsync(string agentId = "main")
        {
            if (AgentFilesListException is not null)
                throw AgentFilesListException;

            if (AgentFilesListResponses is { Count: > 0 })
            {
                foreach (var listedResponse in AgentFilesListResponses)
                {
                    AgentFilesListUpdated?.Invoke(this, listedResponse.Clone());
                }
                return Task.CompletedTask;
            }

            if (AgentFilesListResponse is { } response)
                AgentFilesListUpdated?.Invoke(this, response.Clone());
            return Task.CompletedTask;
        }
        public Task RequestAgentFileGetAsync(string agentId, string name) => Task.CompletedTask;
        public Task RequestModelsListAsync() => Task.CompletedTask;
        public Task RequestNodePairListAsync() => Task.CompletedTask;
        public Task<bool> NodePairApproveAsync(string requestId) => Task.FromResult(false);
        public Task<bool> NodePairRejectAsync(string requestId) => Task.FromResult(false);
        public Task<NodeForgetResult> NodePairRemoveAsync(string nodeId) =>
            Task.FromResult(new NodeForgetResult(false, "stub"));
        public Task<NodeRenameResult> NodeRenameAsync(string nodeId, string displayName) =>
            Task.FromResult(new NodeRenameResult(false, ErrorMessage: "stub"));
        public Task RequestDevicePairListAsync() => Task.CompletedTask;
        public Task<bool> DevicePairApproveAsync(string requestId) => Task.FromResult(false);
        public Task<bool> DevicePairRejectAsync(string requestId) => Task.FromResult(false);
        public Task<JsonElement> SendWizardRequestAsync(string method, object? parameters = null, int timeoutMs = 30000) => Task.FromResult(default(JsonElement));
    }
#pragma warning restore CS0067
}
