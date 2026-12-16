using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenClaw.TestSupport.Gateway;

/// <summary>
/// Synthetic "Ask OpenClaw" helper behind <c>openclaw.chat</c> and <c>openclaw.chat.history</c>.
/// It follows the Gateway handler's session, welcome, rejoin, reset and wizard rules
/// (openclaw <c>b0454c79</c>, <c>server-methods/system-agent.ts</c>) with scripted replies:
/// messages starting with a trigger below select a hosted-wizard step or a handoff, and any
/// other message is echoed. Nothing runs a model or changes configuration.
/// </summary>
/// <example>
/// var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateAskOpenClaw(), token);
/// // openclaw.chat {"sessionId":"s1"}                    -> welcome with a two-option question
/// // openclaw.chat {"sessionId":"s1","message":"fixture confirm"} -> a confirm step
/// </example>
public sealed partial class SystemAgentFixture
{
    public const string Name = "ask-openclaw";
    public const string ChatMethod = "openclaw.chat";
    public const string HistoryMethod = "openclaw.chat.history";
    public const string WizardCancelCapability = "openclaw-chat-wizard-cancel";
    public const string SessionInvalidatedDetail = "system_agent_session_invalidated";
    public const string InferenceUnavailableDetail = "system_agent_inference_unavailable";

    public const string WelcomeText = "FIXTURE OPENCLAW: Hi. I can check and repair OpenClaw on this machine.";
    public const string WelcomeQuestionId = "fixture-welcome";
    public const string CheckReply = "fixture check";
    public const string CheckText = "FIXTURE OPENCLAW: The fixture Gateway and its channels look healthy.";
    public const string ConfirmTrigger = "fixture confirm";
    public const string SecretTrigger = "fixture secret";
    public const string HatchTrigger = "fixture hatch";
    public const string ExitTrigger = "fixture exit";
    public const string AccountsTrigger = "fixture accounts";
    public const string FailTrigger = "fixture fail";
    public const string ConfirmStepId = "fixture-confirm-step";
    public const string SecretStepId = "fixture-secret-step";
    public const string ConfirmedText = "FIXTURE OPENCLAW: Confirmed. Nothing was changed.";
    public const string DeclinedText = "FIXTURE OPENCLAW: Left unchanged.";
    public const string CancelledText = "FIXTURE OPENCLAW: Cancelled that step.";
    public const string SecretSavedText = "FIXTURE OPENCLAW: Stored the synthetic key. It is not echoed.";
    /// <summary>The Gateway logbook text for a sensitive user turn (openclaw b0454c79, src/system-agent/chat-engine.ts:252).</summary>
    public const string SensitiveMask = "<redacted secret>";
    public const string HatchAgentId = "main";

    private static readonly DateTimeOffset Epoch = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly object _sync = new();
    private readonly Dictionary<string, PendingStep?> _sessions = new(StringComparer.Ordinal);
    private readonly List<object> _logbook = [];
    private int _clock;
    private bool _inferenceUnavailable;

    public static readonly string[] Methods = [ChatMethod, HistoryMethod];

    public bool Handles(string method) => Methods.Contains(method, StringComparer.Ordinal);

    /// <summary>When true, a new session is refused with the Gateway's inference-unavailable detail.</summary>
    public bool InferenceUnavailable
    {
        get { lock (_sync) return _inferenceUnavailable; }
        set { lock (_sync) _inferenceUnavailable = value; }
    }

    /// <summary>Live session ids, for tests asserting that a reset or failed turn removed one.</summary>
    public IReadOnlyList<string> LiveSessionIds
    {
        get { lock (_sync) return _sessions.Keys.Order(StringComparer.Ordinal).ToArray(); }
    }

    public object Respond(string method, JsonElement parameters)
    {
        lock (_sync)
        {
            return method switch
            {
                ChatMethod => Chat(parameters),
                HistoryMethod => History(parameters),
                _ => throw new FixtureRequestException("METHOD_NOT_FOUND", "Unknown fixture OpenClaw chat method."),
            };
        }
    }

    private object Chat(JsonElement p)
    {
        GatewayScenario.ValidateProperties(p, "sessionId", "message", "wizardAnswer", "wizardCancel", "reset", "context");
        var sessionId = GatewayScenario.RequiredString(p, "sessionId");
        var message = OptionalText(p, "message");
        var answer = OptionalStep(p, "wizardAnswer", "stepId", "value");
        var cancel = OptionalStep(p, "wizardCancel", "stepId");
        var reset = p.TryGetProperty("reset", out var resetElement)
            ? resetElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new FixtureRequestException("INVALID_PARAMS", "reset must be a boolean."),
            }
            : false;
        var page = ValidateContext(p);

