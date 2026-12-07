// Client for "Ask OpenClaw": the Gateway's machine-wide setup and repair helper, reached through
// openclaw.chat (one synchronous, committed turn) and openclaw.chat.history (the authoritative logbook).
//
// The Gateway serializes turns machine-wide, keeps running an accepted turn after a disconnect and
// offers no idempotency key or abort. This client therefore sends each turn exactly once on the
// captured connection. A lost reply surfaces as GatewayRequestOutcomeUnknownException; callers
// reconcile by rejoining (SystemAgentChatRequest.Welcome) and reading history, never by resending.
//
// Usage:
//   var chat = new SystemAgentChatClient(gatewayClient);
//   if (SystemAgentChatClient.IsAvailable(gatewayClient) && gatewayClient.SessionMutationConnectionEpoch is { } epoch)
//   {
//       var result = await chat.SendAsync(SystemAgentChatRequest.ForMessage(sessionId, "Why is WhatsApp offline?"), epoch, ct);
//       var turns = await chat.ReadHistoryAsync(epoch, SystemAgentChatClient.DefaultHistoryLimit, ct);
//   }

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared;

public enum SystemAgentChatAction
{
    None,
    OpenAgent,
    Exit,
}

public enum SystemAgentChatStepKind
{
    Unknown,
    Note,
    Select,
    Text,
    Confirm,
    MultiSelect,
    Progress,
    Action,
}

public sealed record SystemAgentChatQuestionOption(string Label, string? Description, bool Recommended, string Reply);

/// <summary>Card projection of a choice; the chosen option's <see cref="SystemAgentChatQuestionOption.Reply"/> is sent as the next message.</summary>
public sealed record SystemAgentChatQuestion(
    string Id,
    string Header,
    string Text,
    IReadOnlyList<SystemAgentChatQuestionOption> Options,
    bool AllowsFreeText,
    bool SkipExits);

public sealed record SystemAgentChatStepOption(JsonElement Value, string Label, string? Hint);

public sealed record SystemAgentChatDeviceCode(string Code, int? ExpiresInMinutes, string? Message);

/// <summary>The awaited hosted-wizard step. It is the lossless form and wins over <see cref="SystemAgentChatQuestion"/>.</summary>
public sealed record SystemAgentChatStep(
    string Id,
    SystemAgentChatStepKind Kind,
    string? Title,
    string? Message,
    string? ProgressMessage,
    IReadOnlyList<SystemAgentChatStepOption> Options,
    JsonElement? InitialValue,
    string? Placeholder,
    bool Sensitive,
    bool ClientExecutes,
    Uri? ExternalUrl,
    SystemAgentChatDeviceCode? DeviceCode);

public sealed record SystemAgentChatResult(
    string SessionId,
    string Reply,
    SystemAgentChatAction Action,
    bool OptionalWelcome,
    bool Sensitive,
    bool WizardInputPending,
    bool OpensModelAccounts,
    bool HatchDraft,
    string? AgentId,
    bool NeedsApproval,
    SystemAgentChatQuestion? Question,
    SystemAgentChatStep? Step);

public sealed record SystemAgentChatHistoryTurn(bool FromUser, string Text, DateTimeOffset At);

/// <summary>A successful Gateway reply did not match the <c>openclaw.chat</c> result contract.</summary>
public sealed class SystemAgentChatProtocolException(string message) : InvalidOperationException(message);

/// <summary>One valid <c>openclaw.chat</c> input. Factories enforce the Gateway's input combinations.</summary>
public sealed partial class SystemAgentChatRequest
{
    private SystemAgentChatRequest(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionId = sessionId;
    }

    public string SessionId { get; }
    public string? Message { get; private init; }
    public string? WizardStepId { get; private init; }
    public bool HasWizardValue { get; private init; }
    public JsonNode? WizardValue { get; private init; }
    public bool IsWizardCancel { get; private init; }
    public bool Reset { get; private init; }
    public string? Page { get; private init; }

    /// <summary>The welcome for a new session, or a rejoin of a live one (current step and question included).</summary>
    public static SystemAgentChatRequest Welcome(string sessionId, bool reset = false) =>
        new(sessionId) { Reset = reset };

