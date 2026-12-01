// Shipped executable proof, distinct from mounted control tests: real Companion process, disposable profile, synthetic Gateway.
using System.Windows.Automation;
using OpenClaw.TestSupport.Gateway;

namespace OpenClaw.Tray.UITests;

public sealed partial class GatewayFixtureUiTests
{
    [GatewayFixtureUiTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [Trait("Category", "GatewayFixture")]
    public async Task SuggestedTasks_ShippedCompanionCardRetainsConversationDraft(string theme)
    {
        var scenario = GatewayScenario.CreateTaskSuggestions();
        await WithAppAsync(async run =>
        {
            await run.InvokeAsync("app.navigate", new { page = "chat" });
            await SelectSessionAsync(run, GatewayScenario.MainTitle, GatewayScenario.MainSessionKey);
            AutomationElement? editor = null;
            await WaitUiAsync(run, () => (editor = FindById(run, "ChatComposerInput")) is not null
                && FindText(run, FixtureTaskSuggestions.Title) is { Current.IsOffscreen: false }, "shipped Companion task title and composer mounted");
            const string draft = "Keep this exact unsent Companion task draft.";
            ((ValuePattern)editor!.GetCurrentPattern(ValuePattern.Pattern)).SetValue(draft);
            await WaitUiAsync(run, () => editor is { Current.IsEnabled: true }
                && ((ValuePattern)editor!.GetCurrentPattern(ValuePattern.Pattern)).Current.Value == draft,
                "shipped Companion draft acknowledged");
            var window = FindHub(run);
            Assert.True(SetForegroundWindow(new IntPtr(window.Current.NativeWindowHandle)) || ForegroundBelongsTo(run.AppProcessId));
            await CaptureIfRequestedAsync(run, "shipped-companion-task-" + theme + "-card.png");
            AutomationElement? disclosure = null;
            await WaitUiAsync(run, () => (disclosure = FindById(run, "ChatTaskInstructions")) is { Current.IsEnabled: true, Current.IsOffscreen: false }, "shipped disclosure actionable");
            Invoke(disclosure!);
            // Selectable native text may expose TextPattern rather than its entire multiline text as Name.
            var instructionTypes = new OrCondition(TextCondition,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            await WaitUiAsync(run, () => FindFirstSnapshotMatch(run, instructionTypes, element =>
            {
                if (element.Cached.IsOffscreen) return false;
                var text = element.Cached.Name;
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
                    text += "\n" + ((TextPattern)pattern).DocumentRange.GetText(-1);
                return text.Replace("\r\n", "\n", StringComparison.Ordinal).Contains(FixtureTaskSuggestions.Prompt, StringComparison.Ordinal);
            }) is not null, "shipped Companion literal instructions visible through native text provider");
            await CaptureIfRequestedAsync(run, "shipped-companion-task-" + theme + "-instructions.png");
            Assert.Equal(draft, ((ValuePattern)editor.GetCurrentPattern(ValuePattern.Pattern)).Current.Value);
            Assert.Empty(scenario.TaskSuggestions!.Acceptances);
            Assert.DoesNotContain(run.Gateway.Requests, request => request.Method == "chat.send");
        }, scenario: scenario, appTheme: theme);
    }
}
