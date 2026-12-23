using System.Diagnostics;
using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Connection.NativeGateway;

public sealed record NativeGatewayCommandResult(int ExitCode, string StandardOutput, string StandardError = "");

/// <summary>Invokes only the installed package's qualified control alias and checks its JSON contract.</summary>
public sealed class NativeGatewayPackageClient
{
    public const string IsolatedContract = "isolated-session-v1";

    private const int MaxFailureDetailLength = 1024;
    private const string GenericPackageFailure =
        "The Gateway package could not complete the request. Run clawctl status and retry.";
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A long startup override must not kill the start command at three minutes, and a short
    /// override must not shorten setup or other package commands.
    /// </summary>
    internal static readonly TimeSpan CommandTimeout =
        IsolatedGatewayRuntime.StartupTimeout > DefaultCommandTimeout
            ? IsolatedGatewayRuntime.StartupTimeout
            : DefaultCommandTimeout;

    private readonly Func<NativeGatewayPackage, IReadOnlyList<string>, string?, CancellationToken,
        Task<NativeGatewayCommandResult>> _invoke;
    private readonly IOpenClawLogger _logger;

    public NativeGatewayPackageClient(IOpenClawLogger? logger = null)
        : this(InvokePackageAsync, logger)
    {
    }

    internal NativeGatewayPackageClient(
        Func<NativeGatewayPackage, IReadOnlyList<string>, CancellationToken,
            Task<NativeGatewayCommandResult>> invoke,
        IOpenClawLogger? logger = null)
        : this((package, arguments, _, cancellationToken) => invoke(package, arguments, cancellationToken), logger)
    {
    }

    internal NativeGatewayPackageClient(
        Func<NativeGatewayPackage, IReadOnlyList<string>, string?, CancellationToken,
            Task<NativeGatewayCommandResult>> invoke,
        IOpenClawLogger? logger = null)
    {
        _invoke = invoke;
        _logger = logger ?? NullLogger.Instance;
    }

