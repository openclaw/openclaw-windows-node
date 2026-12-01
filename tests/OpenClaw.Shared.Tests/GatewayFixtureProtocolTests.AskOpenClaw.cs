using System.Text.Json.Nodes;
using OpenClaw.Shared;
using OpenClaw.TestSupport.Gateway;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed partial class GatewayFixtureProtocolTests
{
    [Fact]
    public async Task RealClient_AskOpenClawWelcomeTurnsAndMaskedHistoryFollowTheGatewayContract()
    {
        var token = CreateToken();
        var scenario = GatewayScenario.LoadBuiltin(SystemAgentFixture.Name);
        Assert.Equal(SystemAgentFixture.Name, scenario.Name);
        await using var server = await FixtureGatewayServer.StartAsync(scenario, token);
        await using var connected = await ConnectedClient.OpenAsync(server, token);
        var client = connected.Client;
        Assert.True(SystemAgentChatClient.IsAvailable(client));
        Assert.True(SystemAgentChatClient.CanCancelWizard(client));
        var epoch = client.SessionMutationConnectionEpoch!.Value;
        var chat = new SystemAgentChatClient(client);

        var welcome = await chat.SendAsync(SystemAgentChatRequest.Welcome("s1"), epoch);
        Assert.True(welcome.OptionalWelcome);
        Assert.Equal(SystemAgentChatAction.None, welcome.Action);
        Assert.Equal(SystemAgentFixture.CheckReply, welcome.Question!.Options[0].Reply);
        Assert.Empty(await chat.ReadHistoryAsync(epoch));

        var check = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s1", welcome.Question.Options[0].Reply, "home"), epoch);
        Assert.Equal(SystemAgentFixture.CheckText, check.Reply);

        var secret = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s1", SystemAgentFixture.SecretTrigger), epoch);
        Assert.True(secret.Sensitive);
        Assert.True(secret.WizardInputPending);
        Assert.Equal(SystemAgentChatStepKind.Text, secret.Step!.Kind);

        // A welcome request on a live session rejoins its pending step rather than greeting again.
        var rejoin = await chat.SendAsync(SystemAgentChatRequest.Welcome("s1"), epoch);
        Assert.False(rejoin.OptionalWelcome);
        Assert.Equal(SystemAgentFixture.SecretStepId, rejoin.Step!.Id);

        var saved = await chat.SendAsync(
            SystemAgentChatRequest.ForWizardAnswer("s1", SystemAgentFixture.SecretStepId, JsonValue.Create("sk-fixture-SECRET")), epoch);
        Assert.Equal(SystemAgentFixture.SecretSavedText, saved.Reply);
        Assert.False(saved.WizardInputPending);

        var history = await chat.ReadHistoryAsync(epoch);
        Assert.DoesNotContain(history, turn => turn.Text.Contains("SECRET", StringComparison.Ordinal));
        Assert.Contains(history, turn => turn.FromUser && turn.Text == SystemAgentFixture.SensitiveMask);
        Assert.Equal(history.OrderBy(turn => turn.At), history);
        Assert.Equal(2, (await chat.ReadHistoryAsync(epoch, limit: 2)).Count);

        var hatch = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s1", SystemAgentFixture.HatchTrigger), epoch);
        Assert.Equal(SystemAgentChatAction.OpenAgent, hatch.Action);
        Assert.True(hatch.HatchDraft);
        Assert.Equal(SystemAgentFixture.HatchAgentId, hatch.AgentId);
        var accounts = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s1", SystemAgentFixture.AccountsTrigger), epoch);
        Assert.True(accounts.OpensModelAccounts);
        Assert.Empty(server.UnexpectedRequests);
    }

    [Fact]
    public async Task RealClient_AskOpenClawWizardStepsCancelAndInvalidateAfterReset()
    {
        var token = CreateToken();
        var helper = new SystemAgentFixture();
        await using var server = await FixtureGatewayServer.StartAsync(GatewayScenario.CreateAskOpenClaw(helper), token);
        await using var connected = await ConnectedClient.OpenAsync(server, token);
        var epoch = connected.Client.SessionMutationConnectionEpoch!.Value;
        var chat = new SystemAgentChatClient(connected.Client);

        var confirm = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s2", SystemAgentFixture.ConfirmTrigger), epoch);
        Assert.Equal(SystemAgentChatStepKind.Confirm, confirm.Step!.Kind);
        var cancelled = await chat.SendAsync(SystemAgentChatRequest.ForWizardCancel("s2", confirm.Step.Id), epoch);
        Assert.Equal(SystemAgentFixture.CancelledText, cancelled.Reply);

        var again = await chat.SendAsync(SystemAgentChatRequest.ForMessage("s2", SystemAgentFixture.ConfirmTrigger), epoch);
        var confirmed = await chat.SendAsync(
            SystemAgentChatRequest.ForWizardAnswer("s2", again.Step!.Id, JsonValue.Create(true)), epoch);
        Assert.Equal(SystemAgentFixture.ConfirmedText, confirmed.Reply);

        // A reset starts a fresh session, so a late answer for the old step is refused rather than applied.
        await chat.SendAsync(SystemAgentChatRequest.ForMessage("s2", SystemAgentFixture.ConfirmTrigger), epoch);
        var fresh = await chat.SendAsync(SystemAgentChatRequest.Welcome("s2", reset: true), epoch);
        Assert.True(fresh.OptionalWelcome);
        var stale = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chat.SendAsync(
            SystemAgentChatRequest.ForWizardAnswer("s2", SystemAgentFixture.ConfirmStepId, JsonValue.Create(true)), epoch));
        Assert.Equal("INVALID_REQUEST", GatewayRequestErrors.Code(stale));
        Assert.Null(GatewayRequestErrors.DetailCode(stale));

        // A failed turn drops the session; answers for it then report the invalidated session.
        var failed = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chat.SendAsync(
            SystemAgentChatRequest.ForMessage("s2", SystemAgentFixture.FailTrigger), epoch));
        Assert.Equal("UNAVAILABLE", GatewayRequestErrors.Code(failed));
        Assert.Equal(GatewayRequestErrors.SystemAgentSessionInvalidated, GatewayRequestErrors.DetailCode(failed));
        Assert.DoesNotContain("s2", helper.LiveSessionIds);
        var orphan = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => chat.SendAsync(
            SystemAgentChatRequest.ForWizardAnswer("s2", SystemAgentFixture.ConfirmStepId, JsonValue.Create(true)), epoch));
        Assert.Equal(GatewayRequestErrors.SystemAgentSessionInvalidated, GatewayRequestErrors.DetailCode(orphan));
        Assert.Single(await chat.ReadHistoryAsync(epoch), turn => turn.FromUser && turn.Text == "Yes");

        helper.InferenceUnavailable = true;
        var noModel = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            chat.SendAsync(SystemAgentChatRequest.Welcome("s3"), epoch));
        Assert.Equal(GatewayRequestErrors.SystemAgentInferenceUnavailable, GatewayRequestErrors.DetailCode(noModel));
        Assert.Empty(server.UnexpectedRequests);
    }
}
