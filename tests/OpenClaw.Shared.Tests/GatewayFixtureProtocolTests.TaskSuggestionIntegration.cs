// Merge contract: task fixture opt-ins do not broaden main's read-only theme scenario.
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Shared.Tests;

public sealed partial class GatewayFixtureProtocolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskSuggestionFixture_ExplicitChatSendAndQuestionRoutingSurviveThemeIntegration(bool allowSend)
    {
        var scenario = GatewayScenario.CreateTaskSuggestions(allowSyntheticChatSend: allowSend);
        Assert.Equal("suggested-tasks", scenario.Name);
        Assert.Null(scenario.Themes);
        Assert.Equal(allowSend, scenario.ReadMethods.Contains("chat.send"));
        Assert.Equal(allowSend, scenario.ReadMethods.Contains("chat.abort"));
        foreach (var method in new[] { "taskSuggestions.list", "taskSuggestions.accept", "taskSuggestions.dismiss", "environments.list", "question.list" })
            Assert.Contains(method, scenario.ReadMethods);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        scenario.TaskSuggestions!.Questions = [new { id = "integration-question", sessionKey = GatewayScenario.MainSessionKey, agentId = "main", runId = "integration-run", createdAtMs = now, expiresAtMs = now + 600000, status = "pending",
            questions = new[] { new { questionId = "choice", question = "Synthetic integration choice", options = new[] { new { label = "First", value = "first" } }, allowOther = false } } }];
        var token = CreateToken();
        await using var server = await FixtureGatewayServer.StartAsync(scenario, token);
        await using var connected = await ConnectedClient.OpenAsync(server, token);
        Assert.Contains("operator.admin", connected.Client.GrantedOperatorScopes);
        Assert.Contains("operator.write", connected.Client.GrantedOperatorScopes);
        var tasks = await connected.Client.ListTaskSuggestionsAsync(connected.Client.SessionMutationConnectionEpoch!.Value).WaitAsync(Deadline);
        Assert.Equal(FixtureTaskSuggestions.TaskId, Assert.Single(tasks.Suggestions).Id);
        var questions = await connected.Client.ListQuestionsAsync().WaitAsync(Deadline);
        Assert.Equal("integration-question", Assert.Single(questions.Questions).Id);
        Assert.Empty(server.UnexpectedRequests);
    }

    [Fact]
    public async Task ThemeFixture_RemainsReadOnlyAndDoesNotAdvertiseTaskMutations()
    {
        var scenario = GatewayScenario.CreateThemes();
        Assert.Equal(ThemesFixture.ScenarioName, scenario.Name);
        Assert.NotNull(scenario.Themes); Assert.Null(scenario.TaskSuggestions);
        Assert.Contains("themes.list", scenario.ReadMethods); Assert.Contains("themes.get", scenario.ReadMethods);
        foreach (var method in new[] { "themes.set", "themes.import", "taskSuggestions.list", "taskSuggestions.accept", "taskSuggestions.dismiss", "chat.send", "chat.abort" })
            Assert.DoesNotContain(method, scenario.ReadMethods);
        var token = CreateToken();
        await using var server = await FixtureGatewayServer.StartAsync(scenario, token);
        await using var connected = await ConnectedClient.OpenAsync(server, token);
        Assert.Contains("operator.read", connected.Client.GrantedOperatorScopes);
        Assert.DoesNotContain("operator.admin", connected.Client.GrantedOperatorScopes);
        Assert.DoesNotContain("operator.write", connected.Client.GrantedOperatorScopes);
        Assert.False(connected.Client.SupportsTaskSuggestions);
        Assert.Empty(server.UnexpectedRequests);
    }
}
