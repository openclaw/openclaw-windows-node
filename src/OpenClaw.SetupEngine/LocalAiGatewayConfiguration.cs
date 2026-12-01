using System.Text;
using System.Text.Json;
using OpenClaw.Connection.LocalAi;
using OpenClaw.Shared;

namespace OpenClaw.SetupEngine;

internal sealed record LocalAiGatewayPriorState(
    bool ProviderExisted,
    string? ProviderJson,
    bool PrimaryModelExisted,
    string? PrimaryModelJson);

internal static class LocalAiGatewayConfigBuilder
{
    internal const string ProviderPath = LocalAiGatewayProviderDefinition.ProviderPath;
    internal const string PrimaryModelPath = LocalAiGatewayProviderDefinition.PrimaryModelPath;

    public static string BuildBatchJson(SetupContext context, bool legacy = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var install = context.LocalAiResolvedInstall
            ?? throw new InvalidOperationException("The Local AI install receipt is required.");
        _ = context.LocalAiEligibility?.Plan
            ?? throw new InvalidOperationException("The qualified Local AI plan is required.");
        using JsonDocument provider = JsonDocument.Parse(legacy
            ? LocalAiGatewayProviderDefinition.BuildLegacyProviderJson(install)
            : LocalAiGatewayProviderDefinition.BuildProviderJson(install));
        object[] operations =
        [
            new { path = ProviderPath, value = (object)provider.RootElement.Clone() },
            new { path = PrimaryModelPath, value = (object)LocalAiGatewayProviderDefinition.BuildPrimaryModel(install) },
        ];
        return JsonSerializer.Serialize(operations);
    }

    public static string BuildRestoreBatchJson(LocalAiGatewayPriorState prior)
    {
        ArgumentNullException.ThrowIfNull(prior);
        var operations = new List<object>(1);
        // Setup accepts a pre-existing provider only when it already matches the
        // managed definition. Do not replay its CLI-redacted API key on rollback.
        // The exact current provider is retained below when it existed beforehand.
        if (prior.PrimaryModelExisted)
        {
            using JsonDocument primary = JsonDocument.Parse(prior.PrimaryModelJson!);
            operations.Add(new { path = PrimaryModelPath, value = (object)primary.RootElement.Clone() });
        }
        return JsonSerializer.Serialize(operations);
    }

    public static string ExpectedPrimaryModel(SetupContext context) =>
        LocalAiGatewayProviderDefinition.BuildPrimaryModel(
            context.LocalAiResolvedInstall
                ?? throw new InvalidOperationException("The Local AI install receipt is required."));

    public static string BuildRecoveryRestoreBatchJson(
        LocalAiGatewayPriorState prior,
        LocalAiResolvedInstall originalInstall)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(originalInstall);
        // Recreate the exact pre-recovery model shape with the known local
        // credential; never replay a CLI-redacted API key from the snapshot.
        using JsonDocument provider = JsonDocument.Parse(
            LocalAiGatewayProviderDefinition.BuildProviderJsonForRollback(
                prior.ProviderJson!, originalInstall));
        using JsonDocument primary = JsonDocument.Parse(prior.PrimaryModelJson!);
        object[] operations =
        [
            new { path = ProviderPath, value = (object)provider.RootElement.Clone() },
            new { path = PrimaryModelPath, value = (object)primary.RootElement.Clone() },
        ];
        return JsonSerializer.Serialize(operations);
    }
}

public sealed class ConfigureLocalAiGatewayStep : SetupStep
{
    private const string ProviderMarker = "OPENCLAW_LOCAL_AI_PROVIDER_B64=";
    private const string PrimaryMarker = "OPENCLAW_LOCAL_AI_PRIMARY_B64=";
    private const string MissingValue = "MISSING";
    private const string FailedValuePrefix = "FAILED:";
    private const string BatchVariable = "OPENCLAW_LOCAL_AI_BATCH_B64";
    private const int MaximumSnapshotBytes = 1024 * 1024;
    private const int MaximumValidationReportChars = 64 * 1024;
    private const string SchemaErrorKind = "schema";