        if (message is not null && answer is not null)
            throw new FixtureRequestException("INVALID_REQUEST", "Send either message or wizardAnswer, not both.");
        if (answer is not null && reset)
            throw new FixtureRequestException("INVALID_REQUEST", "A wizard answer cannot reset its OpenClaw chat session.");
        if (cancel is not null && (message is not null || answer is not null))
            throw new FixtureRequestException("INVALID_REQUEST", "Send wizardCancel without a message or wizardAnswer.");
        if (cancel is not null && reset)
            throw new FixtureRequestException("INVALID_REQUEST", "A wizard cancel cannot reset its OpenClaw chat session.");

        // A reset keeps the logbook and drops the live session.
        if (reset)
            _sessions.Remove(sessionId);
        var exists = _sessions.TryGetValue(sessionId, out var pending);
        if ((answer is not null || cancel is not null) && !exists)
        {
            throw new FixtureRequestException(
                "INVALID_REQUEST",
                cancel is not null
                    ? "No active OpenClaw chat session is awaiting that wizard cancel."
                    : "No active OpenClaw chat session is awaiting that wizard answer.",
                detailCode: SessionInvalidatedDetail);
        }

        var welcomeOnly = answer is null && cancel is null && string.IsNullOrWhiteSpace(message);
        if (!exists)
        {
            if (_inferenceUnavailable)
            {
                throw new FixtureRequestException(
                    "UNAVAILABLE", "OpenClaw requires working inference: the fixture has no model.",
                    detailCode: InferenceUnavailableDetail);
            }
            _sessions[sessionId] = null;
            // A passive welcome is not logged; a welcome that precedes a turn is.
            if (welcomeOnly)
                return Welcome(sessionId, optionalWelcome: true);
            Log("assistant", WelcomeText);
        }
        if (welcomeOnly)
            return pending is null ? Welcome(sessionId, optionalWelcome: true) : Rejoin(sessionId, pending);

