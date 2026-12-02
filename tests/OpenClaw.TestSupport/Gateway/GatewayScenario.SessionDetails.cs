using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenClaw.TestSupport.Gateway;

/// <summary>
/// Synthetic Session details data and guarded progress actions for the native chat pane.
/// Usage: <c>GatewayScenario.CreateSessionDetails()</c>; no host resources are touched.
/// </summary>
public sealed partial class GatewayScenario
{
    public const string SessionDetailsName = "session-details";
    /// <summary>A running child spawned by the main session that is not a subagent, so no subagent roster counts it.</summary>
    public const string SessionDetailsNonSubagentChildKey = "agent:main:fixture-companion";
    private int _sessionDetailsDiffCalls;
    private bool _sessionDetailsResetSupported;

    public bool SessionDetailsDiffRemainsPending { get; set; }

    /// <summary>Fails process reads with this Gateway error code, such as a transient fault or FORBIDDEN.</summary>
    public string? SessionDetailsProcessesErrorCode { get; set; }

    /// <summary>Fails every spawned-session page after the first, as a Gateway restart mid-pagination would.</summary>
    public bool FailLaterSpawnedSessionPages { get; set; }

    public static GatewayScenario CreateSessionDetails(int additionalChildren = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(additionalChildren);
        var automations = CreateAutomations(sparse: true);
        var main = automations._sessions[0];
        var mainRow = JsonNode.Parse(main.Row.GetRawText())!.AsObject();
        mainRow["worktree"] = new JsonObject
        {
            ["id"] = "fixture-worktree",
            ["branch"] = "feature/session-details",
            ["repoRoot"] = "C:/fixture/openclaw",
        };
        mainRow["execNode"] = "Fixture Windows node";
        main = main with { Row = JsonSerializer.SerializeToElement(mainRow) };

        var childSpecs = new List<(string Key, string Title, string Status, bool Active, string Agent)>
        {
            (Key: "agent:main:fixture-child", Title: "Prepare fixture notes", Status: "running", Active: true, Agent: "main"),
            (Key: "agent:main:fixture-child-2", Title: "Collect references", Status: "running", Active: true, Agent: "main"),
            (Key: "agent:main:fixture-child-3", Title: "Check examples", Status: "queued", Active: false, Agent: "main"),
            (Key: "agent:main:fixture-child-4", Title: "Verify links", Status: "queued", Active: false, Agent: "main"),
            (Key: "agent:main:fixture-child-5", Title: "Summarize notes", Status: "done", Active: false, Agent: "main"),
            (Key: "agent:main:fixture-child-6", Title: "Review output", Status: "done", Active: false, Agent: "main"),
            (Key: "agent:main:fixture-child-7", Title: "Archive notes", Status: "done", Active: false, Agent: "main"),
            (Key: "agent:research:fixture-child-8", Title: "Review references", Status: "done", Active: false, Agent: "research"),
        };
        childSpecs.AddRange(Enumerable.Range(0, additionalChildren).Select(index =>
            (Key: $"agent:main:fixture-extra-{index:D3}", Title: $"Additional child {index:D3}",
                Status: "done", Active: false, Agent: "main")));
        childSpecs.Add((Key: SessionDetailsNonSubagentChildKey, Title: "Fixture companion", Status: "running",
            Active: true, Agent: "main"));
        var children = childSpecs.Select((item, index) =>
        {
            var child = CreateSession(item.Key, item.Title, item.Agent, "browse", 30 + index,
                ["Synthetic child session."]);
            var childRow = JsonNode.Parse(child.Row.GetRawText())!.AsObject();
            childRow["spawnedBy"] = MainSessionKey;
            // A Gateway subagent spawn records its requester as both spawnedBy and parentSessionKey.
            if (item.Key != SessionDetailsNonSubagentChildKey)
            {
                childRow["classification"] = "subagent";
                childRow["parentSessionKey"] = MainSessionKey;
            }
            childRow["status"] = item.Status;
            childRow["hasActiveRun"] = item.Active;
            if (item.Active) childRow["currentActivity"] = "Reading";
            return child with { Row = JsonSerializer.SerializeToElement(childRow) };
        }).ToArray();

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var reads = new Dictionary<string, JsonElement>(automations._reads, StringComparer.Ordinal)
        {
            ["sessions.describe"] = JsonSerializer.SerializeToElement(new
            {
                session = new
                {
                    owner = new
                    {
                        actor = new
                        {
                            type = "human",
                            id = OwnerProfileId,
                            label = "Fixture Owner",
                            identity = new { type = "profile", id = OwnerProfileId },
                        },
                    },
                    createdActor = new
                    {
                        type = "agent",
                        id = "main",
                        label = "Fixture Main",
                        identity = new { type = "agent", id = "main" },
                    },
                    participants = new object[]
                    {
                        new
                        {
                            identity = new { type = "profile", id = OwnerProfileId },
                            label = "Fixture Owner",
                        },
                        new
                        {
                            identity = new { type = "agent", id = "main" },
                            label = "Fixture Main",
                        },
                        new
                        {
                            identity = new { type = "agent", id = "research" },
                            label = "Fixture Research",
                        },
                    },
                    participantCount = 3,
                },
            }),
            ["sessions.processes.list"] = JsonSerializer.SerializeToElement(new
            {
                sessionId = main.Id,
                truncated = false,
                processes = new object[]
                {
                    new
                    {
                        name = "Gateway worker",
                        status = "running",
                        startedAt = now - 14 * 60_000,
                    },
                    new
                    {
                        name = "Workspace indexer",
                        status = "completed",
                        startedAt = now - 38 * 60_000,
                        endedAt = now - 35 * 60_000,
                    },
                },
            }),
            ["artifacts.list"] = JsonSerializer.SerializeToElement(new
            {
                artifacts = new object[]
                {
                    new
                    {
                        id = "fixture-session-notes",
                        title = "Session notes.txt",
                        type = "file",
                        mimeType = "text/plain",
                        sizeBytes = Encoding.UTF8.GetByteCount("Synthetic session notes from the fixture."),
                    },
                    new
                    {
                        id = "fixture-run-summary",
                        title = "Run summary.txt",
                        type = "file",
                        mimeType = "text/plain",
                        sizeBytes = Encoding.UTF8.GetByteCount("Synthetic run summary from the fixture."),
                    },
                },
            }),
            ["sessions.diff"] = JsonSerializer.SerializeToElement(new { computing = true }),
            ["artifacts.download"] = JsonSerializer.SerializeToElement(new { }),
        };

        var jobs = automations.GetCronJobs()
            .Select(job => JsonNode.Parse(job.GetRawText())!.AsObject()).ToList();
        var unrelatedJob = jobs[0].DeepClone().AsObject();
        unrelatedJob["id"] = "unrelated-session-brief";
        unrelatedJob["name"] = "Unrelated session brief";
        unrelatedJob["sessionKey"] = OtherSessionKey;
        var crossAgentJob = jobs[0].DeepClone().AsObject();
        crossAgentJob["id"] = "cross-agent-session-brief";
        crossAgentJob["name"] = "Cross-agent session brief";
        crossAgentJob["agentId"] = "research";
        crossAgentJob["sessionKey"] = MainSessionKey;
        jobs.Add(unrelatedJob);
        jobs.Add(crossAgentJob);

        var scenario = new GatewayScenario(
            [main, .. automations._sessions.Skip(1), .. children],
            reads,
            cronJobs: jobs.ToArray(),
            boards: new FixtureBoards());
        scenario._sessionDetailsResetSupported = true;
        return scenario;
    }

