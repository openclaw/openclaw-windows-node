using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Catalog;
using OpenClaw.TestSupport;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenClaw.SetupEngine.Tests;

public sealed class LocalAiGatewayUninstallTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_ProbesPhysicalModelPathWithoutChangingReceipt(bool endpointHealthy)
    {
        using var temp = new TempDirectory("local-ai-recovery-path-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path);
        string physicalModelPath = temp.Combine("physical", "model.gguf");
        using var client = new RecordingRecoveryClient { IsHealthy = endpointHealthy };
        using var cancellation = new CancellationTokenSource();

        bool healthy = await PreserveLocalAiRecoveryGatewayStep.ProbeOriginalEndpointAsync(
            original, cancellation.Token, client, path =>
            {
                Assert.Equal(original.ModelPath, path);
                return physicalModelPath;
            });

        Assert.Equal(endpointHealthy, healthy);
        Assert.Equal(physicalModelPath, client.ExpectedModelPath);
        Assert.Equal(original.Endpoint, client.Endpoint);
        Assert.Equal(original.Manifest.ModelAlias, client.ModelAlias);
        Assert.Equal(cancellation.Token, client.CancellationToken);
        LocalAiResolvedInstall saved = (await new LocalAiManifestStore(new LocalAiPaths(temp.Path)).LoadAsync())!;
        Assert.Equal(original.ModelPath, saved.ModelPath);
        Assert.Equal(JsonSerializer.Serialize(original.Manifest), JsonSerializer.Serialize(saved.Manifest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_ResolutionFailureDoesNotProbeLogicalPath(bool accessDenied)
    {
        using var temp = new TempDirectory("local-ai-recovery-path-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path);
        using var client = new RecordingRecoveryClient();

        bool healthy = await PreserveLocalAiRecoveryGatewayStep.ProbeOriginalEndpointAsync(
            original, CancellationToken.None, client, _ => accessDenied
                ? throw new UnauthorizedAccessException("Cannot open model path.")
                : throw new IOException("Cannot resolve model path."));

        Assert.False(healthy);
        Assert.Null(client.Endpoint);
    }

    [Fact]
    public async Task Recovery_NoOriginalEndpointDoesNotResolveOrProbe()
    {
        using var temp = new TempDirectory("local-ai-recovery-path-");
        LocalAiResolvedInstall original = (await SaveManifestAsync(temp.Path)) with { Endpoint = null };
        using var client = new RecordingRecoveryClient();

        bool healthy = await PreserveLocalAiRecoveryGatewayStep.ProbeOriginalEndpointAsync(
            original, CancellationToken.None, client,
            _ => throw new InvalidOperationException("No model path should be resolved."));

        Assert.True(healthy);
        Assert.Null(client.Endpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_CancellationDoesNotResolveOrProbe(bool hasEndpoint)
    {
        using var temp = new TempDirectory("local-ai-recovery-path-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path);
        if (!hasEndpoint)
            original = original with { Endpoint = null };
        using var client = new RecordingRecoveryClient();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PreserveLocalAiRecoveryGatewayStep.ProbeOriginalEndpointAsync(
                original, cancellation.Token, client,
                _ => throw new InvalidOperationException("No model path should be resolved.")));

        Assert.Null(client.Endpoint);
    }

    private sealed class RecordingRecoveryClient : ILlamaServerClient
    {
        public bool IsHealthy { get; init; } = true;
        public string? ExpectedModelPath { get; private set; }
        public Uri? Endpoint { get; private set; }
        public string? ModelAlias { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<LlamaServerRouterProbeResult> ProbeManagedModelAsync(
            Uri endpoint, string modelAlias, string expectedModelPath, CancellationToken cancellationToken = default)
        {
            Endpoint = endpoint;
            ModelAlias = modelAlias;
            ExpectedModelPath = expectedModelPath;
            CancellationToken = cancellationToken;
            return Task.FromResult(new LlamaServerRouterProbeResult(
                IsHealthy, LocalAiModelAvailabilityState.Verified, expectedModelPath, null));
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task Repair_RollbackRestoresFallbackAfterRetainedEndpointCycle()
    {
        using var temp = new TempDirectory("local-ai-gateway-repair-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string managedPrimary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(providerJson: null, managedPrimary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.LocalAiResolvedInstall = install;
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());

        StepResult result = await new ConfigureLocalAiGatewayStep()
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.Equal(LocalAiGatewayProviderDefinition.BuildProviderJson(install), commands.ProviderJson);
        Assert.Equal(managedPrimary, commands.PrimaryJson);
        Assert.Empty(commands.ValidatedBatches);
        LocalAiResolvedInstall repaired = (await new LocalAiManifestStore(new LocalAiPaths(temp.Path)).LoadAsync())!;
        Assert.Equal("openai/gpt-5", repaired.Manifest.GatewayFallbackModel);

        await new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Equal(JsonSerializer.Serialize("openai/gpt-5"), commands.PrimaryJson);
    }

    [Fact]
    public async Task Repair_RollbackUnsetsPrimaryAfterRetainedEndpointCycleWithoutFallback()
    {
        using var temp = new TempDirectory("local-ai-gateway-repair-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string managedPrimary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(providerJson: null, managedPrimary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.LocalAiResolvedInstall = install;
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);
        await step.RollbackAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.Null(commands.ProviderJson);
        Assert.Null(commands.PrimaryJson);
    }

    public static TheoryData<string> NonSchemaValidationReports => new()
    {
        "",
        "not json",
        """{"ok":false,"checks":{"schema":true},"errors":[{"kind":"resolvability","message":"secret ref unresolved"}]}""",
        """{"ok":false,"checks":{"schema":true},"errors":[{"kind":"schema","message":"x"},{"kind":"missing-path","message":"y"}]}""",
        // Gateway 2026.11.12 when the batch file cannot be read: kind "schema", but the schema check never ran.
        """{"ok":false,"operations":0,"inputModes":[],"checks":{"schema":false,"resolvability":false,"resolvabilityComplete":false},"errors":[{"kind":"schema","message":"--batch-file not found: /tmp/batch.json | ENOENT"}]}""",
        """{"ok":false,"errors":[{"kind":"schema","message":"x"}]}""",
        """{"ok":true,"checks":{"schema":true},"errors":[{"kind":"schema","message":"x"}]}""",
        """{"ok":false,"checks":{"schema":true},"errors":[]}""",
        """{"ok":false,"checks":{"schema":true},"errors":[{"kind":"\uD800","message":"x"}]}""",
        // A schema-only report larger than the parser accepts.
        "{\"ok\":false,\"checks\":{\"schema\":true},\"errors\":[{\"kind\":\"schema\",\"message\":\"" + new string('x', 70_000) + "\"}]}",
    };

    [Theory]
    [MemberData(nameof(NonSchemaValidationReports))]
    public async Task Configure_FailedNonSchemaValidationDoesNotFallBackToLegacyShape(string validationStdout)
    {
        using var temp = new TempDirectory("local-ai-gateway-transient-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        var commands = new GatewayStateCommandRunner(providerJson: null, primaryJson: null)
        {
            FailConfiguredBatchOnce = true,
            FailValidationWithStdout = validationStdout,
        };
        SetupContext context = CreateContext(temp.Path, commands);
        context.LocalAiResolvedInstall = install;
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());

        StepResult result = await new ConfigureLocalAiGatewayStep().ExecuteAsync(context, CancellationToken.None);

        // A transient or non-schema failure on a compatible Gateway must not strip the
        // effort metadata: setup fails (and can be retried) instead of writing the legacy shape.
        Assert.Equal(StepOutcome.Failed, result.Outcome);
        Assert.Single(commands.ValidatedBatches);
        Assert.Null(commands.ProviderJson);
    }

    [Fact]
    public async Task Configure_TimedOutValidationDoesNotFallBackToLegacyShape()
    {
        using var temp = new TempDirectory("local-ai-gateway-timeout-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        var commands = new GatewayStateCommandRunner(providerJson: null, primaryJson: null)
        {
            RejectEffortMetadata = true,
            ValidationTimesOut = true,
        };
        SetupContext context = CreateContext(temp.Path, commands);
        context.LocalAiResolvedInstall = install;
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());

        StepResult result = await new ConfigureLocalAiGatewayStep().ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Failed, result.Outcome);
        Assert.Single(commands.ValidatedBatches);
        Assert.Null(commands.ProviderJson);
    }

    public static TheoryData<string> ValidationStdoutPrefixes => new()
    {
        "",
        "│\n◇  Config warnings ──╮\n│  - plugins.entries.x: plugin not found: x  │\n├──╯\n",
        // A note and then a JSON console log line ahead of the report.
        "note\n{\"time\":\"2026-12-01T10:00:00Z\",\"subsystem\":\"plugins\",\"message\":\"loaded\"}\n",
        // Long notes ahead of the report do not count toward the report size limit.
        new string('w', 70_000) + "\n",
    };

    [Theory]
    [MemberData(nameof(ValidationStdoutPrefixes))]
    public async Task Configure_GatewayRejectingEffortMetadataPublishesAndRollsBackLegacyShape(string validationStdoutPrefix)
    {
        using var temp = new TempDirectory("local-ai-gateway-legacy-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string managedPrimary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(providerJson: null, managedPrimary)
        {
            RejectEffortMetadata = true,
            ValidationStdoutPrefix = validationStdoutPrefix,
        };
        SetupContext context = CreateContext(temp.Path, commands);
        context.LocalAiResolvedInstall = install;
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);

        // Gateway 2026.6.1-2026.6.4 rejects thinkingLevelMap: setup keeps the pre-effort route.
        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.Contains("thinkingLevelMap", Assert.Single(commands.ValidatedBatches), StringComparison.Ordinal);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesLegacyProviderJson(commands.ProviderJson!, install));
        Assert.False(LocalAiGatewayProviderDefinition.MatchesProviderJson(commands.ProviderJson!, install));
        Assert.Equal(managedPrimary, commands.PrimaryJson);

        await step.RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Equal(JsonSerializer.Serialize("openai/gpt-5"), commands.PrimaryJson);
    }

    [Fact]
    public async Task FreshProcessUninstall_RemovesExactManagedProviderAndPrimary()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string provider = LocalAiGatewayProviderDefinition.BuildProviderJson(install);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        await new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Null(commands.PrimaryJson);
        Assert.Contains(commands.WslCalls, command =>
            command.Contains("LOCAL_AI_GATEWAY_UNSET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreshProcessUninstall_RemovesExactLegacyQwenProvider()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string provider = LegacyProviderJson(install);
        string primary = JsonSerializer.Serialize(LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        Assert.True(LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(provider, install));
        Assert.False(LocalAiGatewayProviderDefinition.MatchesProviderJson(provider, install));
        await new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Null(commands.PrimaryJson);
    }

    [Fact]
    public async Task FreshProcessUninstall_PreservesEditedLegacyQwenProvider()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        var edited = JsonNode.Parse(LegacyProviderJson(install))!.AsObject();
        edited["baseUrl"] = "http://127.0.0.1:49999/v1";
        string provider = edited.ToJsonString();
        string primary = JsonSerializer.Serialize(LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        Assert.False(LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(provider, install));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None));

        Assert.Equal(provider, commands.ProviderJson);
        Assert.Equal(primary, commands.PrimaryJson);
    }

    [Fact]
    public async Task FreshProcessUninstall_AcceptsCliRedactedManagedApiKey()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string provider = LocalAiGatewayProviderDefinition.BuildProviderJson(install).Replace(
            "\"api\":\"openai-completions\",\"apiKey\":\"llama-local\"",
            $"\"apiKey\":\"{LocalAiGatewayProviderDefinition.CliRedactedApiKey}\",\"api\":\"openai-completions\"",
            StringComparison.Ordinal);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        await new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Null(commands.PrimaryJson);
    }

    [Fact]
    public async Task FreshProcessUninstall_RestoresRecordedFallbackPrimary()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string provider = LocalAiGatewayProviderDefinition.BuildProviderJson(install);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        await new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None);

        Assert.Null(commands.ProviderJson);
        Assert.Equal(JsonSerializer.Serialize("openai/gpt-5"), commands.PrimaryJson);
        Assert.Contains(commands.WslCalls, command =>
            command.Contains("LOCAL_AI_PRIMARY_RESTORED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreshProcessUninstall_PreservesDriftAndFailsClosed()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string expectedProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(install);
        string driftedProvider = expectedProvider.Replace(
            "http://127.0.0.1:28765/v1",
            "http://127.0.0.1:39876/v1",
            StringComparison.Ordinal);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(driftedProvider, primary);
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None));

        Assert.Contains("preserving", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(driftedProvider, commands.ProviderJson);
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.DoesNotContain(commands.WslCalls, command =>
            command.Contains("LOCAL_AI_GATEWAY_UNSET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreshProcessUninstall_PreservesStateWhenSnapshotFails()
    {
        using var temp = new TempDirectory("local-ai-gateway-uninstall-");
        LocalAiResolvedInstall install = await SaveManifestAsync(temp.Path);
        string provider = LocalAiGatewayProviderDefinition.BuildProviderJson(install);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        var commands = new GatewayStateCommandRunner(provider, primary) { FailCapture = true };
        SetupContext context = CreateContext(temp.Path, commands);
        context.IsUninstalling = true;

        await Assert.ThrowsAsync<IOException>(() =>
            new ConfigureLocalAiGatewayStep().RollbackAsync(context, CancellationToken.None));

        Assert.Equal(provider, commands.ProviderJson);
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.DoesNotContain(commands.WslCalls, command =>
            command.Contains("LOCAL_AI_GATEWAY_UNSET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recovery_ReplacesExactManagedProviderAfterAutomaticPortChanges()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.True(context.LocalAiRecoveryProviderTransition);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            context.LocalAiResolvedInstall));
        Assert.Equal(primary, commands.PrimaryJson);
    }

    [Fact]
    public async Task Recovery_ExactLegacyQwenProviderCanTransitionToReplacement()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string legacy = LegacyProviderJson(original);
        string primary = JsonSerializer.Serialize(LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(legacy, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        var replacementManifest = original.Manifest with { Endpoint = "http://127.0.0.1:39876/v1" };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);

        StepResult result = await new ConfigureLocalAiGatewayStep().ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.True(context.LocalAiRecoveryProviderTransition);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!, context.LocalAiResolvedInstall));
        Assert.Equal(primary, commands.PrimaryJson);
    }

    [Fact]
    public async Task Recovery_PreservesProviderThatMatchesNeitherEndpoint()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path);
        string driftedProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original)
            .Replace(
                "http://127.0.0.1:28765/v1",
                "http://127.0.0.1:45555/v1",
                StringComparison.Ordinal);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(driftedProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        context.LocalAiResolvedInstall = new LocalAiResolvedInstall(
            replacementManifest,
            original.ExecutablePath,
            original.ModelPath,
            new Uri(replacementManifest.Endpoint!));

        StepResult result = await new ConfigureLocalAiGatewayStep()
            .ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Failed, result.Outcome);
        Assert.Equal(driftedProvider, commands.ProviderJson);
        Assert.Equal(primary, commands.PrimaryJson);
    }

    [Fact]
    public async Task Recovery_RollbackRestoresExactLegacyShapeWithoutReplayingRedactedCredential()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        var prior = JsonNode.Parse(LegacyProviderJson(original))!.AsObject();
        prior["apiKey"] = LocalAiGatewayProviderDefinition.CliRedactedApiKey;
        string originalProvider = prior.ToJsonString();
        string primary = JsonSerializer.Serialize(LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        var replacementManifest = original.Manifest with { Endpoint = "http://127.0.0.1:39876/v1" };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult configured = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.Equal(StepOutcome.Success, configured.Outcome);
        await step.RollbackAsync(context, CancellationToken.None);

        Assert.True(context.LocalAiRecoveryReceiptRollbackAllowed);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesLegacyProviderJson(commands.ProviderJson!, original));
        Assert.False(LocalAiGatewayProviderDefinition.MatchesProviderJson(commands.ProviderJson!, original));
        Assert.Equal("llama-local", JsonNode.Parse(commands.ProviderJson!)!["apiKey"]!.GetValue<string>());
        Assert.Equal(primary, commands.PrimaryJson);
    }

    [Fact]
    public async Task Recovery_RollbackRestoresOriginalProviderAndReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);
        await step.RollbackAsync(context, CancellationToken.None);
        await new PreserveLocalAiRecoveryGatewayStep(
                (_, _) => Task.FromResult(StepResult.Ok("not needed")),
                (_, _) => Task.FromResult(true))
            .RollbackAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            original));
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
    }

    [Fact]
    public async Task Recovery_RollbackPreservesEndpointCycleManagedPrimary()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string managedPrimary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(providerJson: null, managedPrimary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);
        await step.RollbackAsync(context, CancellationToken.None);
        await new PreserveLocalAiRecoveryGatewayStep(
                (_, _) => Task.FromResult(StepResult.Ok("not needed")),
                (_, _) => Task.FromResult(true))
            .RollbackAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Success, result.Outcome);
        Assert.Null(commands.ProviderJson);
        Assert.Equal(managedPrimary, commands.PrimaryJson);
        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
    }

    [Fact]
    public async Task Recovery_FailedProviderSwitchRestoresOriginalReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary)
        {
            FailConfiguredBatchOnce = true,
        };
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult result = await step.ExecuteAsync(context, CancellationToken.None);
        await step.RollbackAsync(context, CancellationToken.None);
        await new PreserveLocalAiRecoveryGatewayStep(
                (_, _) => Task.FromResult(StepResult.Ok("not needed")),
                (_, _) => Task.FromResult(true))
            .RollbackAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Failed, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            original));
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
    }

    [Fact]
    public async Task Recovery_FailureBeforeProviderConfigurationRestoresOriginalReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        var commands = new GatewayStateCommandRunner(
            providerJson: null,
            primaryJson: JsonSerializer.Serialize("openai/gpt-5"));
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        context.LocalAiRecoveryProviderTransition = true;
        context.LocalAiGatewayPriorState = new(
            ProviderExisted: false,
            ProviderJson: null,
            PrimaryModelExisted: true,
            PrimaryModelJson: JsonSerializer.Serialize("openai/gpt-5"));
        var step = new PreserveLocalAiRecoveryGatewayStep(
            (_, _) => Task.FromResult(StepResult.Ok("not needed")),
            (_, _) => Task.FromResult(true));

        await step.RollbackAsync(context, CancellationToken.None);

        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.Equal(original.Endpoint, context.LocalAiResolvedInstall!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
        Assert.Null(context.LocalAiGatewayPriorState);
    }

    [Fact]
    public async Task Recovery_RetryPreservesOriginalProviderRollbackBaseline()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary)
        {
            LoseConfiguredAcknowledgementOnce = true,
        };
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var step = new ConfigureLocalAiGatewayStep();

        StepResult first = await step.ExecuteAsync(context, CancellationToken.None);
        StepResult second = await step.ExecuteAsync(context, CancellationToken.None);
        await step.RollbackAsync(context, CancellationToken.None);
        await new PreserveLocalAiRecoveryGatewayStep(
                (_, _) => Task.FromResult(StepResult.Ok("not needed")),
                (_, _) => Task.FromResult(true))
            .RollbackAsync(context, CancellationToken.None);

        Assert.Equal(StepOutcome.Failed, first.Outcome);
        Assert.Equal(StepOutcome.Success, second.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            original));
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
    }

    [Fact]
    public async Task Recovery_FailedProviderCompensationKeepsReplacementReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.Config.RollbackOnFailure = true;
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var configure = new ConfigureLocalAiGatewayStep();
        StepResult configured = await configure.ExecuteAsync(context, CancellationToken.None);
        commands.FailRestoreBatchOnce = true;
        var pipeline = new SetupPipeline(
        [
            new PreserveLocalAiRecoveryGatewayStep((_, _) =>
                Task.FromResult(StepResult.Ok("not needed"))),
            new DelegatingRollbackStep("configured", configure.RollbackAsync),
            new DelegatingRollbackStep(
                "fail",
                (_, _) => Task.CompletedTask,
                (_, _) => Task.FromResult(StepResult.Fail("forced failure"))),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.Equal(StepOutcome.Success, configured.Outcome);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            context.LocalAiResolvedInstall));
        Assert.Equal(new Uri(replacementManifest.Endpoint!), (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
        Assert.False(context.LocalAiRecoveryReceiptRollbackAllowed);
    }

    [Fact]
    public async Task Recovery_LostRollbackAcknowledgementRestoresOriginalReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.Config.RollbackOnFailure = true;
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var configure = new ConfigureLocalAiGatewayStep();
        StepResult configured = await configure.ExecuteAsync(context, CancellationToken.None);
        commands.LoseRestoreAcknowledgementOnce = true;
        var pipeline = new SetupPipeline(
        [
            new PreserveLocalAiRecoveryGatewayStep(
                (_, _) => Task.FromResult(StepResult.Ok("not needed")),
                (_, _) => Task.FromResult(true)),
            new DelegatingRollbackStep("configured", configure.RollbackAsync),
            new DelegatingRollbackStep(
                "fail",
                (_, _) => Task.CompletedTask,
                (_, _) => Task.FromResult(StepResult.Fail("forced failure"))),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.Equal(StepOutcome.Success, configured.Outcome);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            original));
        Assert.Equal(primary, commands.PrimaryJson);
        Assert.Equal(original.Endpoint, (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
        Assert.False(context.LocalAiRecoveryReceiptRollbackAllowed);
    }

    [Fact]
    public async Task Recovery_RollbackCancellationKeepsReplacementReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string originalProvider = LocalAiGatewayProviderDefinition.BuildProviderJson(original);
        string primary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(original));
        var commands = new GatewayStateCommandRunner(originalProvider, primary);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.Config.RollbackOnFailure = true;
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var configure = new ConfigureLocalAiGatewayStep();
        StepResult configured = await configure.ExecuteAsync(context, CancellationToken.None);
        commands.ThrowOnNextCapture = true;
        var pipeline = new SetupPipeline(
        [
            new PreserveLocalAiRecoveryGatewayStep((_, _) =>
                Task.FromResult(StepResult.Ok("not needed"))),
            new DelegatingRollbackStep("configured", configure.RollbackAsync),
            new DelegatingRollbackStep(
                "fail",
                (_, _) => Task.CompletedTask,
                (_, _) => Task.FromResult(StepResult.Fail("forced failure"))),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.Equal(StepOutcome.Success, configured.Outcome);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            context.LocalAiResolvedInstall));
        Assert.Equal(new Uri(replacementManifest.Endpoint!), (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
        Assert.False(context.LocalAiRecoveryReceiptRollbackAllowed);
    }

    [Fact]
    public async Task Recovery_ProviderCreationRollbackCancellationKeepsReplacementReceipt()
    {
        using var temp = new TempDirectory("local-ai-gateway-recovery-");
        LocalAiResolvedInstall original = await SaveManifestAsync(temp.Path, "openai/gpt-5");
        string fallback = JsonSerializer.Serialize("openai/gpt-5");
        var commands = new GatewayStateCommandRunner(providerJson: null, primaryJson: fallback);
        SetupContext context = CreateRecoveryContext(temp.Path, commands);
        context.Config.RollbackOnFailure = true;
        context.LocalAiRecoveryOriginalInstall = original;
        context.LocalAiRecoveryReceiptRollbackAllowed = true;
        LocalAiInstallManifest replacementManifest = original.Manifest with
        {
            Endpoint = "http://127.0.0.1:39876/v1",
        };
        var store = new LocalAiManifestStore(new LocalAiPaths(temp.Path));
        await store.SaveAsync(replacementManifest);
        context.LocalAiResolvedInstall = store.ResolveAndValidate(replacementManifest);
        var configure = new ConfigureLocalAiGatewayStep();
        StepResult configured = await configure.ExecuteAsync(context, CancellationToken.None);
        commands.ThrowOnNextCapture = true;
        var pipeline = new SetupPipeline(
        [
            new PreserveLocalAiRecoveryGatewayStep((_, _) =>
                Task.FromResult(StepResult.Ok("not needed"))),
            new DelegatingRollbackStep("configured", configure.RollbackAsync),
            new DelegatingRollbackStep(
                "fail",
                (_, _) => Task.CompletedTask,
                (_, _) => Task.FromResult(StepResult.Fail("forced failure"))),
        ]);

        PipelineResult result = await pipeline.RunAsync(context);

        Assert.Equal(StepOutcome.Success, configured.Outcome);
        Assert.Equal(PipelineOutcome.Failed, result.Outcome);
        Assert.True(LocalAiGatewayProviderDefinition.MatchesProviderJson(
            commands.ProviderJson!,
            context.LocalAiResolvedInstall));
        Assert.Equal(new Uri(replacementManifest.Endpoint!), (await store.LoadAsync())!.Endpoint);
        Assert.False(context.LocalAiRecoveryProviderTransition);
        Assert.False(context.LocalAiRecoveryReceiptRollbackAllowed);
    }

    private static string LegacyProviderJson(LocalAiResolvedInstall install)
    {
        var provider = JsonNode.Parse(LocalAiGatewayProviderDefinition.BuildProviderJson(install))!.AsObject();
        var model = ((JsonArray)provider["models"]!)[0]!.AsObject();
        var compat = model["compat"]!.AsObject();
        compat.Remove("supportsReasoningEffort");
        compat.Remove("supportedReasoningEfforts");
        compat.Remove("reasoningEffortMap");
        model.Remove("thinkingLevelMap");
        return provider.ToJsonString();
    }

    private static SetupContext CreateContext(string localDataDirectory, ICommandRunner commands)
    {
        var config = new SetupConfig { LocalAi = new LocalAiConfig { Enabled = true } };
        var logger = new SetupLogger(filePath: null);
        return new SetupContext(
            config,
            logger,
            new TransactionJournal(filePath: null),
            commands,
            CancellationToken.None,
            localDataDir: localDataDirectory);
    }

    private static SetupContext CreateRecoveryContext(
        string localDataDirectory,
        ICommandRunner commands)
    {
        SetupContext context = CreateContext(localDataDirectory, commands);
        context.Config.LocalAi.Enabled = true;
        context.Config.LocalAiRecoveryGatewayId = "gateway-id";
        context.DistroName = "OpenClawGateway";
        context.LocalAiEligibility = LocalInferenceEligibility.Evaluate(CreateSparkHardware());
        return context;
    }

    private static HostHardwareInfo CreateSparkHardware() => new(
        Architecture.Arm64,
        128L * 1024 * 1024 * 1024,
        100L * 1024 * 1024 * 1024,
        [
            new GpuInfo(
                GpuVendor.Nvidia,
                "NVIDIA RTX Spark N1X (6144-core Blackwell RTX GPU)",
                GpuVisibleMemoryBytes: 48L * 1024 * 1024 * 1024,
                FreeGpuVisibleMemoryBytes: 40L * 1024 * 1024 * 1024,
                DriverVersion: "616.00",
                CudaMajorVersion: 13,
                StableId: "GPU-SPARK"),
        ],
        VulkanAvailable: false);

    private static async Task<LocalAiResolvedInstall> SaveManifestAsync(
        string localDataDirectory,
        string? fallbackModel = null)
    {
        var paths = new LocalAiPaths(localDataDirectory);
        const string revision = "5bc3e238d916f48a861bac2f8a1990a0e9b7e98d";
        var manifest = new LocalAiInstallManifest
        {
            EngineVersion = "b10488",
            Architecture = "arm64",
            HardwareProfileId = "rtx-spark-n1x",
            RuntimeId = "b10488-cuda13-arm64",
            ModelCatalogId = LocalModelCatalog.Qwen35BModelId,
            SelectedGpuId = "GPU-SPARK",
            ExecutablePath = Path.Combine("engines", "llama-b10488", "llama-server.exe"),
            RuntimeAssets =
            [
                new LocalAiAssetReceipt
                {
                    FileName = "llama-runtime.zip",
                    SourceUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b10488/llama-runtime.zip",
                    SizeBytes = 1,
                    Sha256 = new string('a', 64),
                },
            ],
            ModelPath = Path.Combine("models", "Qwen3.6-35B-A3B-UD-Q4_K_M.gguf"),
            ModelId = $"unsloth/Qwen3.6-35B-A3B-MTP-GGUF@{revision}",
            ModelAlias = LocalModelCatalog.Qwen35BModelId,
            ModelAsset = new LocalAiAssetReceipt
            {
                FileName = "Qwen3.6-35B-A3B-UD-Q4_K_M.gguf",
                SourceUrl = $"https://huggingface.co/unsloth/Qwen3.6-35B-A3B-MTP-GGUF/resolve/{revision}/Qwen3.6-35B-A3B-UD-Q4_K_M.gguf?download=true",
                SizeBytes = 1,
                Sha256 = new string('b', 64),
            },
            RequestedPort = 0,
            Endpoint = "http://127.0.0.1:28765/v1",
            GatewayFallbackModel = fallbackModel,
            ContextLength = LocalModelCatalog.NativeContextTokens,
        };
        var store = new LocalAiManifestStore(paths);
        await store.SaveAsync(manifest);
        return (await store.LoadAsync())!;
    }

    private sealed class GatewayStateCommandRunner(
        string? providerJson,
        string? primaryJson) : ICommandRunner
    {
        private const string ProviderMarker = "OPENCLAW_LOCAL_AI_PROVIDER_B64=";
        private const string PrimaryMarker = "OPENCLAW_LOCAL_AI_PRIMARY_B64=";

        public string? ProviderJson { get; private set; } = providerJson;
        public string? PrimaryJson { get; private set; } = primaryJson;
        public bool FailCapture { get; init; }
        public bool FailConfiguredBatchOnce { get; set; }
        public bool LoseConfiguredAcknowledgementOnce { get; set; }
        public bool FailRestoreBatchOnce { get; set; }
        public bool LoseRestoreAcknowledgementOnce { get; set; }
        public bool ThrowOnNextCapture { get; set; }
        // Stdout of `openclaw config set --batch-file ... --dry-run --json` on Gateway 2026.6.1 for
        // the effort batch, with the line endings CommandRunner produces on Windows.
        private static readonly string SchemaRejectionJson = """
            {
              "ok": false,
              "operations": 1,
              "configPath": "~/.openclaw/openclaw.json",
              "inputModes": [
                "json"
              ],
              "checks": {
                "schema": true,
                "resolvability": true,
                "resolvabilityComplete": true
              },
              "refsChecked": 0,
              "skippedExecRefs": 0,
              "errors": [
                {
                  "kind": "schema",
                  "message": "- models.providers.llamacpp.models.0: Unrecognized key: \"thinkingLevelMap\""
                }
              ]
            }

            """.ReplaceLineEndings("\r\n");

        /// <summary>Models Gateway 2026.6.1-2026.6.4, whose model schema has no thinkingLevelMap.</summary>
        public bool RejectEffortMetadata { get; init; }
        public List<string> ValidatedBatches { get; } = [];
        /// <summary>Stdout of a failed validation-only dry-run that is not a schema rejection.</summary>
        public string? FailValidationWithStdout { get; init; }
        /// <summary>Text an older CLI prints before the JSON report, such as a config warnings note.</summary>
        public string ValidationStdoutPrefix { get; init; } = "";
        /// <summary>The validation-only dry-run times out after printing a schema rejection.</summary>
        public bool ValidationTimesOut { get; init; }
        public List<string> WslCalls { get; } = [];

        public Task<CommandResult> RunAsync(
            string executable,
            string[] arguments,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            string? stdinInput = null,
            CancellationToken ct = default,
            Stream? stdinStream = null) => throw new NotSupportedException();

        public Task<CommandResult> RunInWslAsync(
            string distroName,
            string command,
            TimeSpan timeout,
            IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken ct = default,
            string? user = null,
            bool inputViaStdin = false)
        {
            ct.ThrowIfCancellationRequested();
            WslCalls.Add(command);
            if (environment is not null && environment.Count == 1)
            {
                if (FailRestoreBatchOnce &&
                    command.Contains("LOCAL_AI_GATEWAY_RESTORED", StringComparison.Ordinal))
                {
                    FailRestoreBatchOnce = false;
                    return Task.FromResult(new CommandResult(
                        1,
                        "",
                        "gateway rollback failed",
                        TimeSpan.Zero,
                        TimedOut: false));
                }
                if (FailConfiguredBatchOnce &&
                    command.Contains("LOCAL_AI_GATEWAY_CONFIGURED", StringComparison.Ordinal))
                {
                    FailConfiguredBatchOnce = false;
                    return Task.FromResult(new CommandResult(
                        1,
                        "",
                        "gateway configuration failed",
                        TimeSpan.Zero,
                        TimedOut: false));
                }
                string encoded = Assert.Single(environment).Value;
                string batch = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                bool rejected = RejectEffortMetadata &&
                    batch.Contains("thinkingLevelMap", StringComparison.Ordinal);
                if (command.Contains("LOCAL_AI_GATEWAY_VALIDATED", StringComparison.Ordinal))
                {
                    ValidatedBatches.Add(batch);
                    Assert.Contains("OPENCLAW_SUPPRESS_NOTES=1 openclaw config set", command, StringComparison.Ordinal);
                    Assert.Contains("--dry-run --json", command, StringComparison.Ordinal);
                    if (ValidationTimesOut)
                        return Task.FromResult(new CommandResult(1, SchemaRejectionJson, "", TimeSpan.Zero, TimedOut: true));
                    if (FailValidationWithStdout is not null)
                        return Task.FromResult(new CommandResult(1, FailValidationWithStdout, "", TimeSpan.Zero, TimedOut: false));
                    return Task.FromResult(rejected
                        ? new CommandResult(1, ValidationStdoutPrefix + SchemaRejectionJson, "", TimeSpan.Zero, TimedOut: false)
                        : new CommandResult(0, "LOCAL_AI_GATEWAY_VALIDATED", "", TimeSpan.Zero, TimedOut: false));
                }
                if (rejected)
                {
                    // The dry-run before the write fails, so nothing is written.
                    return Task.FromResult(new CommandResult(
                        1, "", "Unrecognized key: \"thinkingLevelMap\"", TimeSpan.Zero, TimedOut: false));
                }
                using JsonDocument document = JsonDocument.Parse(batch);
                foreach (JsonElement operation in document.RootElement.EnumerateArray())
                {
                    string path = operation.GetProperty("path").GetString()!;
                    string value = operation.GetProperty("value").GetRawText();
                    if (path == LocalAiGatewayProviderDefinition.ProviderPath)
                        ProviderJson = value;
                    else if (path == LocalAiGatewayProviderDefinition.PrimaryModelPath)
                        PrimaryJson = value;
                }
                if (LoseRestoreAcknowledgementOnce &&
                    command.Contains("LOCAL_AI_GATEWAY_RESTORED", StringComparison.Ordinal))
                {
                    LoseRestoreAcknowledgementOnce = false;
                    return Task.FromResult(new CommandResult(
                        1,
                        "",
                        "gateway rollback acknowledgement lost",
                        TimeSpan.Zero,
                        TimedOut: false));
                }
                if (LoseConfiguredAcknowledgementOnce &&
                    command.Contains("LOCAL_AI_GATEWAY_CONFIGURED", StringComparison.Ordinal))
                {
                    LoseConfiguredAcknowledgementOnce = false;
                    return Task.FromResult(new CommandResult(
                        1,
                        "",
                        "gateway configuration acknowledgement lost",
                        TimeSpan.Zero,
                        TimedOut: false));
                }
                string marker =
                    command.Contains("LOCAL_AI_GATEWAY_CONFIGURED", StringComparison.Ordinal)
                        ? "LOCAL_AI_GATEWAY_CONFIGURED"
                        : command.Contains("LOCAL_AI_GATEWAY_RESTORED", StringComparison.Ordinal)
                            ? "LOCAL_AI_GATEWAY_RESTORED"
                            : "LOCAL_AI_PRIMARY_RESTORED";
                return Task.FromResult(new CommandResult(
                    0,
                    marker,
                    "",
                    TimeSpan.Zero,
                    TimedOut: false));
            }
            if (command.Contains("LOCAL_AI_GATEWAY_UNSET", StringComparison.Ordinal) ||
                command.Contains("openclaw config unset", StringComparison.Ordinal))
            {
                if (command.Contains(LocalAiGatewayProviderDefinition.PrimaryModelPath, StringComparison.Ordinal))
                    PrimaryJson = null;
                if (command.Contains(LocalAiGatewayProviderDefinition.ProviderPath, StringComparison.Ordinal))
                    ProviderJson = null;
                return Task.FromResult(new CommandResult(
                    0,
                    "LOCAL_AI_GATEWAY_UNSET",
                    "",
                    TimeSpan.Zero,
                    TimedOut: false));
            }
            if (ThrowOnNextCapture)
            {
                ThrowOnNextCapture = false;
                throw new OperationCanceledException(ct);
            }
            if (FailCapture)
            {
                return Task.FromResult(new CommandResult(
                    1,
                    "",
                    "openclaw config get failed",
                    TimeSpan.Zero,
                    TimedOut: false));
            }

            string stdout =
                ProviderMarker + EncodeOrMissing(ProviderJson) + Environment.NewLine +
                PrimaryMarker + EncodeOrMissing(PrimaryJson) + Environment.NewLine;
            return Task.FromResult(new CommandResult(0, stdout, "", TimeSpan.Zero, TimedOut: false));
        }

        private static string EncodeOrMissing(string? value) => value is null
            ? "MISSING"
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private sealed class DelegatingRollbackStep(
        string id,
        Func<SetupContext, CancellationToken, Task> rollback,
        Func<SetupContext, CancellationToken, Task<StepResult>>? execute = null) : SetupStep
    {
        public override string Id => id;
        public override string DisplayName => id;
        public override bool CanRetry => false;

        public override Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct) =>
            execute?.Invoke(ctx, ct) ?? Task.FromResult(StepResult.Ok());

        public override Task RollbackAsync(SetupContext ctx, CancellationToken ct) =>
            rollback(ctx, ct);
    }
}