        if (answer is { } a)
            return Answer(sessionId, pending, a.StepId, a.Value);
        if (cancel is { } c)
            return Cancel(sessionId, pending, c.StepId);
        return Message(sessionId, message!.Trim(), page);
    }

    private object Message(string sessionId, string message, string? page)
    {
        Log("user", message);
        if (message.Equals(FailTrigger, StringComparison.OrdinalIgnoreCase))
        {
            // A failed inference turn invalidates the conversation; the logbook keeps the user turn.
            _sessions.Remove(sessionId);
            throw new FixtureRequestException(
                "UNAVAILABLE", "OpenClaw inference failed during the fixture turn.", detailCode: SessionInvalidatedDetail);
        }
        if (message.Equals(ConfirmTrigger, StringComparison.OrdinalIgnoreCase))
            return BeginStep(sessionId, new PendingStep(ConfirmStepId, Sensitive: false), "FIXTURE OPENCLAW: Please confirm the synthetic change.");
        if (message.Equals(SecretTrigger, StringComparison.OrdinalIgnoreCase))
            return BeginStep(sessionId, new PendingStep(SecretStepId, Sensitive: true), "FIXTURE OPENCLAW: Paste a synthetic API key.");
        if (message.Equals(HatchTrigger, StringComparison.OrdinalIgnoreCase))
            return Reply(sessionId, "FIXTURE OPENCLAW: Your agent is ready. Continue with it.", action: "open-agent", agentDraft: "hatch", agentId: HatchAgentId);
        if (message.Equals(ExitTrigger, StringComparison.OrdinalIgnoreCase))
            return Reply(sessionId, "FIXTURE OPENCLAW: Closing the helper.", action: "exit");
        if (message.Equals(AccountsTrigger, StringComparison.OrdinalIgnoreCase))
            return Reply(sessionId, "FIXTURE OPENCLAW: Add a model account to continue.", handoff: true);
        if (message.Equals(CheckReply, StringComparison.OrdinalIgnoreCase))
            return Reply(sessionId, CheckText);
        var from = page is null ? string.Empty : $" (page {page})";
        return Reply(sessionId, $"FIXTURE OPENCLAW: You said \"{message}\"{from}.");
    }

    private object Answer(string sessionId, PendingStep? pending, string stepId, JsonElement? value)
    {
        if (pending is null || pending.Id != stepId)
            throw new FixtureRequestException("INVALID_REQUEST", "That wizard step is not awaiting an answer.");
        if (pending.Id == ConfirmStepId)
        {
            if (value is not { ValueKind: JsonValueKind.True or JsonValueKind.False } confirmed)
                throw new FixtureRequestException("INVALID_REQUEST", "The confirm step needs a boolean answer.");
            _sessions[sessionId] = null;
            Log("user", confirmed.GetBoolean() ? "Yes" : "No");
            return Reply(sessionId, confirmed.GetBoolean() ? ConfirmedText : DeclinedText);
        }
        if (value is not { ValueKind: JsonValueKind.String } secret || string.IsNullOrEmpty(secret.GetString()))
            throw new FixtureRequestException("INVALID_REQUEST", "The key step needs a text answer.");
        _sessions[sessionId] = null;
        // Sensitive input is masked before it reaches the logbook.
        Log("user", SensitiveMask);
        return Reply(sessionId, SecretSavedText);
    }

    private object Cancel(string sessionId, PendingStep? pending, string stepId)
    {
        if (pending is null || pending.Id != stepId)
            throw new FixtureRequestException("INVALID_REQUEST", "That wizard step is not awaiting a cancel.");
        _sessions[sessionId] = null;
        return Reply(sessionId, CancelledText);
    }

    private object BeginStep(string sessionId, PendingStep step, string text)
    {
        _sessions[sessionId] = step;
        Log("assistant", text);
        return StepResult(sessionId, text, step);
    }

    private static Dictionary<string, object> StepResult(string sessionId, string text, PendingStep step)
    {
        var result = new Dictionary<string, object>
        {
            ["sessionId"] = sessionId,
            ["reply"] = text,
            ["action"] = "none",
            ["wizardInputPending"] = true,
            ["step"] = StepJson(step),
        };
        if (step.Sensitive)
            result["sensitive"] = true;
        return result;
    }

    private static object StepJson(PendingStep step) => step.Sensitive
        ? new { id = step.Id, type = "text", title = "Synthetic API key", message = "Paste a synthetic key. It is never echoed.", placeholder = "sk-fixture-...", sensitive = true }
        : new { id = step.Id, type = "confirm", title = "Apply the synthetic change?", message = "Nothing on this machine changes.", initialValue = false };

    private static object Welcome(string sessionId, bool optionalWelcome) => new
    {
        sessionId,
        reply = WelcomeText,
        optionalWelcome,
        action = "none",
        question = new
        {
            id = WelcomeQuestionId,
            header = "Start",
            question = "What would you like to do?",
            options = new object[]
            {
                new { label = "Check this machine", description = "Look for setup problems.", recommended = true, reply = CheckReply },
                new { label = "Nothing right now" },
            },
        },
    };

    // A rejoin restores the live step instead of the welcome question.
    private static object Rejoin(string sessionId, PendingStep pending)
    {
        var result = StepResult(sessionId, WelcomeText, pending);
        result["optionalWelcome"] = false;
        return result;
    }

    private object Reply(string sessionId, string text, string action = "none", string? agentDraft = null, string? agentId = null, bool handoff = false)
    {
        Log("assistant", text);
        var result = new Dictionary<string, object> { ["sessionId"] = sessionId, ["reply"] = text, ["action"] = action };
        if (agentDraft is not null)
            result["agentDraft"] = agentDraft;
        if (agentId is not null)
            result["agentId"] = agentId;
        if (handoff)
            result["handoff"] = new { kind = "model-accounts" };
        return result;
    }

    private object History(JsonElement p)
    {
        GatewayScenario.ValidateProperties(p, "limit");
        var limit = GatewayScenario.PositiveInt(p, "limit", 100);
        if (limit > 500)
            throw new FixtureRequestException("INVALID_PARAMS", "limit must be at most 500.");
        return new { turns = _logbook.Skip(Math.Max(0, _logbook.Count - limit)).ToArray() };
    }

    private void Log(string role, string text) =>
        _logbook.Add(new { role, text, at = Epoch.AddSeconds(++_clock).ToUnixTimeMilliseconds() });

    private static string? OptionalText(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new FixtureRequestException("INVALID_PARAMS", $"{name} must be a string.");
    }

    private static (string StepId, JsonElement? Value)? OptionalStep(JsonElement p, string name, params string[] properties)
    {
        if (!p.TryGetProperty(name, out var value))
            return null;
        GatewayScenario.ValidateProperties(value, properties);
        return (GatewayScenario.RequiredString(value, "stepId"),
            value.TryGetProperty("value", out var answer) ? answer.Clone() : null);
    }

    private static string? ValidateContext(JsonElement p)
    {
        if (!p.TryGetProperty("context", out var context))
            return null;
        GatewayScenario.ValidateProperties(context, "page");
        var page = GatewayScenario.RequiredString(context, "page");
        return PagePattern().IsMatch(page)
            ? page
            : throw new FixtureRequestException("INVALID_PARAMS", "context.page must match ^[A-Za-z0-9/_-]{1,64}$.");
    }

    [GeneratedRegex("^[A-Za-z0-9/_-]{1,64}$")]
    private static partial Regex PagePattern();

    private sealed record PendingStep(string Id, bool Sensitive);
}