    /// <summary>The finished subagent that <see cref="CreateSessionDetailsWithPagedOnlySubagent"/> keeps.</summary>
    public const string SessionDetailsPagedOnlyChildKey = "agent:main:fixture-child-5";
    public const string SessionDetailsPagedOnlyChildTitle = "Summarize notes";

    /// <summary>
    /// Session details whose only subagent is older than 100 unrelated sessions. The Gateway lists sessions
    /// newest first in 100-row pages, so the live session list omits the child and only the
    /// spawned-session page reports it.
    /// </summary>
    public static GatewayScenario CreateSessionDetailsWithPagedOnlySubagent()
    {
        const int RecentSessions = 100;
        var details = CreateSessionDetails();
        var recent = Enumerable.Range(0, RecentSessions).Select(index => CreateSession(
            $"agent:main:fixture-recent-{index:D3}", $"Recent session {index:D3}", "main", "browse", 300 + index,
            ["Synthetic recent session."]));
        var child = details._sessions.Single(session => session.Key == SessionDetailsPagedOnlyChildKey);
        var childRow = JsonNode.Parse(child.Row.GetRawText())!.AsObject();
        var olderThanRecent = Epoch.AddMinutes(-(300 + RecentSessions)).ToUnixTimeMilliseconds();
        childRow["updatedAt"] = olderThanRecent;
        var scenario = new GatewayScenario(
            [
                .. details._sessions.Where(session => !session.Row.TryGetProperty("spawnedBy", out _)),
                .. recent,
                child with { UpdatedAt = olderThanRecent, Row = JsonSerializer.SerializeToElement(childRow) },
            ],
            details._reads,
            cronJobs: [.. details._cronJobs!.Values],
            boards: new FixtureBoards());
        scenario._sessionDetailsResetSupported = true;
        return scenario;
    }

    private JsonElement ReadSessionDetailsDiff()
    {
        var attempt = Interlocked.Increment(ref _sessionDetailsDiffCalls);
        if (attempt == 1)
            throw new FixtureRequestException("UNAVAILABLE", "Synthetic temporary diff failure.");
        if (SessionDetailsDiffRemainsPending)
            return JsonSerializer.SerializeToElement(new { computing = true });
        if (attempt < 4)
            return JsonSerializer.SerializeToElement(new { computing = true });
        return JsonSerializer.SerializeToElement(new
        {
            computing = false,
            additions = 8,
            deletions = 2,
            truncated = false,
            files = new[]
            {
                new { path = "src/SessionDetails.cs" },
                new { path = "tests/SessionDetailsTests.cs" },
            },
        });
    }

    private static JsonElement ReadSessionDetailsArtifact(JsonElement parameters)
    {
        var artifactId = RequiredString(parameters, "artifactId");
        var content = artifactId switch
        {
            "fixture-session-notes" => "Synthetic session notes from the fixture.",
            "fixture-run-summary" => "Synthetic run summary from the fixture.",
            _ => throw new FixtureRequestException("NOT_FOUND", "Unknown fixture artifact."),
        };
        var bytes = Encoding.UTF8.GetBytes(content);
        return JsonSerializer.SerializeToElement(new
        {
            artifact = new
            {
                id = artifactId,
                type = "file",
                mimeType = "text/plain",
                sizeBytes = bytes.Length,
            },
            encoding = "base64",
            data = Convert.ToBase64String(bytes),
        });
    }
}
