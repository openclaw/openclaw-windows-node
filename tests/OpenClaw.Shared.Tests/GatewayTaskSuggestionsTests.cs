using System.Text.Json;

namespace OpenClaw.Shared.Tests;

public sealed class GatewayTaskSuggestionsTests
{
    [Theory]
    [InlineData("repo", false)]
    [InlineData(".", false)]
    [InlineData("~/x", false)]
    [InlineData("C:relative", false)]
    [InlineData(@"\single-root", false)]
    [InlineData(@"\\server", false)]
    [InlineData(@"C:\repo", true)]
    [InlineData("D:/repo", true)]
    [InlineData(@"\\server\share\repo", true)]
    [InlineData("/repo", true)]
    public void RemoteWorktreePathSyntaxDoesNotDependOnTheLocalOs(string path, bool absolute) =>
        Assert.Equal(absolute, GatewayTaskSuggestions.IsAbsoluteGatewayPath(path));

    private const string Suggestion = """
        {"id":"task_1","title":"Repair tests","prompt":"Run the regression tests.","tldr":"Restore coverage.","cwd":"/repo","sessionKey":"agent:main:main","agentId":"main","createdAt":17}
        """;

    [Fact]
    public void ListPreservesOpaqueGatewayPathsAndSourceIdentity()
    {
        using var json = JsonDocument.Parse("{\"suggestions\":[" + Suggestion + "]}");
        var result = GatewayTaskSuggestions.ParseList(json.RootElement);
        var row = Assert.Single(result.Suggestions);
        Assert.True(result.IsSupported);
        Assert.Equal("task_1", row.Id);
        Assert.Equal("/repo", row.Cwd);
        Assert.Equal("agent:main:main", row.SessionKey);
        Assert.Equal("main", row.AgentId);
        Assert.Equal(17, row.CreatedAt);
        Assert.Equal("Run the regression tests.", row.Prompt);
    }

    [Fact]
    public void ListKeepsEverySuggestionWhenTitleContainsSupplementaryCharacterAtLimit()
    {
        var title = new string('a', 59) + "\U0001F680";
        var second = System.Text.Json.Nodes.JsonNode.Parse(Suggestion)!;
        second["id"] = "task_2";
        second["title"] = title;
        using var json = JsonDocument.Parse("{\"suggestions\":[" + Suggestion + "," + second.ToJsonString() + "]}");

        var result = GatewayTaskSuggestions.ParseList(json.RootElement);

        Assert.Collection(result.Suggestions,
            row => Assert.Equal("task_1", row.Id),
            row =>
            {
                Assert.Equal("task_2", row.Id);
                Assert.Equal(title, row.Title);
            });
    }

    [Theory]
    [InlineData("id", 128)]
    [InlineData("title", 60)]
    [InlineData("prompt", 32768)]
    [InlineData("tldr", 1024)]
    [InlineData("cwd", 4096)]
    [InlineData("sessionKey", 512)]
    [InlineData("agentId", 128)]
    public void SuggestionFieldLimitsCountUnicodeCodePoints(string field, int limit)
    {
        var value = new string('a', limit - 1) + "\U0001F680";
        var json = System.Text.Json.Nodes.JsonNode.Parse(Suggestion)!;
        json[field] = value;
        using var atLimit = JsonDocument.Parse(json.ToJsonString());

        var suggestion = GatewayTaskSuggestions.ParseSuggestion(atLimit.RootElement);
        Assert.Equal(value, field switch
        {
            "id" => suggestion.Id,
            "title" => suggestion.Title,
            "prompt" => suggestion.Prompt,
            "tldr" => suggestion.Tldr,
            "cwd" => suggestion.Cwd,
            "sessionKey" => suggestion.SessionKey,
            "agentId" => suggestion.AgentId,
            _ => throw new InvalidOperationException()
        });

        json[field] = value + "a";
        using var overLimit = JsonDocument.Parse(json.ToJsonString());
        Assert.Throws<JsonException>(() => GatewayTaskSuggestions.ParseSuggestion(overLimit.RootElement));
    }

    [Fact]
    public void AcceptedIdentityAndKeyAllowSupplementaryCharactersAtTheirLimits()
    {
        var taskId = new string('a', 127) + "\U0001F680";
        var key = new string('b', 511) + "\U0001F680";
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { taskId, key }));

        Assert.Equal(key, GatewayTaskSuggestions.ParseAccepted(json.RootElement, taskId));
    }

    [Theory]
    [InlineData("title", "")]
    [InlineData("prompt", "   ")]
    [InlineData("createdAt", -1)]
    public void InvalidSuggestionIsRejected(string field, object value)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Suggestion)!;
        json[field] = JsonSerializer.SerializeToNode(value);
        using var document = JsonDocument.Parse(json.ToJsonString());
        Assert.Throws<JsonException>(() => GatewayTaskSuggestions.ParseSuggestion(document.RootElement));
    }

    [Fact]
    public void DuplicateIdentityIsRejected()
    {
        using var json = JsonDocument.Parse("{\"suggestions\":[" + Suggestion + "," + Suggestion + "]}");
        Assert.Throws<JsonException>(() => GatewayTaskSuggestions.ParseList(json.RootElement));
    }

    [Fact]
    public void UnrelatedAcceptanceKeyIsNeverTreatedAsOurLaunch()
    {
        using var json = JsonDocument.Parse("""{"taskId":"another-task","key":"agent:main:dashboard:new"}""");
        Assert.Throws<JsonException>(() => GatewayTaskSuggestions.ParseAccepted(json.RootElement, "task_1"));
    }

    [Theory]
    [InlineData("invented", null, null)]
    [InlineData("cloud", null, null)]
    [InlineData("session", null, "/repo")]
    public void UnsupportedOrConflictingOptionsAreRejected(string mode, string? profile, string? cwd) =>
        Assert.Throws<ArgumentException>(() => GatewayTaskSuggestions.Validate(new("task_1", mode, profile, cwd)));
}
