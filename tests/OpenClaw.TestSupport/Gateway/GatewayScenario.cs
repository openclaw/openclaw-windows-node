using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClaw.Shared;

namespace OpenClaw.TestSupport.Gateway;

/// <summary>
/// Single synthetic source for the interactive host and protocol/UI tests.
/// This is a browse fixture, not a Gateway emulator or a recording of user data.
/// </summary>
public sealed partial class GatewayScenario
{
    public const string BrowseName = "multi-session-browse";
    public const string InteractiveName = "chat-interactive";
    public const string DashboardsName = "dashboards";
    public const string MainSessionKey = "agent:main:main";
    public const string LongSessionKey = "agent:main:fixture-long";
    public const string OtherSessionKey = "agent:research:fixture-other";
    public const string EmptySessionKey = "agent:main:fixture-empty";
    public const string EdgeSessionKey = "agent:research:fixture-edge";
    public const string MainTitle = "Fixture: main conversation";
    public const string LongTitle = "Fixture: 240-message conversation";
    public const string OtherTitle = "Fixture: research conversation";
    public const string LongSessionTitle = LongTitle;
    public const string OtherSessionTitle = OtherTitle;
    public const string EmptyTitle = "Fixture: empty conversation";
    public const string EdgeTitle = "Fixture: a deliberately long conversation title with repeated message identities across agents";
    public const string MainSentinel = "FIXTURE MAIN: the lighthouse is green.";
    public const string LongEarlySentinel = "FIXTURE LONG BEGIN: message 001.";
    public const string LongMiddleSentinel = "FIXTURE LONG MIDDLE: message 120.";
    public const string LongFinalSentinel = "FIXTURE LONG FINAL MESSAGE 240";
    public const string LongHistoryFinalMarker = "FIXTURE LONG END 240";
    public const string LongFinalLine = LongHistoryFinalMarker;
    public const string OtherSentinel = "FIXTURE RESEARCH: the violet compass points north.";
    public const string OtherHistoryMarker = OtherSentinel;
    public const string EdgeSentinel = "FIXTURE EDGE: shared IDs belong to this conversation only.";
    public const int LongMessageCount = 240;
    public const string VoiceSessionKey = "agent:main:fixture-voice";
    public const string VoiceTitle = "Fixture: historical realtime voice";
    public const string VoiceFinalSentinel = "FIXTURE VOICE FINAL: all historical voice messages loaded.";
    public const string OwnerProfileId = "fixture-owner";

    private static readonly DateTimeOffset Epoch = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly Session[] _sessions;
    private readonly IReadOnlyDictionary<string, JsonElement> _reads;
    private int _unavailableUpdateReceipt;
    private readonly Func<string, JsonElement, object>? _setup;
    private static readonly string[] SetupMethods =
    [
        "openclaw.setup.detect", "openclaw.setup.verify", "openclaw.setup.activate.start",
        "openclaw.setup.auth.start", "openclaw.setup.prepare.start", "wizard.start", "wizard.next", "wizard.cancel",
        "logs.tail",
    ];

    private readonly bool _accessibilityBaseline;
    private int _accessibilityUsageRevision;
    private readonly bool _allowAgentCreation;
    private readonly bool _publishedModelCatalog;
    private readonly bool _allowSessionMutations;
    private readonly bool _allowChatSend;
    public bool IsInteractive { get; }
    private readonly ContextUsageFixture? _contextUsage;
    private readonly FixtureBoards? _boards;
    private readonly SystemsFixture? _systems;
    private readonly ThemesFixture? _themes;
    private readonly SystemAgentFixture? _systemAgent;
    private readonly Dictionary<string, JsonObject?> _sessionChanges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Session> _createdSessions = new(StringComparer.Ordinal);
    private readonly List<object> _createdAgents = [];
    private readonly Dictionary<string, string> _chatRuns = new(StringComparer.Ordinal);
    private int _chatSendCount;
    private readonly string[]? _hubMethods;
    private readonly bool _hubReadOnly;
    private readonly string[]? _operatorScopes;

    public FixtureBoards? Boards => _boards;

    /// <summary>The synthetic theme catalog, for <see cref="ThemesFixture.ScenarioName"/>.</summary>
    public ThemesFixture? Themes => _themes;

    /// <summary>The synthetic Ask OpenClaw helper, when offered by this scenario.</summary>
    public SystemAgentFixture? SystemAgent => _systemAgent;

    public string Name => TaskSuggestions is not null ? "suggested-tasks" : _hubMethods is not null ? (_hubReadOnly ? SessionsHubReadOnlyName : SessionsHubName)
        : _reads.ContainsKey("sessions.diff") ? SessionDetailsName
        : _themes is not null ? ThemesFixture.ScenarioName
        : _systemAgent is not null ? SystemAgentFixture.Name
        : _systems is not null ? _systems.Name : _boards is not null ? DashboardsName : _inboxFeed is not null ? "inbox-feed" : _accessibilityBaseline ? "accessibility-baseline" : _contextUsage is not null ? ContextUsageFixture.Name : UsageAnalytics.RichProviders ? UsageAnalyticsFixture.Name : IsInteractive ? InteractiveName : _cronJobs is not null ? AutomationsName : _setup is not null ? "native-setup" : _allowChatSend ? "chat-send" : _allowSessionMutations ? "session-mutations" : _allowAgentCreation ? "agent-creation"
        : ContainsSession(VoiceSessionKey) ? "fractional-voice-history" : BrowseName;
    public int Version => _allowChatSend ? 2 : 1;
    public int ProtocolVersion => GatewayProtocolContract.CurrentVersion;
    public string ContractProvenance =>
        "OpenClaw.Shared GatewayProtocolContract/OpenClawGatewayClient and Protocol/gateway-protocol-snapshot.json";
    public string Sha256 { get; }
    public string AuthenticatedProfileId { get; }
    public IReadOnlyList<string> SessionKeys { get; }
    public IReadOnlyList<string> ReadMethods { get; }