    public static SystemAgentChatRequest ForMessage(string sessionId, string message, string? page = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (page is not null && !PagePattern().IsMatch(page))
            throw new ArgumentException("The page context must match ^[A-Za-z0-9/_-]{1,64}$.", nameof(page));
        return new(sessionId) { Message = message, Page = page };
    }

    public static SystemAgentChatRequest ForWizardAnswer(string sessionId, string stepId, JsonNode? value) =>
        ForWizardAnswer(sessionId, stepId, value, hasValue: true);

    public static SystemAgentChatRequest ForWizardContinue(string sessionId, string stepId) =>
        ForWizardAnswer(sessionId, stepId, null, hasValue: false);

    public static SystemAgentChatRequest ForWizardCancel(string sessionId, string stepId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        return new(sessionId) { WizardStepId = stepId, IsWizardCancel = true };
    }

    private static SystemAgentChatRequest ForWizardAnswer(string sessionId, string stepId, JsonNode? value, bool hasValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        return new(sessionId) { WizardStepId = stepId, HasWizardValue = hasValue, WizardValue = value?.DeepClone() };
    }

    internal JsonObject ToParameters()
    {
        var parameters = new JsonObject { ["sessionId"] = SessionId };
        if (Message is not null)
            parameters["message"] = Message;
        if (Page is not null)
            parameters["context"] = new JsonObject { ["page"] = Page };
        if (WizardStepId is not null && IsWizardCancel)
        {
            parameters["wizardCancel"] = new JsonObject { ["stepId"] = WizardStepId };
        }
        else if (WizardStepId is not null)
        {
            var answer = new JsonObject { ["stepId"] = WizardStepId };
            if (HasWizardValue)
                answer["value"] = WizardValue?.DeepClone();
            parameters["wizardAnswer"] = answer;
        }
        if (Reset)
            parameters["reset"] = true;
        return parameters;
    }

    [GeneratedRegex("^[A-Za-z0-9/_-]{1,64}$")]
    private static partial Regex PagePattern();
}

public sealed class SystemAgentChatClient
{
    public const string ChatMethod = "openclaw.chat";
    public const string HistoryMethod = "openclaw.chat.history";
    public const string RequiredScope = "operator.admin";
    public const int DefaultHistoryLimit = 100;
    public const int MaximumHistoryLimit = 500;
    public const string ChatTimeoutEnvironmentVariable = "OPENCLAW_SYSTEM_AGENT_CHAT_TIMEOUT_MS";
    public const string HistoryTimeoutEnvironmentVariable = "OPENCLAW_SYSTEM_AGENT_HISTORY_TIMEOUT_MS";
    /// <summary>hello-ok capability that admits <c>wizardCancel</c> (gateway-protocol <c>SYSTEM_AGENT_WIZARD_CANCEL</c>).</summary>
    public const string WizardCancelCapability = "openclaw-chat-wizard-cancel";
    // A turn may verify inference and run a model call; the Gateway keeps it running after we stop waiting.
    private const int DefaultChatTimeoutMs = 190_000;
    private const int DefaultHistoryTimeoutMs = 15_000;

    private readonly IOperatorGatewayClient _client;

