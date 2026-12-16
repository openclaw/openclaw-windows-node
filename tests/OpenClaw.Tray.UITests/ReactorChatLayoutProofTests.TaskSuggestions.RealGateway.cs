// Opt-in combined proof: compiled Gateway/model fixture -> signed native client -> mounted task card.
// Run with the task-owned Gateway receipt and the exclusive native-keyboard proof runner.
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Chat;
using OpenClawTray.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static OpenClaw.Tray.UITests.TestSupport;

namespace OpenClaw.Tray.UITests;

public sealed class RealGatewayTaskTheoryAttribute : TheoryAttribute
{
    public RealGatewayTaskTheoryAttribute()
    {
        if (Environment.GetEnvironmentVariable("OPENCLAW_RUN_COMBINED_TASK_PROOF") != "1" ||
            Environment.GetEnvironmentVariable("OPENCLAW_RUN_KEYBOARD_PROOF") != "1")
            Skip = "Requires the isolated compiled Gateway and exclusive native keyboard proof runner.";
    }
}

public sealed partial class ReactorChatLayoutProofTests
{
    [RealGatewayTaskTheory]
    [InlineData(480, "dismiss")]
    [InlineData(480, "local")]
    [InlineData(480, "worktree")]
    [Trait("Category", "CombinedGatewayTaskProof")]
    public async Task CombinedGatewayTask_ProducesNativeCardAndRetainsDraft(int width, string action)
    {
        (string Path, string Json)? acceptedReceipt = null;
        {
            var receiptPath = Environment.GetEnvironmentVariable("OPENCLAW_COMBINED_GATEWAY_RECEIPT")
                ?? throw new InvalidOperationException("A task-owned compiled Gateway receipt is required.");
            using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(receiptPath));
            var endpoint = new Uri(receipt.RootElement.GetProperty("endpoint").GetString()!);
            Assert.True(endpoint.IsLoopback && endpoint.Scheme == "ws");
            var nonce = receipt.RootElement.GetProperty("nonce").GetString()!;
            var title = "Inspect the combined native follow-up (" + action + ")";
            var prompt = "Inspect the synthetic combined follow-up. Keep <instructions> and **literal text** unchanged.";
            var sessionKey = "agent:main:dashboard:combined-native-" + nonce + "-" + action;
            using var temp = new TempDirectory();
            using var client = new CombinedTaskTraceClient(endpoint.AbsoluteUri,
                receipt.RootElement.GetProperty("token").GetString()!, temp.Combine("identity"))
                { ClientIdentity = OperatorClientIdentity.Interactive };
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.StatusChanged += (_, status) => { if (status == ConnectionStatus.Connected) connected.TrySetResult(); };
            var completedSessions = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<ChatMessageInfo>>(StringComparer.Ordinal);
            var terminal = new TaskCompletionSource<ChatMessageInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ChatMessageReceived += (_, message) =>
            {
                if (message.Role == "assistant" && message.IsTerminal && message.SessionKey is { } completedKey)
                    completedSessions.GetOrAdd(completedKey, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(message);
                if (message.SessionKey == sessionKey && message.Role == "assistant" && message.IsTerminal) terminal.TrySetResult(message);
            };
            var acceptedSessionListed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.SessionsUpdated += (_, rows) =>
            {
                if (client.AcceptedKey is { } key && rows.Any(row => row.Key == key)) acceptedSessionListed.TrySetResult();
            };
            var taskEvents = 0;
            client.TaskSuggestionsInvalidated += (_, _) => Interlocked.Increment(ref taskEvents);
            await client.ConnectAsync();
            await connected.Task.WaitAsync(TaskProofStepTimeout);
            Assert.True(client.IsConnectedToGateway);
            Assert.Contains("operator.admin", client.GrantedOperatorScopes);
            using (var identityBridge = new GatewayClientChatBridge(client))
            {
                var identity = await identityBridge.ReadTaskOperatorIdentityAsync(client.SessionMutationConnectionEpoch!.Value);
                Assert.False(string.IsNullOrWhiteSpace(identity));
            }
            var created = await client.CreateSessionAsync(new() { Key = sessionKey });
            Assert.True(created.Ok, created.Error);
            Assert.Equal(sessionKey, created.Key);
            using var coordinator = new OpenClawChatCoordinator(new SettingsManager(temp.Combine("settings")),
                () => null, NullLogger.Instance, null, () => null);
            coordinator.SetOperatorClient(client, "combined-gateway-" + nonce);
            var source = coordinator.Provider!;
            await source.LoadAsync();
            await source.LoadHistoryAsync(sessionKey);
            ExceptionDispatchInfo? primaryFailure = null;
            List<Exception> cleanupFailures = [];
            try
            {
                await WithChatAsync(width, async (surface, _, session, _) =>
                {
                    nint handle = 0;
                    TextBox? editor = null;
                    await ui.RunOnUIAsync(() =>
                    {
                        var scale = surface.XamlRoot.RasterizationScale;
                        _captureWindow!.AppWindow.ResizeClient(new((int)Math.Ceiling(width * scale), (int)Math.Ceiling(surface.Height * scale)));
                        handle = WinRT.Interop.WindowNative.GetWindowHandle(_captureWindow);
                        editor = FindControl<TextBox>(surface, "ChatComposerInput");
                        editor.Text = "Retain this exact combined Gateway unsent draft.";
                    });
                    await NativeKeyboardProof.ActivateAsync(handle);
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                        session.ViewModel.Draft == "Retain this exact combined Gateway unsent draft.", "combined draft accepted"));
                    var sent = await client.SendChatMessageForRunAsync("Flag the separate combined follow-up. [combined-action:" + action + "]",
                        sessionKey, created.SessionId, idempotencyKey: "combined-" + nonce + "-" + action);
                    Assert.False(sent.IsTerminalFailure, sent.Error);
                    Assert.False(string.IsNullOrWhiteSpace(sent.RunId));
                    var completed = await terminal.Task.WaitAsync(TaskProofStepTimeout);
                    Assert.Equal(sent.RunId, completed.RunId);
                    Assert.True(completed.IsFinal, completed.ErrorMessage);
                    string? taskId = null;
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                    {
                        taskId = source.TaskSuggestions!.Snapshot().Cards.SingleOrDefault(card => card.Suggestion.SessionKey == sessionKey)?.Suggestion.Id;
                        return taskId is not null && FindOptional<Border>(surface, "ChatTaskSuggestion_" + taskId) is { IsLoaded: true, ActualWidth: > 0 };
                    }, "real Gateway task card mounted", timeout: TaskProofStepTimeout));
                    Assert.True(Volatile.Read(ref taskEvents) > 0);
                    Assert.False(source.TaskSuggestions!.Snapshot().IdentityUnavailable);
                    var card = Assert.Single(source.TaskSuggestions.Snapshot().Cards, card => card.Suggestion.Id == taskId);
                    Assert.Equal(title, card.Suggestion.Title);
                    Assert.Equal(prompt, card.Suggestion.Prompt);
                    await ui.RunOnUIAsync(() =>
                    {
                        var rendered = FindControl<Border>(surface, "ChatTaskSuggestion_" + taskId);
                        Assert.Contains(FindDescendants<TextBlock>(rendered), text => text.Text == title && text.Visibility == Visibility.Visible);
                        Assert.Contains(FindDescendants<Button>(rendered), button => TaskActionName(button) == "Start in a new session" && button.IsEnabled);
                    });
                    await CombinedTaskButtonAsync(surface, taskId!, "Show instructions", handle, VirtualKey.Enter);
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                        FindDescendants<TextBlock>(FindControl<Border>(surface, "ChatTaskSuggestion_" + taskId))
                            .Any(text => text.Text == prompt && text.Visibility == Visibility.Visible && text.IsTextSelectionEnabled), "real instructions shown literally"));
                    if (Environment.GetEnvironmentVariable("OPENCLAW_TASK_PROOF_ARTIFACTS") is { Length: > 0 } captures)
                        await SaveTaskWindowAsync(handle, captures, "combined-native-" + action + "-instructions");
                    await CombinedTaskButtonAsync(surface, taskId!, "Copy instructions", handle, VirtualKey.Space);
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                        FindDescendants<Button>(surface).Any(button => TaskActionName(button) == "Instructions copied"), "real instruction copy acknowledged"));
                    await ui.RunOnUIAsync(async () => Assert.Equal(prompt, await Clipboard.GetContent().GetTextAsync()));
                    await CombinedTaskButtonAsync(surface, taskId!, "Hide instructions", handle, VirtualKey.Enter);
                    await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                        FindDescendants<TextBlock>(FindControl<Border>(surface, "ChatTaskSuggestion_" + taskId))
                            .Any(text => text.Text == prompt && text.Visibility == Visibility.Collapsed), "instructions collapsed before dismissal focus"));
                    string? acceptedKey = null;
                    var newSessionInAuthoritativeList = false;
                    if (action == "dismiss")
                    {
                        await CombinedTaskButtonAsync(surface, taskId!, "Dismiss " + title, handle, VirtualKey.Enter);
                    }
                    else
                    {
                        var launchCaptures = Environment.GetEnvironmentVariable("OPENCLAW_TASK_PROOF_ARTIFACTS")!;
                        await SaveTaskWindowAsync(handle, launchCaptures, "combined-native-" + action + "-card");
                        await CombinedTaskButtonAsync(surface, taskId!, "Choose where to start the task", handle, VirtualKey.Space);
                        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(surface.XamlRoot).Any(popup => popup.IsOpen), "compiled-Gateway launch menu open"));
                        // Match the existing design proof: settle/capture the owner before the separate popup compositor HWND.
                        await SaveTaskWindowAsync(handle, launchCaptures, "combined-native-" + action + "-menu-owner");
                        await ui.RunOnUIAsync(() => OnboardingNativeProof.NextCompositionAsync());
                        var menuBounds = await ui.RunOnUIAsync(() => Task.FromResult(new MenuFlyoutItemAutomationPeer(
                            ((MenuFlyout)FindControl<Button>(surface, "ChatTaskLaunchOptions").Flyout).Items.OfType<MenuFlyoutItem>().First()).GetBoundingRectangle()));
                        OwnedWindowCapture.SaveCurrentProcessPopup(handle, new global::System.Windows.Rect(menuBounds.X, menuBounds.Y, menuBounds.Width, menuBounds.Height),
                            "combined-native-" + action, launchCaptures, "combined-native-" + action + "-menu-popup.png");
                        await ui.RunOnUIAsync(() => NativeKeyboardProof.Press(handle, VirtualKey.Escape));
                        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => !Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(surface.XamlRoot).Any(popup => popup.IsOpen), "launch menu closed before explicit launch"));
                        client.HoldAcceptanceReply = true;
                        if (action == "worktree")
                        {
                            await CombinedTaskButtonAsync(surface, taskId!, "Choose where to start the task", handle, VirtualKey.Space);
                            await TaskButtonAsync(surface, "Start in a new worktree", handle, VirtualKey.Enter);
                        }
                        else await CombinedTaskButtonAsync(surface, taskId!, "Start in a new session", handle, VirtualKey.Enter);
                        await client.AcceptanceObserved.Task.WaitAsync(TaskProofStepTimeout);
                        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => source.TaskSuggestions!.Snapshot().Cards.Any(card => card.Busy)
                            && FindDescendants<TextBlock>(surface).Any(text => text.Text == "Starting task..."), "real acceptance response held while native Starting paints"));
                        await SaveTaskWindowAsync(handle, launchCaptures, "combined-native-" + action + "-starting");
                        client.ReleaseAcceptance.TrySetResult();
                        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => source.TaskSuggestions!.Snapshot().Cards.Any(card => card.StartedKey is not null), "compiled Gateway acceptance acknowledged", timeout: TaskProofStepTimeout));
                        var accepted = Assert.Single(source.TaskSuggestions!.Snapshot().Cards, card => card.Suggestion.Id == taskId).StartedKey;
                        Assert.Equal(client.AcceptedKey, accepted); Assert.NotEqual(sessionKey, accepted);
                        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() => FindDescendants<TextBlock>(surface).Any(text => text.Text == "Task started. Find it in Sessions."), "native Started receipt painted"));
                        Assert.NotNull(accepted);
                        var launched = await completedSessions.GetOrAdd(accepted, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TaskProofStepTimeout);
                        Assert.True(launched.IsFinal, launched.ErrorMessage);
                        await acceptedSessionListed.Task.WaitAsync(TaskProofStepTimeout);
                        var refreshed = await source.LoadAsync();
                        Assert.Contains(refreshed.Threads, thread => thread.Id == accepted);
                        await SaveTaskWindowAsync(handle, launchCaptures, "combined-native-" + action + "-started-retained-draft");
                        await source.TaskSuggestions.RefreshAsync();
                        await source.TaskSuggestions.AcceptAsync(new(taskId!, action)); // Stale rendered callback must not replay.
                        Assert.Equal(1, Volatile.Read(ref client.AcceptanceSends));
                        acceptedKey = accepted;
                        newSessionInAuthoritativeList = refreshed.Threads.Any(thread => thread.Id == accepted);
                    }
                    if (action == "dismiss") await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
                        FindOptional<Border>(surface, "ChatTaskSuggestion_" + taskId) is null, "real dismissed card removed", timeout: TaskProofStepTimeout));
                    var pending = await client.ListTaskSuggestionsAsync(client.SessionMutationConnectionEpoch!.Value);
                    Assert.DoesNotContain(pending.Suggestions, task => task.Id == taskId);
                    var history = await client.RequestChatHistoryAsync(sessionKey);
                    Assert.DoesNotContain(history.Messages, message => message.Role == "user" && message.Text == "Retain this exact combined Gateway unsent draft.");
                    var sameEditor = false;
                    var editorTextRetained = false;
                    var viewModelDraftRetained = false;
                    var originalConversationRetained = false;
                    await ui.RunOnUIAsync(() =>
                    {
                        sameEditor = ReferenceEquals(editor, FindControl<TextBox>(surface, "ChatComposerInput"));
                        editorTextRetained = editor!.Text == "Retain this exact combined Gateway unsent draft.";
                        viewModelDraftRetained = session.ViewModel.Draft == "Retain this exact combined Gateway unsent draft.";
                        originalConversationRetained = session.ViewModel.Inputs!.CurrentThread.Id == sessionKey;
                        Assert.Same(editor, FindControl<TextBox>(surface, "ChatComposerInput"));
                        Assert.Equal("Retain this exact combined Gateway unsent draft.", editor!.Text);
                        Assert.Equal(editor.Text, session.ViewModel.Draft);
                        Assert.Equal(sessionKey, session.ViewModel.Inputs!.CurrentThread.Id);
                    });
                    if (Environment.GetEnvironmentVariable("OPENCLAW_TASK_PROOF_ARTIFACTS") is { Length: > 0 } results)
                        await SaveTaskWindowAsync(handle, results, "combined-native-" + action + "-retained-draft");
                    // Capture observations only. The wrapper and cleanup must also succeed before publishing success.
                    if (action != "dismiss")
                        acceptedReceipt = (Path.Combine(Environment.GetEnvironmentVariable("OPENCLAW_TASK_PROOF_ARTIFACTS")!,
                            "accepted-" + action + "-receipt.json"), JsonSerializer.Serialize(new
                        {
                            mode = action, gatewayAcknowledged = acceptedKey is not null && client.AcceptedKey == acceptedKey,
                            newSessionInAuthoritativeList, sameEditor, editorTextRetained, viewModelDraftRetained, originalConversationRetained,
                            exactUnsentDraftRetained = sameEditor && editorTextRetained && viewModelDraftRetained,
                            acceptanceSends = Volatile.Read(ref client.AcceptanceSends),
                            pendingAbsent = !pending.Suggestions.Any(task => task.Id == taskId),
                            draftAbsentFromSentHistory = !history.Messages.Any(message => message.Role == "user"
                                && message.Text == "Retain this exact combined Gateway unsent draft."),
                            transport = "signed native client to compiled Gateway", provider = "synthetic Responses model", installedPackageUpgradeProof = false
                        }));
                }, renderProvider: source, initialThreadId: sessionKey, interactiveKeyboard: true);
            }
            catch (Exception error)
            {
                primaryFailure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                client.ReleaseAcceptance.TrySetResult();
                try
                {
                    if (Environment.GetEnvironmentVariable("OPENCLAW_TASK_PROOF_ARTIFACTS") is { Length: > 0 } directory)
                        await client.SaveTraceAsync(Path.Combine(directory, "gateway-trace-" + action + "-redacted.json"));
                }
                catch (Exception error)
                {
                    if (primaryFailure is null) primaryFailure = ExceptionDispatchInfo.Capture(error);
                    else cleanupFailures.Add(error);
                }
                try
                {
                    await client.DisconnectAsync();
                }
                catch (Exception error)
                {
                    if (primaryFailure is null) primaryFailure = ExceptionDispatchInfo.Capture(error);
                    else cleanupFailures.Add(error);
                }
            }
            if (cleanupFailures.Count > 0)
                throw new AggregateException("Native task proof failed; subsequent cleanup errors follow the primary failure.",
                    new[] { primaryFailure!.SourceException }.Concat(cleanupFailures));
            primaryFailure?.Throw();
        }
        // Final operation: no success receipt if native wrapper assertions, trace, disconnect or disposal threw.
        if (acceptedReceipt is { } success)
            await File.WriteAllTextAsync(success.Path, success.Json);
    }

    private async Task CombinedTaskButtonAsync(Border surface, string taskId, string label, nint handle, VirtualKey key)
    {
        ButtonBase? target = null;
        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
        {
            var card = FindOptional<Border>(surface, "ChatTaskSuggestion_" + taskId);
            if (card is null) return false;
            target = FindDescendants<ButtonBase>(card).SingleOrDefault(button =>
                TaskActionName(button) == label);
            return target is { IsLoaded: true, IsEnabled: true, IsTabStop: true, ActualWidth: > 0 } && target.Focus(FocusState.Keyboard);
        }, label + " real Gateway action focusable"));
        await ui.RunOnUIAsync(() => target!.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }));
        await ui.RunOnUIAsync(() => WaitForRenderedConditionAsync(() =>
            ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(surface.XamlRoot), target), label + " focused"));
        await AssertTaskGeometryAsync(surface);
        await ui.RunOnUIAsync(() =>
        {
            var panel = Bounds(FindControl<FrameworkElement>(surface, "ChatTaskSuggestions"), surface);
            var bounds = Bounds(target!, surface);
            Assert.True(bounds.Top >= panel.Top - 1 && bounds.Bottom <= panel.Bottom + 1);
            Assert.Same(target, Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(surface.XamlRoot));
            Assert.Equal(label, FrameworkElementAutomationPeer.CreatePeerForElement(target!).GetName());
            NativeKeyboardProof.Press(handle, key);
        });
    }
}