    private async Task<NativeGatewayCommandResult> InvokeAsync(
        NativeGatewayPackage package,
        IReadOnlyList<string> arguments,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        // Arguments never carry secrets: the restore token travels through stdin,
        // and stdin is never logged.
        string command = "clawctl " + string.Join(' ', arguments);
        _logger.Debug($"Running {command}");
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            NativeGatewayCommandResult result = await _invoke(
                package, arguments, standardInput, cancellationToken).ConfigureAwait(false);
            LogCompletion(command, result, Stopwatch.GetElapsedTime(startedAt));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warn($"{command} failed after {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:0} ms: {ex.GetType().Name}: {TokenSanitizer.SanitizeLogMessage(ex.Message)}");
            throw;
        }
    }

    private void LogCompletion(string command, NativeGatewayCommandResult result, TimeSpan elapsed)
    {
        void Level(string message)
        {
            if (result.ExitCode == 0) _logger.Debug(message);
            else _logger.Warn(message);
        }
        Level($"{command} exited {result.ExitCode} in {elapsed.TotalMilliseconds:0} ms");
        if (!string.IsNullOrWhiteSpace(result.StandardError))
            Level($"{command} stderr: {Tail(TokenSanitizer.SanitizeLogMessage(result.StandardError.Trim()), 2000)}");
    }

    private static string Tail(string input, int max) =>
        input.Length <= max ? input : "..." + input[^max..];

    public async Task<NativeGatewayContract> DetectAsync(
        NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["status", "--json"], null, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            if (IsLegacyProofVersion(package.Version))
                return NativeGatewayContract.Legacy;
            throw Unsupported();
        }
        JsonDocument document;
        try
        {
            document = Parse(result, "status");
        }
        catch (InvalidOperationException) when (
            IsLegacyProofVersion(package.Version))
        {
            return NativeGatewayContract.Legacy;
        }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("integration", out _))
            {
                if (root.TryGetProperty("session", out _))
                    throw Unsupported();
                if (IsLegacyProofVersion(package.Version))
                    return NativeGatewayContract.Legacy;
                throw Unsupported();
            }
            RequireIntegration(root, "status");
            return NativeGatewayContract.IsolatedSessionV1;
        }
    }

    public async Task<IsolatedGatewayConfiguration> PrepareAsync(
        NativeGatewayPackage package, int port, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["companion", "prepare", "--port", port.ToString(
                System.Globalization.CultureInfo.InvariantCulture), "--json"], null, cancellationToken)
            .ConfigureAwait(false);
        return ReadCompanionConfiguration(result, "companion prepare");
    }

    public async Task<IsolatedGatewayConfiguration> RestoreAsync(
        NativeGatewayPackage package, int port, string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096 || token.Any(char.IsControl))
            throw new InvalidOperationException("Companion's saved Gateway token cannot be restored safely.");
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["companion", "prepare", "--port", port.ToString(
                System.Globalization.CultureInfo.InvariantCulture), "--restore-token-stdin", "--json"],
            token, cancellationToken).ConfigureAwait(false);
        return ReadCompanionConfiguration(result, "companion prepare");
    }

    public async Task<IsolatedGatewayConfiguration> CheckAsync(
        NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["companion", "prepare", "--check", "--json"], null, cancellationToken)
            .ConfigureAwait(false);
        return ReadCompanionConfiguration(result, "companion prepare");
    }

    private static IsolatedGatewayConfiguration ReadCompanionConfiguration(
        NativeGatewayCommandResult result, string command)
    {
        using JsonDocument document = Parse(result, command);
        JsonElement root = document.RootElement;
        RequireIntegration(root, "companion prepare");
        RequireSuccess(root, result.ExitCode);
        JsonElement prepared = RequiredObject(root, "companion");
        int selectedPort = RequiredInt(prepared, "port");
        string token = RequiredString(prepared, "token");
        if (selectedPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("The Gateway package returned an invalid Companion credential.");
        return new IsolatedGatewayConfiguration(selectedPort, token);
    }

    public async Task SetupAsync(NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["setup", "--json"], null, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = Parse(result, "setup");
        JsonElement root = document.RootElement;
        RequireIntegration(root, "setup");
        RequireSuccess(root, result.ExitCode);
        JsonElement session = RequiredObject(root, "session");
        if (RequiredString(session, "state") != "ready" ||
            string.IsNullOrWhiteSpace(RequiredString(session, "sandboxId")))
            throw new NativeGatewayContractException(
                "The Gateway MSIX has no ready isolated session. Run clawctl setup again.");
    }

    public async Task<IsolatedGatewayStatus> StatusAsync(
        NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["gateway-service", "status", "--json"], null, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = Parse(result, "gateway-service status");
        JsonElement root = document.RootElement;
        RequireIntegration(root, "gateway-service status");
        bool reportedFailure = ReportsFailure(root);
        string? failure = reportedFailure ? ReadFailureMessage(root) : null;
        if (reportedFailure &&
            (!root.TryGetProperty("gateway", out var reported) || reported.ValueKind == JsonValueKind.Null))
            throw new NativeGatewayContractException(failure ?? GenericPackageFailure);
        JsonElement gateway = RequiredObject(root, "gateway");
        var maintenance = ReadMaintenance(gateway, _logger);
        if (maintenance is not null)
            throw new NativeGatewayMaintenanceException(maintenance, ReadRecoveryCapabilities(root, package.Version, _logger));
        string state = RequiredString(gateway, "state");
        if (state is not ("running" or "not-started" or "stopped" or "starting" or "unhealthy" or "unknown"))
            throw new NativeGatewayContractException(failure ?? "The Gateway package reported an unknown lifecycle state.");
        if (state == "running")
            RequireSuccess(root, result.ExitCode, reportLifecycleFailure: true);
        string? sessionState = OptionalState(root, "session",
            ["not-configured", "running", "stale", "unavailable", "failed", "unusable", "unknown"], failure);
        string? readinessState = OptionalState(gateway, "readiness",
            ["absent", "not-ready", "startup-eligible", "unavailable", "unknown"], failure);
        string? readinessReason = OptionalString(gateway, "readiness", "reason");
        bool supportsLaunch = SupportsLaunchReceipts(root);
        IsolatedGatewayLaunch? launch = ReadLaunch(root, supportsLaunch);
        if (state != "running")
            return new IsolatedGatewayStatus(
                state, null, null, [], sessionState, readinessState, readinessReason)
                {
                    SupportsLaunchReceipts = supportsLaunch,
                    Launch = launch,
                    ReportedFailure = reportedFailure,
                    FailureDetail = failure
                };

        // The package omits the port when several owned listeners leave its endpoint ambiguous.
        int? port = gateway.TryGetProperty("port", out _) ? RequiredInt(gateway, "port") : null;
        if (!gateway.TryGetProperty("ownership", out JsonElement ownership) ||
            ownership.ValueKind != JsonValueKind.Object)
            throw new NativeGatewayEndpointUnverifiedException(port is null
                ? NativeGatewayLocalization.Text(NativeGatewayLocalization.UnattestedListenersKey)
                : "The Gateway is running, but Companion cannot verify isolated listener ownership, " +
                  "so it did not send credentials. Update Windows to a build supporting " +
                  "SystemBasicProcessInformation (Windows 11 26100.4770 or later), then retry. " +
                  "Running clawctl setup again cannot add this Windows capability.");
        _ = RequiredString(ownership, "sandboxId");
        string sid = RequiredString(ownership, "agentUserSid");
        if (string.IsNullOrWhiteSpace(sid) || port is < 1 or > 65535 ||
            !ownership.TryGetProperty("listeners", out JsonElement entries) ||
            entries.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("The Gateway package did not provide listener ownership.");
        var listeners = new List<IsolatedGatewayListener>();
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            int listenerPort = RequiredInt(entry, "port");
            int processId = RequiredInt(entry, "processId");
            DateTime created = RequiredDateTime(entry, "processStartTimeUtc");
            ulong sequence = RequiredUInt64(entry, "sequenceNumber");
            if (listenerPort is < 1 or > 65535 || processId <= 0 || created == default ||
                sequence == 0)
                throw new InvalidOperationException("The Gateway package returned an invalid listener identity.");
            listeners.Add(new IsolatedGatewayListener(listenerPort, processId, created, sequence));
        }
        if (listeners.Count == 0 || port is not null && !listeners.Any(listener => listener.Port == port))
            throw new InvalidOperationException("The Gateway package did not attribute the observed port to its session.");
        return new IsolatedGatewayStatus(
            state, port, sid, listeners, sessionState, readinessState, readinessReason)
            {
                SupportsLaunchReceipts = supportsLaunch,
                Launch = launch
            };
    }

    public async Task<IsolatedGatewayLaunch> StartAsync(
        NativeGatewayPackage package, string attemptId, CancellationToken cancellationToken)
    {
        RequireAttemptId(attemptId);
        var result = await InvokeAsync(package,
            ["gateway-service", "start", "--attempt-id", attemptId, "--json"], null, cancellationToken)
            .ConfigureAwait(false);
        using var document = Parse(result, "gateway-service start");
        var root = document.RootElement;
        RequireIntegration(root, "gateway-service start");
        ThrowIfMaintenance(root, package.Version, _logger);
        RequireSuccess(root, result.ExitCode, reportLifecycleFailure: true);
        if (!SupportsLaunchReceipts(root)) throw Unsupported();
        var launch = ReadLaunch(root, true, requireDisposition: true) ?? throw Unsupported();
        if (launch.Disposition == "created" && launch.AttemptId != attemptId) throw Unsupported();
        return launch;
    }

    public async Task<NativeGatewayPassiveStatus> GetPassiveRecoveryStatusAsync(
        NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        var result = await InvokeAsync(
            package, ["status", "--passive", "--json"], null, cancellationToken).ConfigureAwait(false);
        using var document = Parse(result, "status --passive");
        JsonElement root = document.RootElement;
        RequireIntegration(root, "status");
        var capabilities = ReadRecoveryCapabilities(root, package.Version, _logger);
        if (capabilities is not { Version: 1, PassiveStatus: true })
            throw UnsupportedRecovery();
        JsonElement host = RequiredObject(root, "host");
        if (RequiredInt(host, "version") != 1 || RequiredString(host, "observation") != "cannot-inspect")
            throw UnsupportedRecovery();

        string reason = RequiredString(host, "reason");
        if (result.ExitCode == 1 && ReportsFailure(root))
        {
            return new(reason switch
            {
                "lifecycle-busy" => NativeGatewayHostRecord.LifecycleBusy,
                "setup-required" => NativeGatewayHostRecord.SetupRequired,
                "target-changed" => NativeGatewayHostRecord.TargetChanged,
                "host-record-unreadable" => NativeGatewayHostRecord.Unreadable,
                _ => throw UnsupportedRecovery(),
            });
        }

        RequireSuccess(root, result.ExitCode);
        if (reason != "records-only" || RequiredString(host, "sessionState") != "recorded")
            throw UnsupportedRecovery();

        // expectedRunning is the saved autostart preference, not a process observation.
        bool? expected = ReadOptionalBoolean(host, "expectedRunning");
        return new((RequiredString(host, "gatewayState"), expected) switch
        {
            ("not-recorded", null) => NativeGatewayHostRecord.NotRecorded,
            ("launch-recorded", not null) => NativeGatewayHostRecord.LaunchRecorded,
            ("last-observed", not null) => NativeGatewayHostRecord.LastObserved,
            _ => throw UnsupportedRecovery(),
        }, expected);
    }

    public async Task StopAsync(
        NativeGatewayPackage package, string attemptId, CancellationToken cancellationToken)
    {
        RequireAttemptId(attemptId);
        var result = await InvokeAsync(package,
            ["gateway-service", "stop", "--if-attempt-id", attemptId, "--json"], null, cancellationToken)
            .ConfigureAwait(false);
        using var document = Parse(result, "gateway-service stop");
        var root = document.RootElement;
        RequireIntegration(root, "gateway-service stop");
        if (!SupportsLaunchReceipts(root)) throw Unsupported();
        var launch = RequiredObject(RequiredObject(root, "gateway"), "launch");
        if (RequiredInt(launch, "version") != 1 || RequiredString(launch, "attemptId") != attemptId)
            throw Unsupported();
        var outcome = RequiredString(launch, "stopOutcome");
        if (outcome == "refused")
        {
            var reason = RequiredString(launch, "refusal");
            if (reason is not ("attempt-mismatch" or "ownership-unverified") ||
                result.ExitCode == 0 || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.False ||
                RequiredString(RequiredObject(root, "error"), "type") != "launch_ownership_refused")
                throw Unsupported();
            throw new NativeGatewayLaunchOwnershipException(reason);
        }
        if (outcome is not ("stopped" or "not-running")) throw Unsupported();
        RequireSuccess(root, result.ExitCode);
    }

    public async Task StartAsync(NativeGatewayPackage package, CancellationToken cancellationToken) =>
        await RunLifecycleAsync(package, "start", cancellationToken).ConfigureAwait(false);

    public async Task StopAsync(NativeGatewayPackage package, CancellationToken cancellationToken) =>
        await RunLifecycleAsync(package, "stop", cancellationToken).ConfigureAwait(false);

    public async Task<NativeGatewayDiagnosticsBundle> CollectLogsAsync(
        NativeGatewayPackage package, CancellationToken cancellationToken)
    {
        // Without --output the package writes the ZIP under its own state root and reports the path.
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["collect-logs", "--json"], null, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = Parse(result, "collect-logs --json");
        JsonElement root = document.RootElement;
        RequireIntegration(root, "collect-logs");
        RequireSuccess(root, result.ExitCode);
        JsonElement bundle = RequiredObject(root, "bundle");
        string? path = null;
        if (bundle.TryGetProperty("path", out JsonElement pathValue) && pathValue.ValueKind != JsonValueKind.Null)
            path = pathValue.ValueKind == JsonValueKind.String ? pathValue.GetString() : throw Unsupported();
        string included = RequiredString(bundle, "included");
        var notes = new List<string>();
        if (bundle.TryGetProperty("notes", out JsonElement entries))
        {
            if (entries.ValueKind != JsonValueKind.Array)
                throw Unsupported();
            foreach (JsonElement entry in entries.EnumerateArray())
                notes.Add(entry.ValueKind == JsonValueKind.String ? entry.GetString()! : throw Unsupported());
        }
        return new NativeGatewayDiagnosticsBundle(path, included, notes);
    }

    private async Task RunLifecycleAsync(
        NativeGatewayPackage package, string operation, CancellationToken cancellationToken)
    {
        NativeGatewayCommandResult result = await InvokeAsync(
            package, ["gateway-service", operation, "--json"], null, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = Parse(result, $"gateway-service {operation}");
        RequireIntegration(document.RootElement, $"gateway-service {operation}");
        RequireSuccess(document.RootElement, result.ExitCode, reportLifecycleFailure: operation == "start");
    }

    private static JsonDocument Parse(NativeGatewayCommandResult result, string command)
    {
        try
        {
            return JsonDocument.Parse(result.StandardOutput);
        }
        catch (JsonException ex)
        {
            // Stderr stays out of exception messages: the tray shows these too.
            // It is logged at the InvokeAsync boundary instead.
            if (result.ExitCode != 0)
                throw new InvalidOperationException(
                    $"The Gateway package command 'clawctl {command}' failed with exit code {result.ExitCode} and returned no JSON result.",
                    ex);
            throw new InvalidOperationException(
                "The Gateway package did not return a supported JSON contract. Update the Gateway MSIX.", ex);
        }
    }

    private static NativeGatewayRecoveryCapabilities? ReadRecoveryCapabilities(
        JsonElement root, string packageVersion, IOpenClawLogger logger)
    {
        JsonElement integration = RequiredObject(root, "integration");
        if (!integration.TryGetProperty("gatewayRecovery", out JsonElement advertised))
            return null;

        try
        {
            if (advertised.ValueKind != JsonValueKind.Object)
                throw UnsupportedRecovery();
            int version = RequiredInt(advertised, "version");
            if (version != 1)
                throw UnsupportedRecovery();
            return new NativeGatewayRecoveryCapabilities(version, RequiredBoolean(advertised, "passiveStatus"), packageVersion);
        }
        catch (InvalidOperationException)
        {
            logger.Warn("The Gateway package advertised an invalid recovery capability; recovery is unavailable.");
            return null;
        }
    }

    private static NativeGatewayMaintenanceNotice? ReadMaintenance(
        JsonElement gateway, IOpenClawLogger logger)
    {
        if (!gateway.TryGetProperty("maintenance", out JsonElement value))
            return null;

        try
        {
            if (value.ValueKind != JsonValueKind.Object || RequiredInt(value, "version") != 1)
                throw UnsupportedRecovery();
            string direction = RequiredString(value, "direction");
            string action = RequiredString(value, "action");
            if (direction is not ("older" or "newer" or "unknown") ||
                action is not ("repair" or "upgrade" or "diagnostics"))
                throw UnsupportedRecovery();
            if (direction == "newer" && action != "upgrade" ||
                direction == "unknown" && action != "diagnostics")
                throw UnsupportedRecovery();

            JsonElement storesElement = RequiredArray(value, "stores");
            // The receipt can cover multiple agents with the same store kind.
            const int maxMaintenanceStores = 1024;
            if (storesElement.GetArrayLength() > maxMaintenanceStores)
                throw UnsupportedRecovery();
            var stores = new List<NativeGatewayMaintenanceStore>();
            foreach (JsonElement store in storesElement.EnumerateArray())
            {
                if (store.ValueKind != JsonValueKind.Object)
                    throw UnsupportedRecovery();
                string kind = RequiredString(store, "kind");
                int found = RequiredInt(store, "foundVersion");
                int supported = RequiredInt(store, "supportedVersion");
                if (kind is not ("agent" or "state") ||
                    found < 0 || supported < 0 || found > supported && direction != "newer")
                    throw UnsupportedRecovery();
                stores.Add(new NativeGatewayMaintenanceStore(kind, found, supported));
            }
            return new NativeGatewayMaintenanceNotice(direction, stores, action);
        }
        catch (NativeGatewayContractException)
        {
            logger.Warn("The Gateway package reported an invalid maintenance receipt; typed recovery guidance is unavailable.");
            throw;
        }
    }

    private static void ThrowIfMaintenance(
        JsonElement root, string packageVersion, IOpenClawLogger logger)
    {
        NativeGatewayRecoveryCapabilities? capabilities =
            ReadRecoveryCapabilities(root, packageVersion, logger);
        if (root.TryGetProperty("gateway", out JsonElement gateway) &&
            gateway.ValueKind == JsonValueKind.Object &&
            ReadMaintenance(gateway, logger) is { } maintenance)
            throw new NativeGatewayMaintenanceException(maintenance, capabilities);
    }

    private static bool? ReadOptionalBoolean(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw UnsupportedRecovery()
        };
    }

    private static bool RequiredBoolean(JsonElement parent, string propertyName) =>
        ReadOptionalBoolean(parent, propertyName) is bool result
            ? result
            : throw UnsupportedRecovery();

    private static JsonElement RequiredArray(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Array)
            throw UnsupportedRecovery();
        return value;
    }

    private static NativeGatewayContractException UnsupportedRecovery() =>
        new("The installed Gateway MSIX does not expose a supported recovery contract.");

    private static void RequireIntegration(JsonElement root, string command)
    {
        if (RequiredInt(root, "schemaVersion") != 1 ||
            RequiredString(root, "command") != command ||
            RequiredString(RequiredObject(root, "integration"), "kind") != "isolated-session" ||
            RequiredInt(RequiredObject(root, "integration"), "version") != 1)
            throw Unsupported();
        _ = SupportsLaunchReceipts(root);
    }

    private static bool SupportsLaunchReceipts(JsonElement root)
    {
        var integration = RequiredObject(root, "integration");
        if (!integration.TryGetProperty("gatewayLaunch", out var advertised)) return false;
        if (advertised.ValueKind != JsonValueKind.Object || RequiredInt(advertised, "version") != 1)
            throw Unsupported();
        return true;
    }

    private static IsolatedGatewayLaunch? ReadLaunch(
        JsonElement root, bool supported, bool requireDisposition = false)
    {
        var gateway = RequiredObject(root, "gateway");
        if (!gateway.TryGetProperty("launch", out var launch)) return null;
        if (!supported || launch.ValueKind != JsonValueKind.Object || RequiredInt(launch, "version") != 1)
            throw Unsupported();
        var id = RequiredString(launch, "attemptId");
        RequireAttemptId(id);
        string? disposition = null;
        if (requireDisposition || launch.TryGetProperty("disposition", out _))
        {
            disposition = RequiredString(launch, "disposition");
            if (disposition is not ("created" or "adopted")) throw Unsupported();
        }
        return new(id, disposition);
    }

    private static void RequireAttemptId(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var parsed) || parsed == Guid.Empty ||
            parsed.ToString("N") != id)
            throw Unsupported();
    }

    private static NativeGatewayContractException Unsupported() =>
        new("The installed Gateway MSIX does not expose Companion's isolated-session contract. " +
            "Update the Gateway MSIX, then retry setup. Credentials were not sent.");

    private static bool IsLegacyProofVersion(string version) =>
        version is "0.0.0.0" or "0.0.0.1";

    private static void RequireSuccess(JsonElement root, int exitCode, bool reportLifecycleFailure = false)
    {
        if (exitCode != 0 || !root.TryGetProperty("ok", out JsonElement ok) ||
            ok.ValueKind != JsonValueKind.True)
        {
            if (ReportsFailure(root))
            {
                string detail = ReadFailureMessage(root) ?? GenericPackageFailure;
                if (reportLifecycleFailure) throw new NativeGatewayContractException(detail);
                throw new InvalidOperationException(detail);
            }
            throw new InvalidOperationException(GenericPackageFailure);
        }
    }

    private static bool ReportsFailure(JsonElement root) =>
        root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False;

    private static string? ReadFailureMessage(JsonElement root)
    {
        string? message = root.TryGetProperty("error", out JsonElement error) &&
            error.ValueKind == JsonValueKind.Object &&
            error.TryGetProperty("message", out JsonElement value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        if (string.IsNullOrWhiteSpace(message)) return null;
        string detail = TokenSanitizer.SanitizeLogMessage(message).Trim().ReplaceLineEndings(" ");
        return detail.Length <= MaxFailureDetailLength ? detail : detail[..MaxFailureDetailLength] + "...";
    }

    private static JsonElement RequiredObject(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Object)
            throw Unsupported();
        return value;
    }

    private static string RequiredString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            throw Unsupported();
        return value.GetString()!;
    }

    private static string? OptionalState(
        JsonElement parent, string objectName, string[] supported, string? failure)
    {
        if (!parent.TryGetProperty(objectName, out JsonElement value))
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw Unsupported();
        string state = RequiredString(value, "state");
        return supported.Contains(state)
            ? state
            : throw new NativeGatewayContractException(failure ??
                $"The Gateway package reported an unknown {objectName} state.");
    }

    private static string? OptionalString(JsonElement parent, string objectName, string propertyName)
    {
        if (!parent.TryGetProperty(objectName, out JsonElement value))
            return null;
        if (value.ValueKind != JsonValueKind.Object)
            throw Unsupported();
        if (!value.TryGetProperty(propertyName, out JsonElement property))
            return null;
        return property.ValueKind == JsonValueKind.String ? property.GetString() : throw Unsupported();
    }

    private static int RequiredInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int result))
            throw Unsupported();
        return result;
    }

    private static DateTime RequiredDateTime(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String ||
            !value.TryGetDateTime(out DateTime result))
            throw Unsupported();
        return result.ToUniversalTime();
    }

    private static ulong RequiredUInt64(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetUInt64(out ulong result))
            throw Unsupported();
        return result;
    }

    private static async Task<NativeGatewayCommandResult> InvokePackageAsync(
        NativeGatewayPackage package,
        IReadOnlyList<string> arguments,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(package.ClawCtlAliasPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException("The Gateway package's clawctl alias could not be started.");
        return await CompleteInvocationAsync(process, standardInput, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<NativeGatewayCommandResult> CompleteInvocationAsync(
        Process process,
        string? standardInput,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteLineAsync(standardInput.AsMemory(), timeout.Token)
                    .ConfigureAwait(false);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string stdout = await output.ConfigureAwait(false);
            string stderr = await error.ConfigureAwait(false);
            return new NativeGatewayCommandResult(process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(
                $"The Gateway package did not respond within {(int)CommandTimeout.TotalSeconds} seconds. Retry setup.");
        }
    }
}