    public override string Id => "configure-local-ai-gateway";
    public override string DisplayName => "Connect gateway to Local AI";
    public override bool CanSkip(SetupContext ctx) => !ctx.Config.LocalAi.Enabled;
    public override TimeSpan GetRollbackTimeout(SetupContext ctx) =>
        ctx.LocalAiRecoveryOriginalInstall is null
            ? base.GetRollbackTimeout(ctx)
            : TimeSpan.FromSeconds(Math.Max(ctx.Config.RollbackTimeoutSeconds, 420));

    public override async Task<StepResult> ExecuteAsync(SetupContext ctx, CancellationToken ct)
    {
        if (ctx.LocalAiResolvedInstall is null || ctx.LocalAiEligibility?.Plan is null)
            return StepResult.Terminal("Local AI gateway configuration requires a qualified install receipt.");

        CommandResult snapshotResult = await CaptureStateAsync(ctx, ct);
        if (snapshotResult.ExitCode != 0 || snapshotResult.TimedOut)
            return StepResult.Fail("Could not safely snapshot the existing Local AI gateway configuration.");

        LocalAiGatewayPriorState prior;
        try
        {
            prior = ParseSnapshot(snapshotResult.Stdout);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
        {
            return StepResult.Fail("The existing Local AI gateway configuration could not be validated.", ex);
        }

        LocalAiResolvedInstall install = ctx.LocalAiResolvedInstall;
        string expectedPrimary = JsonSerializer.Serialize(
            LocalAiGatewayProviderDefinition.BuildPrimaryModel(install));
        bool retainedManagedPrimary = !prior.ProviderExisted &&
            prior.PrimaryModelExisted &&
            JsonEquals(prior.PrimaryModelJson!, expectedPrimary);
        string? fallbackModel;
        bool recoveryProviderTransition = false;
        if (prior.ProviderExisted)
        {
            bool matchesCurrentInstall = install.Endpoint is not null &&
                LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(prior.ProviderJson!, install);
            bool matchesRecoveryInstall = false;
            if (!matchesCurrentInstall &&
                ctx.LocalAiRecoveryOriginalInstall is { Endpoint: not null } originalInstall)
            {
                string originalPrimary = JsonSerializer.Serialize(
                    LocalAiGatewayProviderDefinition.BuildPrimaryModel(originalInstall));
                matchesRecoveryInstall =
                    LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(
                        prior.ProviderJson!,
                        originalInstall) &&
                    JsonEquals(originalPrimary, expectedPrimary);
            }

            if ((!matchesCurrentInstall && !matchesRecoveryInstall) ||
                !prior.PrimaryModelExisted ||
                !JsonEquals(prior.PrimaryModelJson!, expectedPrimary))
            {
                return StepResult.Fail(
                    "The existing llamacpp gateway route is not the exact companion-managed configuration; preserving it.");
            }
            recoveryProviderTransition = matchesRecoveryInstall;
            fallbackModel = install.Manifest.GatewayFallbackModel;
        }
        else if (retainedManagedPrimary)
        {
            fallbackModel = install.Manifest.GatewayFallbackModel;
        }
        else if (prior.PrimaryModelExisted)
        {
            if (!LocalAiGatewayProviderDefinition.TryReadPrimaryModelJson(
                    prior.PrimaryModelJson!,
                    out fallbackModel))
            {
                return StepResult.Fail(
                    "The existing gateway primary model cannot be safely restored after Local AI stops; preserving it.");
            }
        }
        else
        {
            fallbackModel = null;
        }
        if (ctx.LocalAiRecoveryOriginalInstall is not null &&
            (recoveryProviderTransition || !prior.ProviderExisted))
        {
            ctx.LocalAiRecoveryProviderTransition = true;
        }
        LocalAiGatewayPriorState rollbackPrior =
            retainedManagedPrimary && ctx.LocalAiRecoveryOriginalInstall is null
                ? prior with
                {
                    PrimaryModelExisted = fallbackModel is not null,
                    PrimaryModelJson = fallbackModel is null
                        ? null
                        : JsonSerializer.Serialize(fallbackModel),
                }
                : prior;
        ctx.LocalAiGatewayPriorState ??= rollbackPrior;

        if (!string.Equals(
                install.Manifest.GatewayFallbackModel,
                fallbackModel,
                StringComparison.Ordinal))
        {
            try
            {
                var store = new LocalAiManifestStore(new LocalAiPaths(ctx.LocalDataDir));
                LocalAiInstallManifest updatedManifest = install.Manifest with
                {
                    GatewayFallbackModel = fallbackModel,
                };
                await store.SaveAsync(updatedManifest, ct).ConfigureAwait(false);
                ctx.LocalAiResolvedInstall = store.ResolveAndValidate(updatedManifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return StepResult.Fail(
                    "The prior gateway model could not be recorded before Local AI was enabled.", ex);
            }
        }

        string batchJson = LocalAiGatewayConfigBuilder.BuildBatchJson(ctx);
        CommandResult result = await ApplyBatchAsync(ctx, batchJson, "LOCAL_AI_GATEWAY_CONFIGURED", ct);
        if (result.ExitCode != 0 && !result.TimedOut &&
            await RejectsBatchAsync(ctx, batchJson, ct).ConfigureAwait(false))
        {
            // Effort metadata needs Gateway 2026.6.5 or later; protocol-4 Gateways
            // before it reject the model keys. The dry-run wrote nothing, so publish
            // the exact pre-effort provider instead of failing setup.
            ctx.Logger.Warn("The Gateway does not accept Local AI effort metadata (it needs OpenClaw Gateway 2026.6.5 or later). " +
                "Publishing the earlier provider shape, so Effort Off cannot turn reasoning off on this Gateway.");
            result = await ApplyBatchAsync(
                ctx, LocalAiGatewayConfigBuilder.BuildBatchJson(ctx, legacy: true), "LOCAL_AI_GATEWAY_CONFIGURED", ct);
        }
        if (result.ExitCode != 0 || result.TimedOut ||
            !result.Stdout.Contains("LOCAL_AI_GATEWAY_CONFIGURED", StringComparison.Ordinal))
        {
            return StepResult.Fail(result.TimedOut
                ? "Local AI gateway configuration timed out."
                : $"Local AI gateway configuration failed (exit {result.ExitCode}).");
        }

        return StepResult.Ok("Gateway configured to use the managed llama-server provider");
    }

    public override async Task RollbackAsync(SetupContext ctx, CancellationToken ct)
    {
        if (ctx.IsUninstalling)
        {
            await RemoveManagedStateForUninstallAsync(ctx, ct).ConfigureAwait(false);
            return;
        }

        if (ctx.LocalAiGatewayPriorState is not { } prior)
            return;

        if (ctx.LocalAiRecoveryProviderTransition)
            ctx.LocalAiRecoveryReceiptRollbackAllowed = false;

        CommandResult currentResult = await CaptureStateAsync(ctx, ct);
        if (currentResult.ExitCode != 0 || currentResult.TimedOut)
        {
            if (ctx.LocalAiRecoveryProviderTransition)
                ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.Logger.Warn("Could not inspect the Local AI gateway configuration during rollback; preserving it.");
            return;
        }

        LocalAiGatewayPriorState current;
        try
        {
            current = ParseSnapshot(currentResult.Stdout);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
        {
            if (ctx.LocalAiRecoveryProviderTransition)
                ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.Logger.Warn($"Could not validate Local AI gateway rollback state; preserving it ({ex.GetType().Name}).");
            return;
        }

        LocalAiResolvedInstall? recoveryOriginal = ctx.LocalAiRecoveryProviderTransition
            ? ctx.LocalAiRecoveryOriginalInstall
            : null;
        if (recoveryOriginal is not null &&
            current.ProviderExisted == prior.ProviderExisted &&
            (!current.ProviderExisted ||
                LocalAiGatewayProviderDefinition.MatchesSameManagedProviderShape(
                    prior.ProviderJson!, current.ProviderJson!, recoveryOriginal)) &&
            current.PrimaryModelExisted == prior.PrimaryModelExisted &&
            (!current.PrimaryModelExisted ||
                JsonEquals(current.PrimaryModelJson!, prior.PrimaryModelJson!)))
        {
            ctx.LocalAiRecoveryReceiptRollbackAllowed = true;
            return;
        }

        string expectedPrimary = JsonSerializer.Serialize(LocalAiGatewayConfigBuilder.ExpectedPrimaryModel(ctx));
        // Setup writes the pre-effort shape to Gateways that reject effort metadata.
        if (!current.ProviderExisted || !current.PrimaryModelExisted ||
            !LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(
                current.ProviderJson!,
                ctx.LocalAiResolvedInstall!) ||
            !JsonEquals(current.PrimaryModelJson!, expectedPrimary))
        {
            if (ctx.LocalAiRecoveryProviderTransition)
                ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.Logger.Warn("Local AI gateway settings changed after setup; preserving the newer values.");
            return;
        }

        string restoreBatch;
        if (recoveryOriginal is not null && prior.ProviderExisted)
        {
            restoreBatch = LocalAiGatewayConfigBuilder.BuildRecoveryRestoreBatchJson(
                prior,
                recoveryOriginal);
        }
        else
        {
            restoreBatch = LocalAiGatewayConfigBuilder.BuildRestoreBatchJson(prior);
        }
        if (restoreBatch != "[]")
        {
            CommandResult restore = await ApplyBatchAsync(ctx, restoreBatch, "LOCAL_AI_GATEWAY_RESTORED", ct);
            if (restore.ExitCode != 0 || restore.TimedOut)
            {
                if (recoveryOriginal is not null)
                {
                    await ReconcileFailedRecoveryRestoreAsync(
                        ctx,
                        prior,
                        recoveryOriginal,
                        ct).ConfigureAwait(false);
                }
                ctx.Logger.Warn("Restoring the previous Local AI gateway settings failed.");
                return;
            }
        }

        var unset = new List<string>(2);
        if (!prior.PrimaryModelExisted)
            unset.Add($"openclaw config unset {LocalAiGatewayConfigBuilder.PrimaryModelPath}");
        if (!prior.ProviderExisted)
            unset.Add($"openclaw config unset {LocalAiGatewayConfigBuilder.ProviderPath}");
        if (unset.Count > 0)
        {
            string script = $"set -e\n{ctx.WslPathPrefix}\n{string.Join("\n", unset)}\necho LOCAL_AI_GATEWAY_UNSET";
            CommandResult result = await ctx.Commands.RunInWslAsync(
                ctx.DistroName!, script, TimeSpan.FromMinutes(2), ct: ct,
                user: ctx.Config.Wsl.User, inputViaStdin: true);
            if (result.ExitCode != 0 || result.TimedOut)
            {
                if (recoveryOriginal is not null)
                {
                    await ReconcileFailedRecoveryRestoreAsync(
                        ctx,
                        prior,
                        recoveryOriginal,
                        ct).ConfigureAwait(false);
                }
                ctx.Logger.Warn("Removing setup-created Local AI gateway settings failed.");
                return;
            }
        }
        if (recoveryOriginal is not null)
            ctx.LocalAiRecoveryReceiptRollbackAllowed = true;
    }

    private static async Task ReconcileFailedRecoveryRestoreAsync(
        SetupContext ctx,
        LocalAiGatewayPriorState prior,
        LocalAiResolvedInstall recoveryOriginal,
        CancellationToken ct)
    {
        CommandResult observedResult = await CaptureStateAsync(ctx, ct).ConfigureAwait(false);
        if (observedResult.ExitCode != 0 || observedResult.TimedOut)
        {
            ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.Logger.Warn(
                "The Local AI provider rollback outcome could not be inspected; preserving the replacement receipt.");
            return;
        }

        LocalAiGatewayPriorState observed;
        try
        {
            observed = ParseSnapshot(observedResult.Stdout);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
        {
            ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
            ctx.Logger.Warn(
                $"The Local AI provider rollback outcome was invalid; preserving the replacement receipt ({ex.GetType().Name}).");
            return;
        }

        bool originalRestored =
            observed.ProviderExisted == prior.ProviderExisted &&
            (!observed.ProviderExisted ||
                LocalAiGatewayProviderDefinition.MatchesSameManagedProviderShape(
                    prior.ProviderJson!, observed.ProviderJson!, recoveryOriginal)) &&
            observed.PrimaryModelExisted == prior.PrimaryModelExisted &&
            (!observed.PrimaryModelExisted ||
                JsonEquals(observed.PrimaryModelJson!, prior.PrimaryModelJson!));
        if (originalRestored)
        {
            ctx.LocalAiRecoveryReceiptRollbackAllowed = true;
            return;
        }

        bool replacementRetained =
            observed.ProviderExisted &&
            observed.PrimaryModelExisted &&
            ctx.LocalAiResolvedInstall is { } replacement &&
            LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(
                observed.ProviderJson!,
                replacement) &&
            JsonEquals(
                observed.PrimaryModelJson!,
                JsonSerializer.Serialize(
                    LocalAiGatewayProviderDefinition.BuildPrimaryModel(replacement)));
        ctx.LocalAiRecoveryReceiptRollbackAllowed = false;
        ctx.Logger.Warn(replacementRetained
            ? "The replacement Local AI gateway route remains active; preserving its endpoint receipt."
            : "The Local AI provider rollback was incomplete; preserving the replacement receipt for manual recovery.");
    }

    private static async Task RemoveManagedStateForUninstallAsync(
        SetupContext ctx,
        CancellationToken ct)
    {
        LocalAiResolvedInstall? install = ctx.LocalAiResolvedInstall;
        if (install is null)
        {
            install = await new LocalAiManifestStore(new LocalAiPaths(ctx.LocalDataDir))
                .LoadAsync(ct)
                .ConfigureAwait(false);
        }
        if (install is null)
            return;

        CommandResult currentResult = await CaptureStateAsync(ctx, ct).ConfigureAwait(false);
        if (currentResult.ExitCode != 0 || currentResult.TimedOut)
        {
            throw new IOException(
                "Could not safely inspect the managed Local AI gateway configuration during uninstall.");
        }

        LocalAiGatewayPriorState current = ParseSnapshot(currentResult.Stdout);
        if (!current.ProviderExisted && !current.PrimaryModelExisted)
            return;
        if (install.Endpoint is null)
        {
            throw new InvalidDataException(
                "The Local AI manifest has no verified endpoint, so existing gateway settings cannot be proven app-owned.");
        }

        string managedPrimary = LocalAiGatewayProviderDefinition.BuildPrimaryModel(install);
        string expectedPrimary = JsonSerializer.Serialize(managedPrimary);
        string? fallbackModel = install.Manifest.GatewayFallbackModel;
        string? currentPrimary = null;
        bool currentPrimaryIsManaged = current.PrimaryModelExisted &&
            JsonEquals(current.PrimaryModelJson!, expectedPrimary);
        bool currentPrimaryIsFallback = current.PrimaryModelExisted &&
            fallbackModel is not null &&
            JsonEquals(current.PrimaryModelJson!, JsonSerializer.Serialize(fallbackModel));
        if (current.PrimaryModelExisted &&
            !currentPrimaryIsManaged &&
            !currentPrimaryIsFallback &&
            LocalAiGatewayProviderDefinition.TryReadPrimaryModelJson(current.PrimaryModelJson!, out string? parsed))
        {
            currentPrimary = parsed;
        }

        if ((current.ProviderExisted &&
                !LocalAiGatewayProviderDefinition.MatchesCurrentOrLegacyProviderJson(current.ProviderJson!, install)) ||
            (current.PrimaryModelExisted &&
                !currentPrimaryIsManaged &&
                !currentPrimaryIsFallback &&
                currentPrimary is null))
        {
            throw new InvalidDataException(
                "Local AI gateway settings changed after setup; preserving them instead of removing unproven values.");
        }

        if (currentPrimaryIsManaged && fallbackModel is not null)
        {
            string restorePrimary = JsonSerializer.Serialize(new[]
            {
                new { path = LocalAiGatewayConfigBuilder.PrimaryModelPath, value = fallbackModel },
            });
            CommandResult restored = await ApplyBatchAsync(
                ctx, restorePrimary, "LOCAL_AI_PRIMARY_RESTORED", ct).ConfigureAwait(false);
            if (restored.ExitCode != 0 || restored.TimedOut)
                throw new IOException("Restoring the prior gateway primary model failed during uninstall.");
        }

        var unset = new List<string>(capacity: 2);
        if (currentPrimaryIsManaged && fallbackModel is null)
            unset.Add($"openclaw config unset {LocalAiGatewayConfigBuilder.PrimaryModelPath}");
        if (current.ProviderExisted)
            unset.Add($"openclaw config unset {LocalAiGatewayConfigBuilder.ProviderPath}");

        if (unset.Count > 0)
        {
            string script = $"set -e\n{ctx.WslPathPrefix}\n{string.Join("\n", unset)}\necho LOCAL_AI_GATEWAY_UNSET";
            CommandResult result = await ctx.Commands.RunInWslAsync(
                ctx.DistroName!, script, TimeSpan.FromMinutes(2), ct: ct,
                user: ctx.Config.Wsl.User, inputViaStdin: true);
            if (result.ExitCode != 0 || result.TimedOut ||
                !result.Stdout.Contains("LOCAL_AI_GATEWAY_UNSET", StringComparison.Ordinal))
            {
                throw new IOException("Removing the managed Local AI gateway settings failed.");
            }
        }

        CommandResult verifiedResult = await CaptureStateAsync(ctx, ct).ConfigureAwait(false);
        if (verifiedResult.ExitCode != 0 || verifiedResult.TimedOut)
            throw new IOException("Could not verify Local AI gateway removal during uninstall.");
        LocalAiGatewayPriorState verified = ParseSnapshot(verifiedResult.Stdout);
        bool primaryIsSafe = fallbackModel is not null
            ? verified.PrimaryModelExisted &&
              JsonEquals(verified.PrimaryModelJson!, JsonSerializer.Serialize(fallbackModel))
            : currentPrimary is not null
                ? verified.PrimaryModelExisted &&
                  JsonEquals(verified.PrimaryModelJson!, JsonSerializer.Serialize(currentPrimary))
                : !verified.PrimaryModelExisted;
        if (verified.ProviderExisted || !primaryIsSafe)
            throw new IOException("Managed Local AI gateway settings remained after uninstall cleanup.");
    }

    private static Task<CommandResult> CaptureStateAsync(SetupContext ctx, CancellationToken ct)
    {
        string script = $$"""
            set -eu
            {{ctx.WslPathPrefix}}
            capture_value() {
              key="$1"
              marker="$2"
              temp_file="$(mktemp)"
              error_file="$(mktemp)"
              if openclaw config get "$key" --json >"$temp_file" 2>"$error_file"; then
                printf '%s%s\n' "$marker" "$(base64 -w0 <"$temp_file")"
              else
                config_exit=$?
                if [ "$config_exit" -eq 1 ]; then
                  if grep -Fxq -e "Config path not found: $key" \
                      -e "Config path not found: $key. Run openclaw config validate to inspect config shape." "$error_file"; then
                    printf '%s{{MissingValue}}\n' "$marker"
                  else
                    printf '%s{{FailedValuePrefix}}%s\n' "$marker" "$(base64 -w0 <"$temp_file")"
                  fi
                else
                  cat "$error_file" >&2
                  rm -f "$temp_file" "$error_file"
                  return 1
                fi
              fi
              rm -f "$temp_file" "$error_file"
            }
            capture_value '{{LocalAiGatewayConfigBuilder.ProviderPath}}' '{{ProviderMarker}}'
            capture_value '{{LocalAiGatewayConfigBuilder.PrimaryModelPath}}' '{{PrimaryMarker}}'
            """;
        return ctx.Commands.RunInWslAsync(
            ctx.DistroName!, script, TimeSpan.FromMinutes(1), ct: ct,
            user: ctx.Config.Wsl.User, inputViaStdin: true);
    }

    /// <summary>
    /// True only when a dry-run of the batch completed and every error it reported is a
    /// schema rejection. A transient CLI failure or any other error is not evidence that
    /// the Gateway predates the effort metadata, so it must not trigger the legacy shape.
    /// </summary>
    private static async Task<bool> RejectsBatchAsync(SetupContext ctx, string batchJson, CancellationToken ct)
    {
        CommandResult validated = await ApplyBatchAsync(
            ctx, batchJson, "LOCAL_AI_GATEWAY_VALIDATED", ct, apply: false).ConfigureAwait(false);
        return validated.ExitCode != 0 && !validated.TimedOut && IsSchemaRejection(validated.Stdout);
    }

    /// <summary>Matches the JSON report of <c>openclaw config set --dry-run --json</c> for a schema-only failure.</summary>
    private static bool IsSchemaRejection(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return false;
        // The report is the last block that starts a line with '{'. Gateways before 2026.6.5
        // can print notes (such as config warnings) or log lines ahead of it, and the nested
        // lines of the indented report never start with '{'.
        int lineStart = stdout.LastIndexOf("\n{", StringComparison.Ordinal);
        int start = lineStart >= 0 ? lineStart + 1 : stdout.StartsWith('{') ? 0 : -1;
        if (start < 0 || stdout.Length - start > MaximumValidationReportChars)
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout.AsMemory(start));
            JsonElement root = document.RootElement;
            // Only a report whose schema check ran is evidence of an older schema. Newer
            // Gateways also report failures before validation (such as an unreadable batch
            // file) with kind "schema", but with checks.schema false.
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False &&
                root.TryGetProperty("checks", out JsonElement checks) && checks.ValueKind == JsonValueKind.Object &&
                checks.TryGetProperty("schema", out JsonElement schemaChecked) &&
                schemaChecked.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("errors", out JsonElement errors) && errors.ValueKind == JsonValueKind.Array &&
                errors.GetArrayLength() > 0 &&
                errors.EnumerateArray().All(error =>
                    error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("kind", out JsonElement kind) &&
                    kind.ValueKind == JsonValueKind.String &&
                    kind.ValueEquals(SchemaErrorKind));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static Task<CommandResult> ApplyBatchAsync(
        SetupContext ctx,
        string batchJson,
        string successMarker,
        CancellationToken ct,
        bool apply = true)
    {
        var environment = new Dictionary<string, string>
        {
            [BatchVariable] = Convert.ToBase64String(Encoding.UTF8.GetBytes(batchJson)),
        };
        // A validation-only run stops after the dry-run (":" is the shell no-op) and
        // asks for the JSON report, which classifies each error by kind.
        string dryRun = apply ? "--dry-run" : "--dry-run --json";
        string notes = apply ? "" : "OPENCLAW_SUPPRESS_NOTES=1 ";
        string write = apply ? "openclaw config set --batch-file \"$batch_file\"" : ":";
        string script = $$"""
            set -e
            {{ctx.WslPathPrefix}}
            batch_file="$(mktemp)"
            trap 'rm -f "$batch_file"' EXIT
            printf '%s' "$OPENCLAW_LOCAL_AI_BATCH_B64" | base64 -d > "$batch_file"
            {{notes}}openclaw config set --batch-file "$batch_file" {{dryRun}}
            {{write}}
            echo {{successMarker}}
            """;
        return ctx.Commands.RunInWslAsync(
            ctx.DistroName!, script, TimeSpan.FromMinutes(2), environment, ct,
            user: ctx.Config.Wsl.User, inputViaStdin: true);
    }

    private static LocalAiGatewayPriorState ParseSnapshot(string stdout)
    {
        (bool providerExists, string? provider) = ParseMarker(
            stdout, ProviderMarker, LocalAiGatewayConfigBuilder.ProviderPath);
        (bool primaryExists, string? primary) = ParseMarker(
            stdout, PrimaryMarker, LocalAiGatewayConfigBuilder.PrimaryModelPath);
        return new(providerExists, provider, primaryExists, primary);
    }

    private static (bool Exists, string? Json) ParseMarker(string stdout, string marker, string path)
    {
        string? value = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .SingleOrDefault(line => line.StartsWith(marker, StringComparison.Ordinal))?[marker.Length..];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"Missing configuration marker '{marker}'.");
        if (string.Equals(value, MissingValue, StringComparison.Ordinal))
            return (false, null);
        bool commandFailed = value.StartsWith(FailedValuePrefix, StringComparison.Ordinal);
        if (commandFailed)
            value = value[FailedValuePrefix.Length..];
        if (value.Length > MaximumSnapshotBytes * 2)
            throw new InvalidDataException("The configuration snapshot is too large.");

        byte[] bytes = Convert.FromBase64String(value);
        if (bytes.Length > MaximumSnapshotBytes)
            throw new InvalidDataException("The configuration snapshot is too large.");
        string json = Encoding.UTF8.GetString(bytes);
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        if (commandFailed)
        {
            if (GatewayConfigCliCompatibility.IsUnsetError(document.RootElement, path))
                return (false, null);
            throw new InvalidDataException("The gateway configuration read failed.");
        }
        return (true, json);
    }

    private static string ExtractOperationValue(string batchJson, int index)
    {
        using JsonDocument document = JsonDocument.Parse(batchJson);
        return document.RootElement[index].GetProperty("value").GetRawText();
    }

    private static bool JsonEquals(string left, string right)
    {
        using JsonDocument leftDocument = JsonDocument.Parse(left);
        using JsonDocument rightDocument = JsonDocument.Parse(right);
        return JsonElement.DeepEquals(leftDocument.RootElement, rightDocument.RootElement);
    }
}