    private GatewayScenario(Session[] sessions, IReadOnlyDictionary<string, JsonElement> reads,
        Func<string, JsonElement, object>? setup = null, bool advertiseSetup = true, bool allowAgentCreation = false,
        bool allowSessionMutations = false, bool allowChatSend = false, JsonObject[]? cronJobs = null,
        bool interactive = false, ContextUsageFixture? contextUsage = null, bool publishedModelCatalog = false,
        UsageAnalyticsFixture? usageAnalytics = null, bool accessibilityBaseline = false,
        FixtureBoards? boards = null, SystemsFixture? systems = null, InboxFeedData? inboxFeed = null, string[]? hubMethods = null, bool hubReadOnly = false,
        ThemesFixture? themes = null, SystemAgentFixture? systemAgent = null, FixtureTaskSuggestions? taskSuggestions = null,
        string[]? operatorScopes = null)
    {
        _themes = themes;
        TaskSuggestions = taskSuggestions;
        _inboxFeed = inboxFeed;
        _accessibilityBaseline = accessibilityBaseline;
        _hubMethods = hubMethods;
        _hubReadOnly = hubReadOnly;
        _operatorScopes = operatorScopes?.ToArray();
        _sessions = sessions;
        _reads = reads;
        if (!reads.TryGetValue("users.self", out var self) ||
            !self.TryGetProperty("profile", out var profile) ||
            !profile.TryGetProperty("id", out var profileId) ||
            profileId.ValueKind != JsonValueKind.String)
            throw new ArgumentException("The fixture scenario must provide users.self with a profile id.", nameof(reads));
        var authenticatedProfileId = profileId.GetString();
        if (string.IsNullOrWhiteSpace(authenticatedProfileId))
            throw new ArgumentException("The fixture scenario must provide users.self with a profile id.", nameof(reads));
        AuthenticatedProfileId = authenticatedProfileId;
        _setup = setup;
        _allowAgentCreation = allowAgentCreation;
        _publishedModelCatalog = publishedModelCatalog;
        _allowSessionMutations = allowSessionMutations;
        IsInteractive = interactive;
        _allowChatSend = allowChatSend;
        _cronJobs = cronJobs?.ToDictionary(job => job["id"]!.GetValue<string>(), StringComparer.Ordinal);
        _contextUsage = contextUsage;
        _boards = boards;
        // sessions.usage is served by every scenario but never advertised, matching upstream.
        UsageAnalytics = usageAnalytics ?? new UsageAnalyticsFixture();
        _systems = systems;
        _systemAgent = systemAgent;
        SessionKeys = Array.AsReadOnly(sessions.Select(s => s.Key).ToArray());
        ReadMethods = Array.AsReadOnly(new[]
        {
            "sessions.list", "sessions.search", "sessions.subscribe", "sessions.preview", "chat.history",
            "models.list", "usage.cost", "agent.identity.get"
        }.Concat(reads.Keys).Concat(setup is null ? [] : advertiseSetup
            ? SetupMethods : ["wizard.start", "wizard.next", "wizard.cancel", "logs.tail"])
            .Concat(cronJobs is null ? [] : inboxFeed is null ? CronMethods : ["cron.list", "cron.status", "cron.get", "cron.runs"])
            .Concat(inboxFeed is null ? [] : ["exec.approval.list", "plugin.approval.list", "openclaw.approval.list", "models.authStatus"])
            .Concat(inboxFeed is not null && allowChatSend ? ["chat.send"] : [])
            .Concat(allowSessionMutations ? ["sessions.create", "sessions.patch", "sessions.delete", "sessions.reset"] : [])
            .Concat(hubMethods ?? [])
            .Concat(taskSuggestions is null ? [] : FixtureTaskSuggestions.Methods)
            .Concat(taskSuggestions is not null && allowChatSend ? ["chat.send", "chat.abort"] : [])
            .Concat(boards is null ? [] : FixtureBoards.Methods)
            .Concat(systems is null ? [] : SystemsFixture.Methods)
            .Concat(themes is null ? [] : ThemesFixture.Methods)
            .Concat(systemAgent is null ? [] : SystemAgentFixture.Methods)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray());
        var source = JsonSerializer.Serialize(new
        {
            Name, Version, ProtocolVersion, ContractProvenance, publishedModelCatalog, boards = boards?.SessionKeys,
            sessions = sessions.Select(s => new { s.Row, s.Messages }), reads, cronJobs
        });
        if (inboxFeed is not null)
            source = JsonSerializer.Serialize(new { baseline = source, inboxSeededApproval = inboxFeed.HasInitialApproval });
        if (_operatorScopes is not null)
            source = JsonSerializer.Serialize(new { baseline = source, operatorScopes = _operatorScopes });
        Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
    }

    public static GatewayScenario LoadBuiltin(string name) => name switch
    {
        BrowseName => CreateBrowse(),
        InteractiveName => CreateInteractive(),
        SessionsHubName => CreateSessionsHub(),
        SessionsHubReadOnlyName => CreateSessionsHub(readOnly: true),
        AutomationsName => CreateAutomations(),
        SessionDetailsName => CreateSessionDetails(),
        DashboardsName => CreateDashboards(),
        UsageAnalyticsFixture.Name => CreateUsageAnalytics(),
        SystemsFixture.InventoryName => CreateSystems(empty: false),
        SystemsFixture.EmptyName => CreateSystems(empty: true),
        ThemesFixture.ScenarioName => CreateThemes(),
        SystemAgentFixture.Name => CreateAskOpenClaw(),
        "accessibility-baseline" => CreateAccessibilityBaseline(),
        _ => throw new ArgumentException("Unknown fixture scenario.", nameof(name))
    };

    public static GatewayScenario CreateUpdateRestart(string runId, bool firstReceiptUnavailable = false)
    {
        var setup = CreateSystems(empty: false);
        var reads = new Dictionary<string, JsonElement>(setup._reads, StringComparer.Ordinal)
        {
            ["update.runs.get"] = JsonSerializer.SerializeToElement(new
            {
                run = new { runId, status = "succeeded", updatedAtMs = 100L },
            }),
        };
        return new(setup._sessions, reads, systems: setup._systems)
        {
            _unavailableUpdateReceipt = firstReceiptUnavailable ? 1 : 0,
        };
    }