    public SystemAgentChatClient(IOperatorGatewayClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public static TimeSpan ChatTimeout => Timing(ChatTimeoutEnvironmentVariable, DefaultChatTimeoutMs, 1_000, 900_000);

    public static TimeSpan HistoryTimeout => Timing(HistoryTimeoutEnvironmentVariable, DefaultHistoryTimeoutMs, 1_000, 120_000);

    /// <summary>True when the ready connection advertises both methods and holds <c>operator.admin</c>.</summary>
    public static bool IsAvailable(IOperatorGatewayClient client) =>
        client.IsConnectedToGateway &&
        client.AdvertisedServerMethods.Contains(ChatMethod, StringComparer.Ordinal) &&
        client.AdvertisedServerMethods.Contains(HistoryMethod, StringComparer.Ordinal) &&
        client.GrantedOperatorScopes.Contains(RequiredScope, StringComparer.Ordinal);

    /// <summary>True when the Gateway accepts <see cref="SystemAgentChatRequest.ForWizardCancel"/>; otherwise hide Cancel.</summary>
    public static bool CanCancelWizard(IOperatorGatewayClient client) =>
        IsAvailable(client) &&
        client.AdvertisedServerCapabilities.Contains(WizardCancelCapability, StringComparer.Ordinal);

    /// <summary>
    /// Sends one turn on <paramref name="connectionEpoch"/>. Throws <see cref="GatewayRequestNotSentException"/>
    /// when nothing was written and <see cref="GatewayRequestOutcomeUnknownException"/> when the turn may still run.
    /// </summary>
    public async Task<SystemAgentChatResult> SendAsync(
        SystemAgentChatRequest request, long connectionEpoch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureAvailable();
        var payload = await _client.SendBoundedRequestOnConnectionAsync(
                ChatMethod, request.ToParameters(), connectionEpoch, ChatTimeout, cancellationToken)
            .ConfigureAwait(false);
        var result = ParseResult(payload);
        if (!string.Equals(result.SessionId, request.SessionId, StringComparison.Ordinal))
            throw new SystemAgentChatProtocolException("openclaw.chat answered for a different session.");
        return result;
    }

    /// <summary>Reads the newest logbook turns, oldest first. Sensitive input is already masked by the Gateway.</summary>
    public async Task<IReadOnlyList<SystemAgentChatHistoryTurn>> ReadHistoryAsync(
        long connectionEpoch, int limit = DefaultHistoryLimit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaximumHistoryLimit);
        EnsureAvailable();
        var payload = await _client.SendBoundedRequestOnConnectionAsync(
                HistoryMethod, new JsonObject { ["limit"] = limit }, connectionEpoch, HistoryTimeout, cancellationToken)
            .ConfigureAwait(false);
        return ParseHistory(payload);
    }

    internal static SystemAgentChatResult ParseResult(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new SystemAgentChatProtocolException("openclaw.chat returned a non-object result.");
        var sessionId = RequiredString(payload, "sessionId");
        var reply = RequiredString(payload, "reply");
        var action = OptionalString(payload, "action") switch
        {
            "open-agent" => SystemAgentChatAction.OpenAgent,
            "exit" => SystemAgentChatAction.Exit,
            _ => SystemAgentChatAction.None,
        };
        var opensModelAccounts = payload.TryGetProperty("handoff", out var handoff) &&
            handoff.ValueKind == JsonValueKind.Object &&
            OptionalString(handoff, "kind") == "model-accounts";
        var step = payload.TryGetProperty("step", out var stepElement) ? ParseStep(stepElement) : null;
        var question = payload.TryGetProperty("question", out var questionElement) ? ParseQuestion(questionElement) : null;
        return new SystemAgentChatResult(
            sessionId,
            reply,
            action,
            OptionalBool(payload, "optionalWelcome"),
            OptionalBool(payload, "sensitive") || step?.Sensitive == true,
            OptionalBool(payload, "wizardInputPending"),
            opensModelAccounts,
            action == SystemAgentChatAction.OpenAgent && OptionalString(payload, "agentDraft") == "hatch",
            action == SystemAgentChatAction.OpenAgent ? OptionalString(payload, "agentId") : null,
            OptionalBool(payload, "needsApproval"),
            question,
            step);
    }

    internal static IReadOnlyList<SystemAgentChatHistoryTurn> ParseHistory(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("turns", out var turns) ||
            turns.ValueKind != JsonValueKind.Array)
        {
            throw new SystemAgentChatProtocolException("openclaw.chat.history returned no turns array.");
        }