    /// <summary>Synthetic session dashboards: gallery rows, boards, widget documents, and a sandbox proxy.</summary>
    public static GatewayScenario CreateDashboards()
    {
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, boards: new FixtureBoards());
    }

    /// <summary>Synthetic usage analytics with provider plans. <see cref="UsageAnalytics"/> switches modes.</summary>
    public static GatewayScenario CreateUsageAnalytics(UsageAnalyticsMode mode = UsageAnalyticsMode.Populated, bool completeDailyCoverage = false)
    {
        var browse = CreateBrowse();
        var usage = new UsageAnalyticsFixture(richProviders: true, completeDailyCoverage: completeDailyCoverage) { Mode = mode };
        return new(browse._sessions, browse._reads, usageAnalytics: usage);
    }

    /// <summary>Usage analytics replies for this scenario.</summary>
    public UsageAnalyticsFixture UsageAnalytics { get; }

    /// <summary>Systems inventory: machines, pairings and statistics. Mutations remain rejected.</summary>
    public static GatewayScenario CreateSystems(bool empty)
    {
        var browse = CreateBrowse();
        var sessions = empty
            ? browse._sessions
            : browse._sessions.Select(s => s with { Row = SystemsFixture.DecorateSession(s.Key, s.Row) }).ToArray();
        var reads = browse._reads.Where(read => !SystemsFixture.Methods.Contains(read.Key, StringComparer.Ordinal))
            .ToDictionary(read => read.Key, read => read.Value, StringComparer.Ordinal);
        return new(sessions, reads, systems: new SystemsFixture(empty));
    }

    /// <summary>Read-only Gateway theme catalog with plugin and imported themes. Selection is never written.</summary>
    public static GatewayScenario CreateThemes()
    {
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, themes: new ThemesFixture());
    }

    /// <summary>Ask OpenClaw: the Gateway setup and repair helper over <c>openclaw.chat</c>, with scripted replies.</summary>
    public static GatewayScenario CreateAskOpenClaw(SystemAgentFixture? helper = null)
    {
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, systemAgent: helper ?? new SystemAgentFixture());
    }

    public static GatewayScenario CreateInteractive()
    {
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, interactive: true);
    }

    /// <summary>Read-only health data that lets the real app publish an actionable channel reminder.</summary>
    public static GatewayScenario CreateChannelIssue(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        var browse = CreateBrowse();
        var reads = new Dictionary<string, JsonElement>(browse._reads, StringComparer.Ordinal);
        var health = JsonNode.Parse(reads["health"].GetRawText())!.AsObject();
        health["channels"] = JsonSerializer.SerializeToNode(new
        {
            slack = new { configured = true, running = false, lastError = error }
        });
        health["channelOrder"] = JsonSerializer.SerializeToNode(new[] { "slack" });
        reads["health"] = JsonSerializer.SerializeToElement(health);
        return new(browse._sessions, reads);
    }

    public static GatewayScenario CreateSearchNavigation(bool includeUnrenderableSection = false)
    {
        var browse = CreateBrowse();
        var reads = new Dictionary<string, JsonElement>(browse._reads, StringComparer.Ordinal);
        var schema = JsonNode.Parse(reads["config.schema"].GetRawText())!.AsObject();
        var fields = new JsonObject();
        for (var index = 1; index <= 8; index++)
            fields[$"field{index}"] = new JsonObject
            {
                ["type"] = "string",
                ["title"] = $"Fixture navigation field {index}",
                ["default"] = "unchanged"
            };
        schema["schema"]!["properties"]!["optionalNavigation"] =
            new JsonObject { ["type"] = "object", ["properties"] = fields };
        if (includeUnrenderableSection)
            schema["schema"]!["properties"]!["unrenderableNavigation"] = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["field8"] = new JsonObject { ["type"] = "string", ["title"] = "Unrenderable navigation field" }
                }
            };
        reads["config.schema"] = JsonSerializer.SerializeToElement(schema);
        reads["skills.status"] = JsonSerializer.SerializeToElement(new { skills = Array.Empty<object>() });
        return new(browse._sessions, reads);
    }

    public void RenameSession(string sessionKey, string label, long? updatedAt = null)
    {
        lock (_sessionChanges)
        {
            var session = FindSession(sessionKey);
            var row = _sessionChanges.TryGetValue(sessionKey, out var changed)
                ? changed?.DeepClone().AsObject() : JsonSerializer.SerializeToNode(session.Row)!.AsObject();
            if (row is null) throw new InvalidOperationException("The synthetic session was removed.");
            row["label"] = label;
            if (updatedAt.HasValue) row["updatedAt"] = updatedAt.Value;
            _sessionChanges[sessionKey] = row;
        }
    }

    public static GatewayScenario CreateContextUsage(ContextUsageFixture contextUsage)
    {
        ArgumentNullException.ThrowIfNull(contextUsage);
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, contextUsage: contextUsage);
    }

    /// <summary>Explicit synthetic setup replies only. The host never executes provider or package operations.</summary>
    public static GatewayScenario CreateNativeSetup(Func<string, JsonElement, object> responder, bool advertiseSetup = true,
        bool allowSessionMutations = false)
    {
        var browse = CreateBrowse();
        return new(browse._sessions, browse._reads, responder, advertiseSetup,
            allowSessionMutations: allowSessionMutations);
    }

    /// <summary>Synthetic historical Talk rows, not a recording of a user's conversation.</summary>
    public static GatewayScenario CreateFractionalVoiceHistory()
    {
        var browse = CreateBrowse();
        var texts = Enumerable.Range(1, 30)
            .Select(number => number == 30 ? VoiceFinalSentinel : $"Fixture voice history message {number:D2}.")
            .ToArray();
        var voice = CreateSession(VoiceSessionKey, VoiceTitle, "main", "realtime-voice", 5, texts);
        var messages = voice.Messages.Select((message, index) =>
        {
            var row = JsonNode.Parse(message.GetRawText())!.AsObject();
            if (index >= 12)
            {
                row["timestamp"] = 1791257718360.176 + index * 1000;
                row["api"] = "realtime";
                row["model"] = "realtime-voice";
                row["provenance"] = new JsonObject { ["kind"] = "realtime_voice", ["sourceChannel"] = "talk" };
                if (index % 2 == 0)
                    row["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = texts[index] });
            }
            return JsonSerializer.SerializeToElement(row);
        }).ToArray();
        return new([.. browse._sessions, voice with { Messages = messages }], browse._reads);
    }

    public const string ProgressSessionKey = "agent:main:dashboard:fixture-progress";
    public const string ProgressSessionTitle = "Fixture: progress conversation";

    public static GatewayScenario CreateChatProgress()
    {
        var browse = CreateBrowse(allowChatSend: true);
        var progress = CreateSession(ProgressSessionKey, ProgressSessionTitle, "main", "browse", browse._sessions.Length, []);
        return new([.. browse._sessions, progress], browse._reads, allowChatSend: true);
    }

    public static GatewayScenario CreateBrowse(bool allowAgentCreation = false, bool requireAgentSelection = false,
        bool allowSessionMutations = false, bool allowChatSend = false, bool publishedModelCatalog = false)
    {
        Session[] sessions =
        [
            CreateSession(MainSessionKey, MainTitle, "main", "browse", 0,
                ["Can we browse the synthetic Gateway?", MainSentinel]),
            CreateSession(LongSessionKey, LongTitle, "main", "browse", 1,
                Enumerable.Range(1, LongMessageCount).Select(LongMessage).ToArray()),
            CreateSession(OtherSessionKey, OtherTitle, "research", "worker", 2,
                ["What did the synthetic research find?", OtherSentinel, "No provider was contacted.", OtherSentinel]),
            CreateSession(EmptySessionKey, EmptyTitle, "main", "browse", 3, []),
            CreateSession(EdgeSessionKey, EdgeTitle, "research", "research", 4,
                ["These message IDs also exist in other sessions.", EdgeSentinel])
        ];
        var config = JsonSerializer.SerializeToElement(new
        {
            agents = new
            {
                defaults = new { model = new { primary = "fixture/browse" }, workspace = "/fixture/workspace" },
                list = new[]
                {
                    new { id = "main", name = "Fixture Main", model = "fixture/browse" },
                    new { id = "research", name = "Fixture Research", model = "fixture/research" }
                }
            },
            gateway = new { mode = "local", bind = "loopback" },
            session = new { scope = "per-sender" },
            messages = new { responsePrefix = "Fixture" }
        });
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                agents = new
                {
                    type = "object",
                    properties = new
                    {
                        defaults = new
                        {
                            type = "object",
                            properties = new
                            {
                                model = new
                                {
                                    type = "object",
                                    properties = new { primary = new { type = "string", title = "Default model" } }
                                },
                                workspace = new { type = "string", title = "Synthetic workspace" }
                            }
                        },
                        list = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    id = new { type = "string" }, name = new { type = "string" },
                                    model = new { type = "string" }
                                }
                            }
                        }
                    }
                },
                gateway = new
                {
                    type = "object",
                    properties = new { mode = new { type = "string" }, bind = new { type = "string" } }
                },
                session = new { type = "object", properties = new { scope = new { type = "string" } } },
                messages = new { type = "object", properties = new { responsePrefix = new { type = "string" } } }
            }
        });
        var configHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.GetRawText()))).ToLowerInvariant();
        var reads = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["users.self"] = JsonSerializer.SerializeToElement(new
            {
                profile = new { id = OwnerProfileId, displayName = "Fixture Owner", emails = new[] { "owner@example.test" } }
            }),
            ["health"] = JsonSerializer.SerializeToElement(new
            {
                ok = true, ts = Epoch.ToUnixTimeMilliseconds(), durationMs = 0,
                channels = new { }, channelOrder = Array.Empty<string>(),
                defaultAgentId = "main",
                agents = new[] { new { agentId = "main", isDefault = true }, new { agentId = "research", isDefault = false } }
            }),
            ["agents.list"] = JsonSerializer.SerializeToElement(new
            {
                defaultId = "main", mainKey = "main", scope = "per-sender",
                selectionRequired = requireAgentSelection,
                agents = new[]
                {
                    new { id = "main", name = "Fixture Main", workspace = "/fixture/workspace", identity = new { name = "Fixture Main" } },
                    new { id = "research", name = "Fixture Research", workspace = "/fixture/research", identity = new { name = "Fixture Research" } }
                }
            }),
            ["node.list"] = JsonSerializer.SerializeToElement(new { ts = Epoch.ToUnixTimeMilliseconds(), nodes = Array.Empty<object>() }),
            ["question.list"] = JsonSerializer.SerializeToElement(new { questions = Array.Empty<object>() }),
            ["projects.list"] = JsonSerializer.SerializeToElement(new { projects = Array.Empty<object>(), recents = Array.Empty<object>() }),
            ["environments.list"] = JsonSerializer.SerializeToElement(new
            {
                environments = new[]
                {
                    new { id = "gateway:fixture", type = "local", label = "Fixture Gateway", status = "available" }
                }
            }),
            ["node.pair.list"] = JsonSerializer.SerializeToElement(new { pending = Array.Empty<object>(), paired = Array.Empty<object>() }),
            ["device.pair.list"] = JsonSerializer.SerializeToElement(new { pending = Array.Empty<object>(), paired = Array.Empty<object>() }),
            ["question.list"] = JsonSerializer.SerializeToElement(new { questions = Array.Empty<object>() }),
            ["usage.status"] = JsonSerializer.SerializeToElement(new
            {
                updatedAt = Epoch.ToUnixTimeMilliseconds(), providers = Array.Empty<object>()
            }),
            ["commands.list"] = JsonSerializer.SerializeToElement(new
            {
                commands = new[]
                {
                    new
                    {
                        name = "help", description = "Show available commands (fixture browsing only).",
                        source = "native", scope = "text", acceptsArgs = false, args = Array.Empty<object>()
                    }
                }
            }),
            ["config.get"] = JsonSerializer.SerializeToElement(new
            {
                path = "/fixture/openclaw.json", exists = true, raw = config.GetRawText(),
                parsed = config, config, valid = true, hash = configHash,
                issues = Array.Empty<object>(), warnings = Array.Empty<object>(), legacyIssues = Array.Empty<object>()
            }),
            ["config.schema"] = JsonSerializer.SerializeToElement(new
            {
                schema, uiHints = new Dictionary<string, object>
                {
                    ["agents"] = new { label = "Fixture agents", group = "Agents", order = 10 },
                    ["gateway"] = new { label = "Fixture Gateway", group = "Gateway", order = 20 }
                },
                version = "fixture-1", generatedAt = Epoch.ToString("O")
            })
        };
        return new GatewayScenario(sessions, reads, allowAgentCreation: allowAgentCreation,
            allowSessionMutations: allowSessionMutations, allowChatSend: allowChatSend,
            publishedModelCatalog: publishedModelCatalog);
    }

    public static GatewayScenario CreatePluginLinkReaderRefresh(string[]? operatorScopes = null)
    {
        var browse = CreateBrowse();
        var reads = new Dictionary<string, JsonElement>(browse._reads, StringComparer.Ordinal)
        {
            ["plugins.uiDescriptors"] = JsonSerializer.SerializeToElement(new
            {
                ok = true,
                descriptors = Array.Empty<object>(),
                methods = new[] { "plugins.uiDescriptors" },
                controlUiLinkReaders = Array.Empty<object>(),
            }),
        };
        return new GatewayScenario(browse._sessions, reads, operatorScopes: operatorScopes);
    }

    /// <summary>
    /// Creates a browse fixture with a profile whose avatar eligibility is resolved by the Gateway.
    /// It intentionally omits hasAvatar; when email is null, it also omits emails.
    /// </summary>
    public static GatewayScenario CreateBrowseWithOwnerProfile(string profileId, string displayName, string? email = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var browse = CreateBrowse();
        var reads = browse._reads.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var profile = new JsonObject
        {
            ["id"] = profileId,
            ["displayName"] = displayName,
        };
        if (email is not null)
            profile["emails"] = new JsonArray(JsonValue.Create(email));
        reads["users.self"] = JsonSerializer.SerializeToElement(new JsonObject { ["profile"] = profile });
        return new GatewayScenario(browse._sessions, reads);
    }

    internal object CreateHello(string connectionId, string role = "operator")
    {
        if (role is not ("operator" or "node"))
            throw new ArgumentOutOfRangeException(nameof(role));
        var grantedScopes = role == "node"
            ? Array.Empty<string>()
            : _operatorScopes ?? (_inboxFeed is not null
                ? (_allowChatSend ? new[] { "operator.read", "operator.approvals", "operator.write" }
                    : new[] { "operator.read", "operator.approvals" })
                : IsInteractive
                    ? new[] { "operator.read", "operator.write", "operator.sessions.read", "operator.sessions.write", "operator.questions", "operator.approvals" }
                    : _hubMethods is not null ? (_hubReadOnly ? new[] { "operator.read" } : new[] { "operator.admin", "operator.write", "operator.read" })
                    : _contextUsage is not null || _accessibilityBaseline ? new[] { "operator.read", "operator.write" }
                    : _systems is not null ? new[] { "operator.admin", "operator.read", "operator.pairing" }
                    : TaskSuggestions is not null ? new[] { "operator.admin", "operator.read", "operator.write" }
                    : _themes is not null ? new[] { "operator.read", "operator.sessions.read" }
                    : _systemAgent is not null ? new[] { "operator.admin", "operator.read", "operator.write" }
                    : _allowAgentCreation || _allowSessionMutations || (_cronJobs is not null && !CronReadOnly)
                        ? new[] { "operator.admin", "operator.read" }
                        : new[] { _setup is null ? "operator.read" : "operator.admin" });
        var hello = new
        {
            type = GatewayProtocolContract.HelloOkType,
            protocol = ProtocolVersion,
            server = new { version = "fixture-1", connId = connectionId },
            features = new
            {
                methods = IsInteractive ? ReadMethods.Concat(InteractiveGatewayRuntime.Methods).Distinct().ToArray()
                    : _contextUsage is not null ? ReadMethods.Concat(["chat.send"]).ToArray() : ReadMethods,
                events = _inboxFeed is not null
                    ? new[] { "connect.challenge", "sessions.changed", "agent", "chat", "cron", "exec.approval.requested",
                        "plugin.approval.requested", "openclaw.approval.requested" }
                    : IsInteractive
                    ? new[] { "connect.challenge", "sessions.changed", "agent", "chat", "question.requested", "question.resolved", "exec.approval.requested", "exec.approval.resolved" }
                    : _contextUsage is not null ? new[] { "connect.challenge", "sessions.changed", "agent", "chat" }
                    : _systems is not null ? new[] { "connect.challenge", "sessions.changed", "agent" }.Concat(SystemsFixture.Events).ToArray()
                    : _themes is not null ? new[] { "connect.challenge", "sessions.changed", "agent" }.Concat(ThemesFixture.Events).ToArray()
                    : new[] { "connect.challenge", "sessions.changed", "agent" },
                capabilities = TaskSuggestions is not null
                    ? new[] { "session-scoped-model-catalog", "taskSuggestions.acceptModes" }
                    : _publishedModelCatalog
                    ? new[] { "session-scoped-model-catalog", "published-model-catalog" }
                    : _systemAgent is not null
                    ? new[] { "session-scoped-model-catalog", SystemAgentFixture.WizardCancelCapability }
                    : new[] { "session-scoped-model-catalog" },
            },
            snapshot = new
            {
                presence = _systems?.Presence() ?? Array.Empty<object>(), health = _reads["health"],
                sessionDefaults = new { defaultAgentId = "main", mainKey = "main", mainSessionKey = MainSessionKey, scope = "per-sender" }
            },
            auth = new
            {
                role,
                scopes = grantedScopes
            },
            policy = new { maxPayload = 1_048_576, maxBufferedBytes = 1_048_576, tickIntervalMs = 30_000 }
        };
        if ((_boards is null || role != "operator") && !_reads.ContainsKey("plugins.uiDescriptors"))
            return hello;
        // Add event capabilities only for scenarios that exercise their matching read surface.
        var dashboardHello = JsonSerializer.SerializeToNode(hello)!.AsObject();
        var features = dashboardHello["features"]!.AsObject();
        if (_reads.ContainsKey("plugins.uiDescriptors"))
            features["events"] = new JsonArray([.. features["events"]!.AsArray().Select(e => e!.DeepClone()),
                JsonValue.Create("plugins.changed"), JsonValue.Create("plugins.controlUi.changed")]);
        if (_boards is null || role != "operator")
            return dashboardHello;
        features["events"] = new JsonArray([.. features["events"]!.AsArray().Select(e => e!.DeepClone()),
            .. FixtureBoards.Events.Select(e => (JsonNode)JsonValue.Create(e))]);
        dashboardHello["controlUiWidgetKinds"] = JsonSerializer.SerializeToNode(FixtureBoards.HelloWidgetKinds());
        dashboardHello["auth"]!["scopes"] = new JsonArray("operator.read", "operator.write", "operator.approvals");
        return dashboardHello;
    }

    internal bool ContainsSession(string key)
    {
        lock (_sessionChanges)
            return _sessions.Any(s => s.Key == key) || _createdSessions.ContainsKey(key) || _boards?.SessionKeys.Contains(key) == true;
    }

    internal bool ContainsChatRun(string sessionKey, string runId)
    {
        lock (_chatRuns)
            return _chatRuns.TryGetValue(runId, out var owner) && owner == sessionKey;
    }

    internal string[] ChatRunIds(string sessionKey)
    {
        lock (_chatRuns)
            return _chatRuns.Where(pair => pair.Value == sessionKey).Select(pair => pair.Key).ToArray();
    }

    internal object Respond(string method, JsonElement parameters, Func<string, bool>? containsModelSession = null)
    {
        if (TaskSuggestions is not null && FixtureTaskSuggestions.Methods.Contains(method, StringComparer.Ordinal))
            return TaskSuggestions.Respond(method, parameters, () => CreateConversation(
                JsonSerializer.SerializeToElement(new { parentSessionKey = MainSessionKey })));
        if (RespondSessionsHub(method, parameters) is { } hubResponse)
            return hubResponse;
        if (_boards is not null && method == "board.get")
            return _boards.GetBoard(parameters);
        if (_boards is not null && method == "progressCard.get")
            return _boards.GetProgressCard(parameters);
        if (_boards is not null && method == "progressCard.refresh")
            return _boards.RefreshProgressCard(parameters);
        if (_boards is not null && method == "progressCard.put")
            return _boards.ClearProgressCard(parameters);
        if (_boards is not null && method == "sessions.list" && OptionalString(parameters, "source") == "dashboard")
            return _boards.ListSessions(parameters);
        if (_inboxFeed is not null)
        {
            if (method is "exec.approval.list" or "plugin.approval.list" or "openclaw.approval.list" or "models.authStatus")
                return _inboxFeed.Read(method, parameters);
            // operator.approvals is the upstream list-read scope, not permission to
            // turn this fixture into a decision server. No approval ID is issued here.
            if (method.EndsWith(".approval.resolve", StringComparison.Ordinal))
                throw new FixtureRequestException("FIXTURE_READ_ONLY", "Inbox feed approvals are read-only.");
            if (_allowChatSend && method == "chat.send")
                ValidateInboxQuestion(parameters);
        }
        if (IsCronMethod(method))
            return RespondCron(method, parameters);
        if (_contextUsage is not null && method == "chat.send")
            return _contextUsage.Send(parameters);
        if (_setup is not null && SetupMethods.Contains(method, StringComparer.Ordinal))
            return _setup(method, parameters);
        if (_allowAgentCreation && method is "agents.create" or "agents.list")
        {
            lock (_createdAgents)
            {
                if (method == "agents.create")
                {
                    ValidateProperties(parameters, "name", "workspace");
                    var name = RequiredString(parameters, "name");
                    var workspace = RequiredString(parameters, "workspace");
                    if (_createdAgents.Count > 0)
                        throw new FixtureRequestException("INVALID_REQUEST", "Fixture agent already exists.");
                    _createdAgents.Add(new { id = "fixture-created", name, identity = new { name } });
                    return new { ok = true, agentId = "fixture-created", name, workspace };
                }
                ValidateProperties(parameters);
                return new
                {
                    defaultId = "main", mainKey = "main", scope = "per-sender",
                    selectionRequired = _reads["agents.list"].GetProperty("selectionRequired").GetBoolean(),
                    agents = _reads["agents.list"].GetProperty("agents").EnumerateArray().Cast<object>()
                        .Concat(_createdAgents).ToArray()
                };
            }
        }
        if (method == "update.runs.get" && _reads.TryGetValue(method, out var updateRun))
        {
            ValidateProperties(parameters, "runId");
            if (RequiredString(parameters, "runId") != updateRun.GetProperty("run").GetProperty("runId").GetString())
                return new { run = (object?)null };
            if (Interlocked.Exchange(ref _unavailableUpdateReceipt, 0) != 0)
                throw new FixtureRequestException("UNAVAILABLE", "Update receipt store is starting.");
            return updateRun;
        }
        if (method == "agent.identity.get")
            return AgentIdentity(parameters);
        if (method == "exec.approval.resolve")
            return ResolveApproval(parameters);
        if (_systems is not null && _systems.Handles(method))
            return _systems.Respond(method, parameters);
        if (_themes is not null && _themes.Handles(method))
            return _themes.Respond(method, parameters);
        if (_systemAgent is not null && _systemAgent.Handles(method))
            return _systemAgent.Respond(method, parameters);
        if (_sessionDetailsResetSupported && method == "sessions.reset")
        {
            ValidateProperties(parameters, "key");
            var key = RequiredString(parameters, "key");
            if (!ContainsSession(key))
                throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session.");
            return new { ok = true, key };
        }
        if (_allowSessionMutations && method == "sessions.create")
            return CreateConversation(parameters);
        if (_allowSessionMutations && method is "sessions.patch" or "sessions.delete")
            return MutateSession(method, parameters);
        if (_allowSessionMutations && method == "sessions.reset")
        {
            var key = RequiredString(parameters, "key");
            if (!ContainsSession(key))
                throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session.");
            return new { ok = true, key };
        }
        if (_allowChatSend && method == "chat.send")
        {
            var sessionKey = RequiredString(parameters, "sessionKey");
            if (!ContainsSession(sessionKey))
                throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session.");
            var runId = $"fixture-chat-{Interlocked.Increment(ref _chatSendCount)}";
            lock (_chatRuns)
                _chatRuns.Add(runId, sessionKey);
            return new { runId, status = "started" };
        }
        if (_allowChatSend && method == "chat.abort")
        {
            ValidateProperties(parameters, "sessionKey", "runId");
            var sessionKey = RequiredString(parameters, "sessionKey");
            var runId = RequiredString(parameters, "runId");
            if (!ContainsChatRun(sessionKey, runId))
                throw new FixtureRequestException("INVALID_PARAMS", "Chat run was not issued for this fixture session.");
            return new { ok = true, runId };
        }
        if (IsWrite(method))
            throw new FixtureRequestException("FIXTURE_READ_ONLY", "Fixture Gateway is read-only. This operation is not executed.");
        if (_accessibilityBaseline && method == "sessions.usage")
            return AccessibilitySessionsUsage(parameters);
        if (UsageAnalyticsFixture.Handles(method))
            return UsageAnalytics.Respond(method, parameters);
        if (method == "usage.status" && UsageAnalytics.RichProviders)
        {
            ValidateProperties(parameters);
            return UsageAnalyticsFixture.ProviderUsage();
        }
        return method switch
        {
            "sessions.list" => ListSessions(parameters),
            "sessions.search" => SearchSessions(parameters),
            "sessions.subscribe" => Subscribe(parameters),
            "sessions.preview" => Preview(parameters),
            "chat.history" => History(parameters),
            "models.list" => Models(parameters, containsModelSession ?? ContainsSession),
            "usage.cost" => _accessibilityBaseline ? AccessibilityCost(parameters) : Cost(parameters),
            "usage.status" when _accessibilityBaseline => AccessibilityStatus(parameters),
            _ when _reads.ContainsKey(method) => Read(method, parameters),
            _ => throw new FixtureRequestException("METHOD_NOT_FOUND", "Unknown fixture Gateway method.", unexpected: true)
        };
    }

    private static object ResolveApproval(JsonElement p)
    {
        ValidateProperties(p, "id", "decision");
        _ = RequiredString(p, "id");
        var decision = RequiredString(p, "decision");
        if (decision is not ("allow-once" or "allow-always" or "deny"))
            throw new FixtureRequestException("INVALID_PARAMS", "Unsupported approval decision.");
        return new { ok = true, decision };
    }

    // Name only, like a configured agent without an avatar: the app then renders its generated face.
    private object AgentIdentity(JsonElement p)
    {
        ValidateProperties(p, "agentId");
        var agentId = RequiredString(p, "agentId");
        var roster = new List<JsonElement>();
        if (_reads.TryGetValue("agents.list", out var list))
            roster.AddRange(list.GetProperty("agents").EnumerateArray());
        lock (_createdAgents)
            roster.AddRange(_createdAgents.Select(agent => JsonSerializer.SerializeToElement(agent)));
        foreach (var agent in roster)
        {
            if (agent.GetProperty("id").GetString() == agentId)
                return new { agentId, name = agent.GetProperty("name").GetString() };
        }
        throw new FixtureRequestException("INVALID_REQUEST", $"Unknown agent id \"{agentId}\"");
    }

    private object ListSessions(JsonElement p)
    {
        ValidateProperties(p, "agentId", "limit", "offset", "activeMinutes", "includeGlobal", "includeUnknown", "includeDerivedTitles", "includeLastMessage", "archived",
            "search", "source", "configuredAgentsOnly", "excludeSubagents", "excludeCron", "excludeSystem", "excludeDock", "spawnedBy");
        var agent = OptionalString(p, "agentId");
        if (agent is not null && agent is not ("main" or "research"))
            throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture agentId.");
        // Like the Gateway (session-utils-list.ts defaultLimit), an unbounded request returns one 100-row page.
        var limit = PositiveInt(p, "limit", 100);
        var offset = PositiveInt(p, "offset", 0);
        var activeMinutes = PositiveInt(p, "activeMinutes", int.MaxValue);
        foreach (var flag in new[] { "includeGlobal", "includeUnknown", "includeDerivedTitles", "includeLastMessage",
            "configuredAgentsOnly", "excludeSubagents", "excludeCron", "excludeSystem", "excludeDock" })
            OptionalBoolean(p, flag);
        _ = OptionalString(p, "source");
        var spawnedBy = OptionalString(p, "spawnedBy");
        if (spawnedBy is not null && offset > 0 && FailLaterSpawnedSessionPages)
            throw new FixtureRequestException("UNAVAILABLE", "Synthetic later spawned-session page failure.");
        _ = OptionalBoolean(p, "excludeDock");
        var search = OptionalString(p, "search");
        JsonObject[] rows;
        int totalCount;
        lock (_sessionChanges)
        {
            var filtered = _sessions.Concat(_createdSessions.Values).Where(s => agent is null || s.AgentId == agent)
                .Where(s => Epoch.ToUnixTimeMilliseconds() - s.UpdatedAt <= (long)activeMinutes * 60_000)
                .Select(s => _sessionChanges.TryGetValue(s.Key, out var changed)
                    ? changed?.DeepClone().AsObject() : JsonSerializer.SerializeToNode(s.Row)!.AsObject())
                .OfType<JsonObject>()
                .Where(row => (row["archived"]?.GetValue<bool>() ?? false) == (OptionalBoolean(p, "archived") ?? false))
                .Where(row => spawnedBy is null || row["spawnedBy"]?.ToString() == spawnedBy)
                .Where(row => string.IsNullOrEmpty(search) || new[] { "label", "derivedTitle", "displayName", "key", "subject" }
                    .Any(field => row[field]?.ToString().Contains(search, StringComparison.OrdinalIgnoreCase) == true))
                .ToArray();
            totalCount = filtered.Length;
            rows = filtered.Skip(offset).Take(limit).ToArray();
        }
        var defaults = new { modelProvider = "fixture", model = "browse", contextTokens = 128_000 };
        var listing = spawnedBy is null
            ? JsonSerializer.SerializeToElement(new
            {
                ts = Epoch.ToUnixTimeMilliseconds(), count = rows.Length, defaults, sessions = rows
            })
            : JsonSerializer.SerializeToElement(new
            {
                ts = Epoch.ToUnixTimeMilliseconds(), count = rows.Length, totalCount,
                hasMore = offset + rows.Length < totalCount,
                nextOffset = offset + rows.Length,
                defaults, sessions = rows
            });
        return _contextUsage?.List(listing) ?? (object)listing;
    }

    private object SearchSessions(JsonElement p)
    {
        ValidateProperties(p, "query", "limit", "scope");
        var query = RequiredString(p, "query");
        var limit = PositiveInt(p, "limit", 25);
        if (query.Length > 4096 || limit > 25)
            throw new FixtureRequestException("INVALID_PARAMS", "Search bounds exceeded.");
        var scope = p.GetProperty("scope");
        ValidateProperties(scope, "includeGlobal", "includeUnknown", "configuredAgentsOnly",
            "excludeSubagents", "excludeCron", "excludeSystem", "excludeDock");
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        lock (_sessionChanges)
        {
            var hits = _sessions.Where(session =>
                    !_sessionChanges.TryGetValue(session.Key, out var changed) ||
                    changed is not null && !(changed["archived"]?.GetValue<bool>() ?? false))
                .SelectMany(session => session.Texts.Select((text, index) => new { session, text, index }))
                .Where(hit => hit.session.Messages[hit.index].GetProperty("role").GetString() is "user" or "assistant" &&
                    terms.All(term => hit.text.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .Take(limit).ToArray();
            return new
            {
                results = hits.Select(hit => new
                {
                    sessionKey = hit.session.Key, sessionId = hit.session.Id,
                    messageId = hit.session.Messages[hit.index].GetProperty("__openclaw").GetProperty("id").GetString(),
                    role = hit.session.Messages[hit.index].GetProperty("role").GetString(),
                    timestamp = hit.session.Messages[hit.index].GetProperty("timestamp").GetInt64(),
                    snippet = hit.text, score = 1.0
                }),
                sessions = hits.Select(hit => hit.session).DistinctBy(session => session.Key).Select(session => session.Row),
                indexing = false, truncated = false, archivedTranscriptsExcluded = 0
            };
        }
    }

    private object CreateConversation(JsonElement p)
    {
        ValidateProperties(p, "parentSessionKey", "emitCommandHooks", "succeedsParent", "agentId");
        var parent = p.TryGetProperty("parentSessionKey", out _)
            ? FindSession(RequiredString(p, "parentSessionKey"))
            : p.TryGetProperty("agentId", out _)
                ? _sessions.FirstOrDefault(session => session.AgentId == RequiredString(p, "agentId"))
                    ?? throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture agent.")
                : FindSession(MainSessionKey);
        OptionalBoolean(p, "emitCommandHooks");
        if (OptionalBoolean(p, "succeedsParent") == true)
            throw new FixtureRequestException("INVALID_PARAMS", "The fixture only supports parallel session creation.");
        lock (_sessionChanges)
        {
            var number = _createdSessions.Count + 1;
            var key = $"agent:{parent.AgentId}:fixture-created-{number}";
            var session = CreateSession(key, $"Fixture: new conversation {number}", parent.AgentId,
                parent.Row.GetProperty("model").GetString()!, _sessions.Length + _createdSessions.Count, []);
            _createdSessions.Add(key, session);
            return new { key, sessionId = session.Id };
        }
    }

    private object MutateSession(string method, JsonElement p)
    {
        var delete = method == "sessions.delete";
        ValidateProperties(p, delete ? ["key", "deleteTranscript"] :
            ["key", "label", "pinned", "unread", "archived", "expectedMarkedUnreadAt", "expectedSessionId"]);
        var key = RequiredString(p, "key");
        if (key == MainSessionKey && (delete || (OptionalBoolean(p, "archived") ?? false)))
            throw new FixtureRequestException("INVALID_PARAMS", "The main fixture session cannot be removed.");
        lock (_sessionChanges)
        {
            var row = _sessionChanges.TryGetValue(key, out var changed)
                ? changed?.DeepClone().AsObject() : JsonSerializer.SerializeToNode(FindSession(key).Row)!.AsObject();
            if (row is null)
                throw new FixtureRequestException("INVALID_PARAMS", "The fixture session was deleted.");
            if (delete)
            {
                _sessionChanges[key] = null;
                return new { ok = true, key, deleted = true };
            }
            // Mirrors the Gateway's lifecycle admission: archive and unarchive must name the observed session.
            var expectedSessionId = OptionalString(p, "expectedSessionId");
            if (OptionalBoolean(p, "archived") is not null && expectedSessionId is null)
                throw new FixtureRequestException("INVALID_REQUEST", $"expectedSessionId required for session lifecycle patch: {key}");
            if (expectedSessionId is not null && expectedSessionId != row["sessionId"]?.GetValue<string>())
                throw new FixtureRequestException("INVALID_REQUEST", $"Session {key} changed before patch. Retry.");
            foreach (var field in new[] { "label", "pinned", "unread", "archived" })
                if (p.TryGetProperty(field, out var value))
                    row[field] = JsonNode.Parse(value.GetRawText());
            _sessionChanges[key] = row;
            return new { ok = true, key };
        }
    }

    private object History(JsonElement p)
    {
        ValidateProperties(p, "sessionKey", "limit");
        var session = FindSession(RequiredString(p, "sessionKey"));
        var limit = PositiveInt(p, "limit", LongMessageCount);
        if (_contextUsage is not null && session.Key == ContextUsageFixture.SessionKey)
            return _contextUsage.History(session.Id, limit);
        return new
        {
            sessionKey = session.Key, sessionId = session.Id,
            messages = session.Messages.TakeLast(limit).ToArray(), thinkingLevel = "off"
        };
    }

    private object Preview(JsonElement p)
    {
        ValidateProperties(p, "keys", "limit", "maxChars");
        if (!p.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() == 0)
            throw new FixtureRequestException("INVALID_PARAMS", "keys must be a nonempty array.");
        var sessions = keys.EnumerateArray().Select(key => key.ValueKind == JsonValueKind.String
            ? FindSession(key.GetString()!)
            : throw new FixtureRequestException("INVALID_PARAMS", "keys must contain session key strings.")).ToArray();
        var limit = PositiveInt(p, "limit", 12);
        var maxChars = PositiveInt(p, "maxChars", 240);
        return new
        {
            ts = Epoch.ToUnixTimeMilliseconds(),
            previews = sessions.Select(s => new
            {
                key = s.Key, status = s.Messages.Length == 0 ? "empty" : "ok",
                items = s.Texts.TakeLast(limit).Select((text, index) => new
                {
                    role = s.Messages[s.Messages.Length - Math.Min(limit, s.Messages.Length) + index].GetProperty("role").GetString(),
                    text = text[..Math.Min(text.Length, maxChars)]
                }).ToArray()
            }).ToArray()
        };
    }

    private static object Subscribe(JsonElement p)
    {
        ValidateProperties(p);
        return new { ok = true };
    }

    private object Models(JsonElement p, Func<string, bool> containsSession)
    {
        ValidateProperties(p, "view", "sessionKey", "includeDetails");
        var view = OptionalString(p, "view") ?? "default";
        if (view is not ("default" or "configured" or "all"))
            throw new FixtureRequestException("INVALID_PARAMS", "view must be default, configured or all.");
        var sessionKey = OptionalString(p, "sessionKey");
        if (sessionKey is not null && !containsSession(sessionKey))
            throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session key.");
        OptionalBoolean(p, "includeDetails");
        if (!_publishedModelCatalog && p.TryGetProperty("includeDetails", out _))
            throw new FixtureRequestException("INVALID_PARAMS", "Fixture does not advertise published-model-catalog.");
        if (sessionKey == EdgeSessionKey)
        {
            // Configured reads retain current-model metadata without granting manual selection.
            return new
            {
                models = view == "default" ? [] : new[]
                {
                    new
                    {
                        id = "research", name = "Fixture Retained Research", provider = "fixture",
                        contextWindow = 64_000, configured = true, available = true,
                        manualSelectionAllowed = false,
                        thinkingLevels = new[] { new { id = "high", label = "High" } },
                    },
                }
            };
        }
        if (sessionKey == OtherSessionKey)
        {
            return new
            {
                models = new[]
                {
                    new { id = "worker", name = "Fixture Worker", provider = "fixture", contextWindow = 96_000, configured = true, available = true, @default = true },
                }
            };
        }
        return new
        {
            models = new[]
            {
                new { id = "browse", name = "Fixture Browse", provider = "fixture", contextWindow = 128_000, configured = true, available = true, @default = true },
                new { id = "research", name = "Fixture Research", provider = "fixture", contextWindow = 64_000, configured = true, available = true, @default = false }
            }
        };
    }

    private static object Cost(JsonElement p)
    {
        ValidateProperties(p, "days");
        var days = PositiveInt(p, "days", 30);
        return new
        {
            updatedAt = Epoch.ToUnixTimeMilliseconds(), days, daily = Array.Empty<object>(),
            totals = new { input = 0, output = 0, cacheRead = 0, cacheWrite = 0, totalTokens = 0, totalCost = 0, missingCostEntries = 0 }
        };
    }

    private JsonElement Read(string method, JsonElement p)
    {
        ValidateProperties(p, method switch
        {
            "health" => ["deep", "probe"],
            "skills.status" => ["agentId"],
            "sessions.describe" => ["key", "agentId", "includeDerivedTitles"],
            "sessions.processes.list" => ["key", "agentId"],
            "sessions.diff" => ["sessionKey", "agentId", "scope", "summaryOnly", "poll"],
            "artifacts.list" => ["sessionKey", "agentId", "messageRole"],
            "artifacts.download" => ["sessionKey", "artifactId", "agentId"],
            _ => []
        });
        if (method == "health")
        {
            OptionalBoolean(p, "deep");
            OptionalBoolean(p, "probe");
        }
        else if (method == "skills.status")
        {
            var agent = OptionalString(p, "agentId");
            if (agent is not null and not ("main" or "research"))
                throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture agentId.");
        }
        else if (method is "sessions.describe" or "sessions.processes.list")
        {
            ValidateSessionDetailsTarget(p, "key", "agentId");
            if (method == "sessions.describe")
                OptionalBoolean(p, "includeDerivedTitles");
        }
        else if (method == "sessions.diff")
        {
            ValidateSessionDetailsTarget(p, "sessionKey", "agentId");
            if (OptionalString(p, "scope") != "uncommitted"
                || OptionalBoolean(p, "summaryOnly") != true
                || OptionalBoolean(p, "poll") != true)
                throw new FixtureRequestException("INVALID_PARAMS", "Unsupported fixture diff request.");
        }
        else if (method == "artifacts.list")
        {
            ValidateSessionDetailsTarget(p, "sessionKey", "agentId");
            if (OptionalString(p, "messageRole") != "assistant")
                throw new FixtureRequestException("INVALID_PARAMS", "Unsupported fixture artifact role.");
        }
        else if (method == "artifacts.download")
        {
            if (RequiredString(p, "sessionKey") != MainSessionKey
                || OptionalString(p, "agentId") is { } agent && agent != "main")
                throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture artifact session.");
            _ = RequiredString(p, "artifactId");
        }
        if (method == "sessions.processes.list" && SessionDetailsProcessesErrorCode is { } processError)
            throw new FixtureRequestException(processError, "Synthetic process read failure.");
        if (method == "sessions.diff")
            return ReadSessionDetailsDiff();
        if (method == "artifacts.download")
            return ReadSessionDetailsArtifact(p);
        return _reads[method];
    }

    private static void ValidateSessionDetailsTarget(JsonElement p, string sessionName, string agentName)
    {
        if (RequiredString(p, sessionName) != MainSessionKey
            || OptionalString(p, agentName) is { } agent && agent != "main")
            throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session.");
    }

    private Session FindSession(string key)
    {
        lock (_sessionChanges)
            return _sessions.FirstOrDefault(s => s.Key == key) ?? _createdSessions.GetValueOrDefault(key)
                ?? throw new FixtureRequestException("INVALID_PARAMS", "Unknown fixture session key.");
    }

    private static bool IsWrite(string method) => method is
        "chat.send" or "chat.abort" or "chat.inject" or "config.set" or "config.patch" or "config.apply"
        or "sessions.patch" or "sessions.reset" or "sessions.delete" or "sessions.compact" or "sessions.create"
        or "sessions.compaction.branch" or "node.invoke" or "exec.approval.resolve" or "node.rename"
        or "node.pair.approve" or "node.pair.reject" or "node.pair.remove" or "device.pair.approve"
        or "device.pair.reject" or "device.token.rotate" or "device.token.revoke" or "update.run"
        or "cron.add" or "cron.update" or "cron.remove" or "cron.run"
        or "projects.add";

    internal static void ValidateProperties(JsonElement p, params string[] names)
    {
        if (p.ValueKind != JsonValueKind.Object)
            throw new FixtureRequestException("INVALID_PARAMS", "params must be an object.");
        if (p.EnumerateObject().Any(property => !names.Contains(property.Name, StringComparer.Ordinal)))
            throw new FixtureRequestException("INVALID_PARAMS", "Unsupported fixture request parameter.");
    }

    internal static string RequiredString(JsonElement p, string name) => OptionalString(p, name)
        ?? throw new FixtureRequestException("INVALID_PARAMS", $"Missing {name}.");

    internal static string? OptionalString(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new FixtureRequestException("INVALID_PARAMS", $"{name} must be a nonempty string.");
        return value.GetString();
    }

    internal static int PositiveInt(JsonElement p, string name, int fallback)
    {
        if (!p.TryGetProperty(name, out var value))
            return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result) || result <= 0)
            throw new FixtureRequestException("INVALID_PARAMS", $"{name} must be a positive integer.");
        return result;
    }

    private static bool? OptionalBoolean(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new FixtureRequestException("INVALID_PARAMS", $"{name} must be a boolean.");
        return value.GetBoolean();
    }

    private static Session CreateSession(string key, string title, string agent, string model, int index, string[] texts)
    {
        var id = $"00000000-0000-4000-8000-{index + 1:D12}";
        var updatedAt = Epoch.AddMinutes(-index).ToUnixTimeMilliseconds();
        var row = JsonSerializer.SerializeToElement(new
        {
            key, sessionId = id, agentId = agent, label = title, displayName = title, derivedTitle = title,
            kind = "direct", chatType = "direct", channel = "webchat", status = "idle", hasActiveRun = false,
            isBackground = false, isMain = key == MainSessionKey, model, modelProvider = "fixture",
            updatedAt, startedAt = Epoch.AddDays(-1).ToString("O"), thinkingLevel = "off",
            inputTokens = 120, outputTokens = 80, totalTokens = 200, contextTokens = 128_000
        });
        var messages = texts.Select((text, i) =>
        {
            var number = i + 1;
            var role = i % 2 == 0 ? "user" : "assistant";
            object content = text;
            if (key == LongSessionKey && number == 40)
            {
                content = new object[]
                {
                    new { type = "text", text },
                    new { type = "toolCall", id = "fixture-inert-tool", name = "fixture_inventory", arguments = new { shelf = "synthetic" } }
                };
            }
            if (key == LongSessionKey && number == 41)
            {
                role = "toolResult";
                content = new object[] { new { type = "text", text = text + "\nSynthetic inventory: 3 books. No command executed." } };
            }
            return JsonSerializer.SerializeToElement(new
            {
                role, content, timestamp = Epoch.AddHours(-6).AddMinutes(i).ToUnixTimeMilliseconds(),
                toolCallId = number == 41 && key == LongSessionKey ? "fixture-inert-tool" : null,
                toolName = number == 41 && key == LongSessionKey ? "fixture_inventory" : null,
                stopReason = number == 40 && key == LongSessionKey ? "toolUse" : "stop",
                __openclaw = new { id = i < 2 ? $"fixture-shared-{number:D3}" : $"{id}-message-{number:D3}", seq = number, kind = "message" }
            });
        }).ToArray();
        return new Session(key, id, agent, updatedAt, row, messages, texts);
    }

    private static string LongMessage(int number)
    {
        if (number == 1) return LongEarlySentinel;
        if (number == 120) return LongMiddleSentinel;
        if (number == LongMessageCount) return $"{LongFinalSentinel}\n\nThis is the actual last message, not a nearby row.\n\n{LongFinalLine}";
        var heading = $"Fixture long message {number:D3}";
        return (number % 5) switch
        {
            0 => $"{heading}\n\n- First synthetic observation\n- Second observation with a longer explanation that wraps at narrow widths\n- Third observation\n\nNothing here invokes a provider.",
            1 => $"{heading}\n\n```csharp\nvar fixture = \"inert text\";\nConsole.WriteLine(fixture);\n```\n\nThis code block is display-only.",
            2 => $"{heading}\n\n| Item | State |\n| --- | --- |\n| Copper telescope | Parked |\n| Violet compass | Ready |\n\nA small synthetic table.",
            3 => $"{heading}\n\nA longer paragraph for mixed-height virtualization. The quiet observatory has three windows and a copper telescope. All names and events are fictional.\n\nA second paragraph makes the narrow viewport wrap differently from the wide viewport.",
            _ => $"{heading}: short synthetic reply."
        };
    }

    private sealed record Session(string Key, string Id, string AgentId, long UpdatedAt, JsonElement Row, JsonElement[] Messages, string[] Texts);
}

internal sealed class FixtureRequestException(string code, string message, bool unexpected = false, string? detailCode = null) : Exception(message)
{
    public string Code { get; } = code;
    /// <summary>Overrides <c>error.details.code</c>; the real Gateway often pairs INVALID_REQUEST with a specific detail.</summary>
    public string? DetailCode { get; } = detailCode;
    public bool Unexpected { get; } = unexpected;
}