        var parsed = new List<SystemAgentChatHistoryTurn>(turns.GetArrayLength());
        foreach (var turn in turns.EnumerateArray())
        {
            if (turn.ValueKind != JsonValueKind.Object)
                continue;
            var role = OptionalString(turn, "role");
            if (role is not ("user" or "assistant") ||
                !turn.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            var at = turn.TryGetProperty("at", out var atElement) &&
                atElement.ValueKind == JsonValueKind.Number &&
                atElement.TryGetDouble(out var milliseconds) &&
                double.IsFinite(milliseconds) &&
                milliseconds >= 0 && milliseconds <= 253402300799999
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds)
                    : DateTimeOffset.MinValue;
            parsed.Add(new SystemAgentChatHistoryTurn(role == "user", text.GetString() ?? string.Empty, at));
        }
        return parsed;
    }

    private static SystemAgentChatStep? ParseStep(JsonElement step)
    {
        if (step.ValueKind != JsonValueKind.Object || OptionalString(step, "id") is not { } id)
            return null;
        var kind = OptionalString(step, "type") switch
        {
            "note" => SystemAgentChatStepKind.Note,
            "select" => SystemAgentChatStepKind.Select,
            "text" => SystemAgentChatStepKind.Text,
            "confirm" => SystemAgentChatStepKind.Confirm,
            "multiselect" => SystemAgentChatStepKind.MultiSelect,
            "progress" => SystemAgentChatStepKind.Progress,
            "action" => SystemAgentChatStepKind.Action,
            _ => SystemAgentChatStepKind.Unknown,
        };
        var options = new List<SystemAgentChatStepOption>();
        if (step.TryGetProperty("options", out var optionArray) && optionArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in optionArray.EnumerateArray())
            {
                if (option.ValueKind == JsonValueKind.Object &&
                    OptionalString(option, "label") is { } label &&
                    option.TryGetProperty("value", out var value))
                {
                    options.Add(new SystemAgentChatStepOption(value.Clone(), label, OptionalString(option, "hint")));
                }
            }
        }
        SystemAgentChatDeviceCode? deviceCode = null;
        if (step.TryGetProperty("deviceCode", out var code) &&
            code.ValueKind == JsonValueKind.Object &&
            OptionalString(code, "code") is { } codeText)
        {
            int? expires = code.TryGetProperty("expiresInMinutes", out var minutes) &&
                minutes.ValueKind == JsonValueKind.Number &&
                minutes.TryGetInt32(out var parsedMinutes) && parsedMinutes > 0
                    ? parsedMinutes
                    : null;
            deviceCode = new SystemAgentChatDeviceCode(codeText, expires, OptionalString(code, "message"));
        }
        return new SystemAgentChatStep(
            id,
            kind,
            OptionalString(step, "title"),
            OptionalString(step, "message"),
            OptionalString(step, "progressMessage"),
            options,
            step.TryGetProperty("initialValue", out var initial) ? initial.Clone() : null,
            OptionalString(step, "placeholder"),
            OptionalBool(step, "sensitive"),
            OptionalString(step, "executor") == "client",
            WebUrl(OptionalString(step, "externalUrl")),
            deviceCode);
    }

    private static SystemAgentChatQuestion? ParseQuestion(JsonElement question)
    {
        if (question.ValueKind != JsonValueKind.Object ||
            OptionalString(question, "id") is not { } id ||
            OptionalString(question, "header") is not { } header ||
            OptionalString(question, "question") is not { } text ||
            !question.TryGetProperty("options", out var optionArray) ||
            optionArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var options = new List<SystemAgentChatQuestionOption>();
        foreach (var option in optionArray.EnumerateArray())
        {
            if (option.ValueKind == JsonValueKind.Object && OptionalString(option, "label") is { } label)
            {
                options.Add(new SystemAgentChatQuestionOption(
                    label,
                    OptionalString(option, "description"),
                    OptionalBool(option, "recommended"),
                    OptionalString(option, "reply") ?? label));
            }
        }
        return options.Count == 0
            ? null
            : new SystemAgentChatQuestion(
                id,
                header,
                text,
                options,
                OptionalBool(question, "isOther"),
                OptionalString(question, "skipAction") == "exit");
    }

    private void EnsureAvailable()
    {
        if (!IsAvailable(_client))
            throw new NotSupportedException("This Gateway connection does not offer Ask OpenClaw.");
    }

    private static Uri? WebUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;

    private static string RequiredString(JsonElement element, string name) =>
        OptionalString(element, name) ?? throw new SystemAgentChatProtocolException($"openclaw.chat result is missing '{name}'.");

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text &&
        !string.IsNullOrWhiteSpace(text)
            ? text
            : null;

    private static bool OptionalBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static TimeSpan Timing(string variable, int fallback, int minimum, int maximum) =>
        TimeSpan.FromMilliseconds(
            int.TryParse(Environment.GetEnvironmentVariable(variable), out var value)
                ? Math.Clamp(value, minimum, maximum)
                : fallback);
}
