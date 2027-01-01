using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Tray.Tests.Presentation;
using OpenClawTray.Chat;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Characterization tests for <see cref="ChatComposerController"/>: local admission,
/// exact provider delegation, delayed-send draft/attachment survival, lifecycle
/// command routing (including attachments bypassing lifecycle parsing), reset
/// confirmation gating, queue/model/thinking/catalog delegation, and exactly-once
/// disposal with fenced late completions.
/// </summary>
public sealed class ChatComposerControllerTests
{
    private const string ReentrancyTimeoutVariable = "OPENCLAW_TRAY_TEST_REENTRANCY_TIMEOUT_SECONDS";
    // A deadlocked callback never completes, so a generous bound does not weaken the
    // reentrancy checks; it only absorbs scheduling latency on loaded runners.
    private static readonly TimeSpan ReentrancyTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(ReentrancyTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReentrancyHangGuard = ReentrancyTimeout + TimeSpan.FromSeconds(5);

    private static ChatThread MakeThread(string id = "session-1", string? thinkingLevel = null) =>
        new()
        {
            Id = id,
            Title = "Test Session",
            Status = ChatThreadStatus.Running,
            Activity = ChatActivity.Idle,
            ThinkingLevel = thinkingLevel,
            ThinkingContext = new(new(), new([new("high", "high"), new("custom-adaptive", "Custom")])),
        };

    private static ChatComposerInputs MakeInputs(
        long revision = 1,
        ChatThread? thread = null,
        string connectionState = "connected",
        bool sessionModelCatalogEligible = false) =>
        new(
            connectionState,
            false,
            thread ?? MakeThread(),
            System.Array.Empty<string>(),
            null,
            false,
            System.Array.Empty<ChatQueuedMessage>(),
            null,
            false,
            sessionModelCatalogEligible)
        {
            Revision = revision,
        };

    private static (ChatComposerViewModel Vm, ChatComposerController Controller, FakeChatComposerRuntimePort Port, ChatComposerHostActions HostActions)
        MakeController(ChatComposerHostActions? hostActions = null, RecordingUiDispatcher? dispatcher = null)
    {
        var vm = new ChatComposerViewModel(dispatcher ?? new RecordingUiDispatcher(), initialSpeakerMuted: false);
        vm.ApplyInputs(MakeInputs());
        var port = new FakeChatComposerRuntimePort();
        var actions = hostActions ?? new ChatComposerHostActions(null, null, null, null);
        var controller = new ChatComposerController(vm, port, actions);
        return (vm, controller, port, actions);
    }

    [Fact]
    public async Task SendAsync_EmptySubmitIsBlocked()
    {
        var (_, controller, port, _) = MakeController();

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.Equal(0, port.SendMessageCallCount);
    }

    [Fact]
    public void ComposerContentState_TracksTextAndAttachmentsAndNotifiesHost()
    {
        var changes = 0;
        var actions = new ChatComposerHostActions(
            null, null, null, null,
            ComposerChanged: () => changes++);
        var (vm, controller, _, _) = MakeController(actions);

        Assert.False(controller.HasUnsentComposerContent);
        vm.SetDraft("unsent text");
        Assert.True(controller.HasUnsentComposerContent);
        Assert.True(changes > 0);

        vm.SetDraft(string.Empty);
        var attachment = new ChatAttachment { FileName = "notes.txt" };
        vm.AddAttachments([attachment]);
        Assert.True(controller.HasUnsentComposerContent);

        vm.RemoveAttachment(attachment);
        Assert.False(controller.HasUnsentComposerContent);
    }

    [Fact]
    public void AttachmentPickerCompletionTargetsConversationWherePickerWasOpened()
    {
        Action<IReadOnlyList<ChatAttachment>>? completePicker = null;
        var actions = new ChatComposerHostActions(
            null,
            addAttachments => completePicker = addAttachments,
            null,
            null);
        var (vm, controller, _, _) = MakeController(actions);
        using (vm)
        using (controller)
        {
            vm.SetDraft("First conversation draft");
            actions.AttachmentPickerRequest!(controller.CreateAttachmentAppender());
            vm.ApplyInputs(MakeInputs(revision: 2, thread: MakeThread("session-2")));
            vm.SetDraft("Second conversation draft");

            var attachment = new ChatAttachment { FileName = "selected.txt" };
            completePicker!([attachment]);

            Assert.Equal("Second conversation draft", vm.Draft);
            Assert.Empty(vm.PendingAttachments);
            vm.ApplyInputs(MakeInputs(revision: 3));
            Assert.Equal("First conversation draft", vm.Draft);
            Assert.Same(attachment, Assert.Single(vm.PendingAttachments));
        }
    }

    [Fact]
    public async Task ComposerContentState_RetainsHiddenDraftsAndInFlightSends()
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft("First conversation draft");
            var hiddenAttachment = new ChatAttachment { FileName = "hidden.txt" };
            vm.AddAttachments([hiddenAttachment]);
            vm.ApplyInputs(MakeInputs(revision: 2, thread: MakeThread("session-2")));

            Assert.True(controller.HasUnsentComposerContent);

            vm.ApplyInputs(MakeInputs(revision: 3));
            vm.SetDraft(string.Empty);
            vm.SetDraft("Submitted message");
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var sending = controller.SendAsync();
            Assert.Empty(vm.Draft);
            Assert.True(controller.HasUnsentComposerContent);

            port.SendMessageGate.SetResult(true);
            Assert.True(await sending);
            Assert.False(controller.HasUnsentComposerContent);
        }
    }

    [Fact]
    public async Task VoiceTranscriptIsAppliedToConversationWhereCaptureStarted()
    {
        var capture = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = new ChatComposerHostActions(
            null, null, (_, _) => capture.Task, null);
        var (vm, controller, _, _) = MakeController(actions);
        using (vm)
        using (controller)
        {
            vm.SetDraft("First draft");
            controller.TestOnlyVoiceOperationCleanedUp = () => cleanedUp.TrySetResult();
            controller.StartVoiceRecording();

            vm.ApplyInputs(MakeInputs(revision: 2, thread: MakeThread("session-2")));
            vm.SetDraft("Second draft");
            capture.SetResult("dictated text");
            await cleanedUp.Task.WaitAsync(ReentrancyHangGuard);

            Assert.Equal("Second draft", vm.Draft);
            vm.ApplyInputs(MakeInputs(revision: 3));
            Assert.Equal("First draft dictated text", vm.Draft);
        }
    }

    [Theory]
    [InlineData("INVALID_REQUEST", true)]
    [InlineData("UNAVAILABLE", false)]
    public async Task RuntimePort_ClassifiesGatewayResponseErrors(
        string gatewayCode,
        bool expectedDefinitiveRejection)
    {
        var provider = new FakeChatDataProviderForComposerTests
        {
            SendException = GatewayRequestErrors.Create("Gateway response failure", gatewayCode, null)
        };
        var port = new ChatComposerRuntimePort(provider);

        var outcome = await port.SendMessageAsync(
            "agent:main:gateway-default",
            "message",
            Array.Empty<ChatAttachment>(),
            CancellationToken.None,
            "request-id");

        Assert.Equal(
            expectedDefinitiveRejection ? ChatSendOutcome.DefinitivelyRejected : ChatSendOutcome.Indeterminate,
            outcome);
    }

    [Fact]
    public async Task SendAsync_DisconnectedIsBlocked()
    {
        var vm = new ChatComposerViewModel(new RecordingUiDispatcher(), initialSpeakerMuted: false);
        vm.ApplyInputs(MakeInputs(connectionState: "disconnected"));
        vm.SetDraft("hello");
        var port = new FakeChatComposerRuntimePort();
        var controller = new ChatComposerController(vm, port, new ChatComposerHostActions(null, null, null, null));

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.Equal(0, port.SendMessageCallCount);
    }

    [Fact]
    public async Task SendAsync_OrdinaryMessage_CallsProviderExactlyOnceAndClearsDraft()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("hello world");

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(1, port.SendMessageCallCount);
        Assert.Equal(("session-1", "hello world", (IReadOnlyList<ChatAttachment>)System.Array.Empty<ChatAttachment>()), port.LastSendMessageCall);
        Assert.Equal(string.Empty, vm.Draft);
    }

    [Fact]
    public async Task SendAsync_TextBoxLineBreaks_AreSentAsLineFeeds()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("line one\rline two\r\nline three");

        Assert.True(await controller.SendAsync());

        Assert.Equal("line one\nline two\nline three", port.LastSendMessageCall!.Value.Message);
    }

    [Fact]
    public async Task SendAsync_ActiveTurn_AcceptedFollowUpClearsComposerAndAllowsAnotherDraft()
    {
        var (vm, controller, port, _) = MakeController();
        vm.ApplyInputs(MakeInputs(revision: 2) with { TurnActive = true });
        var attachment = new ChatAttachment { FileName = "notes.txt" };
        vm.AddAttachments([attachment]);
        vm.SetDraft("next message");

        Assert.True(await controller.SendAsync());
        Assert.Equal(string.Empty, vm.Draft);
        Assert.Empty(vm.PendingAttachments);
        Assert.False(vm.IsSending);
        Assert.Equal(1, port.SendMessageCallCount);

        vm.SetDraft("another message");
        Assert.True(vm.CanSend);
        Assert.True(await controller.SendAsync());
        Assert.Equal(string.Empty, vm.Draft);
        Assert.Equal(2, port.SendMessageCallCount);
    }

    [Fact]
    public async Task SendAsync_AttachmentOnlySubmission_SendsEmptyMessageAndClearsAttachment()
    {
        var (vm, controller, port, _) = MakeController();
        var attachment = new ChatAttachment { FileName = "a.png" };
        vm.AddAttachments(new[] { attachment });

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(1, port.SendMessageCallCount);
        Assert.Empty(vm.PendingAttachments);
    }

    [Fact]
    public async Task SendAsync_EditDuringDelayedSend_DoesNotClearTheEditedDraft()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("original");
        port.SendMessageGate = new TaskCompletionSource<bool>();

        var sendTask = controller.SendAsync();
        Assert.Equal(1, port.SendMessageCallCount);

        // User keeps typing while the send is still in flight.
        vm.SetDraft("original edited further");

        port.SendMessageGate.SetResult(true);
        var accepted = await sendTask;

        Assert.True(accepted);
        Assert.Equal("original edited further", vm.Draft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsync_ClearsImmediatelyAndSettlesOnlyTheOriginatingConversation(bool accepted)
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft("Send from the first conversation");
            var submittedAttachment = new ChatAttachment { FileName = "submitted.txt" };
            vm.AddAttachments([submittedAttachment]);
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var sending = controller.SendAsync();
            Assert.False(sending.IsCompleted);
            Assert.Empty(vm.Draft);
            Assert.Empty(vm.PendingAttachments);

            vm.ApplyInputs(MakeInputs(revision: 2, thread: MakeThread("session-2")));
            vm.SetDraft("Keep the second conversation draft");
            var secondAttachment = new ChatAttachment { FileName = "second.txt" };
            vm.AddAttachments([secondAttachment]);
            port.SendMessageGate.SetResult(accepted);
            Assert.Equal(accepted, await sending);
            Assert.Equal("Keep the second conversation draft", vm.Draft);
            Assert.Same(secondAttachment, Assert.Single(vm.PendingAttachments));

            vm.ApplyInputs(MakeInputs(revision: 3));
            Assert.Equal(accepted ? string.Empty : "Send from the first conversation", vm.Draft);
            if (accepted)
                Assert.Empty(vm.PendingAttachments);
            else
                Assert.Same(submittedAttachment, Assert.Single(vm.PendingAttachments));
        }
    }

    [Fact]
    public async Task SendAsync_RejectionDoesNotOverwriteNewTypingOrLoseSubmittedAttachments()
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft("Submitted text");
            var submitted = new ChatAttachment { FileName = "submitted.txt" };
            vm.AddAttachments([submitted]);
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = controller.SendAsync();

            vm.SetDraft("New typing");
            var added = new ChatAttachment { FileName = "added.txt" };
            vm.AddAttachments([added]);
            port.SendMessageGate.SetResult(false);

            Assert.False(await sending);
            Assert.Equal("Submitted text\nNew typing", vm.Draft);
            Assert.Collection(vm.PendingAttachments,
                attachment => Assert.Same(submitted, attachment),
                attachment => Assert.Same(added, attachment));
        }
    }

    [Fact]
    public async Task SendAsync_AttachmentAddedWhileInFlight_SurvivesAcceptedSend()
    {
        var (vm, controller, port, _) = MakeController();
        var submitted = new ChatAttachment { FileName = "submitted.png" };
        vm.AddAttachments(new[] { submitted });
        port.SendMessageGate = new TaskCompletionSource<bool>();

        var sendTask = controller.SendAsync();
        var addedLater = new ChatAttachment { FileName = "added-later.png" };
        controller.AddAttachments([addedLater]);

        port.SendMessageGate.SetResult(true);
        await sendTask;

        Assert.Single(vm.PendingAttachments);
        Assert.Same(addedLater, vm.PendingAttachments[0]);
    }

    [Fact]
    public async Task SendAsync_RejectedSend_PreservesDraftAndAttachments()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("keep me");
        var attachment = new ChatAttachment { FileName = "keep.png" };
        vm.AddAttachments(new[] { attachment });
        port.SendMessageGate = new TaskCompletionSource<bool>();
        port.SendMessageGate.SetResult(false);

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.Equal("keep me", vm.Draft);
        Assert.Single(vm.PendingAttachments);
    }

    [Fact]
    public async Task DiscardingSessionDuringPreparation_FencesItsSendWithoutBlockingOtherSessions()
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            controller.BindSelectionHandoff(_ => { });
            vm.SetDraft("remove this");
            var preparationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishPreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.TestOnlyAfterEntryBeforePortInvocation = async () =>
            {
                preparationReached.SetResult();
                await finishPreparation.Task.WaitAsync(ReentrancyHangGuard);
            };

            var sendingRemovedSession = controller.SendAsync();
            try
            {
                await preparationReached.Task.WaitAsync(ReentrancyHangGuard);
                controller.DiscardConversationDraft("session-1");
                Assert.True(controller.TrySelectSession("session-1"));
            }
            finally
            {
                finishPreparation.TrySetResult();
            }

            Assert.False(await sendingRemovedSession.WaitAsync(ReentrancyHangGuard));
            Assert.Equal(0, port.SendMessageCallCount);
            Assert.Empty(vm.Draft);
            Assert.False(vm.IsSending);

            controller.TestOnlyAfterEntryBeforePortInvocation = null;
            vm.ApplyInputs(MakeInputs(revision: 2, thread: MakeThread("session-1")));
            vm.SetDraft("send again after reopening");
            Assert.True(await controller.SendAsync());
            Assert.Equal(1, port.SendMessageCallCount);

            vm.ApplyInputs(MakeInputs(revision: 3, thread: MakeThread("session-2")));
            vm.SetDraft("keep this");
            Assert.True(await controller.SendAsync());
            Assert.Equal(2, port.SendMessageCallCount);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAsync_ClearsSubmittedPrefixAndKeepsTypingDuringPreparation(bool accepted)
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft("Submitted message");
            var preparationReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishPreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.TestOnlyAfterEntryBeforePortInvocation = async () =>
            {
                preparationReached.SetResult();
                await finishPreparation.Task.WaitAsync(ReentrancyHangGuard);
            };
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var sending = controller.SendAsync();
            await preparationReached.Task.WaitAsync(ReentrancyHangGuard);
            vm.SetDraft("Submitted message plus follow-up");
            finishPreparation.SetResult();
            port.SendMessageGate.SetResult(accepted);

            Assert.Equal(accepted, await sending.WaitAsync(ReentrancyHangGuard));
            Assert.Equal(accepted ? " plus follow-up" : "Submitted message plus follow-up", vm.Draft);
            Assert.Equal("Submitted message", port.LastSendMessageCall?.Message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_ThrowingOrCancelledDispatchRestoresContentAndReleasesSendGate(bool cancelled)
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft("Restore this message");
            var attachment = new ChatAttachment { FileName = "restore.txt" };
            vm.AddAttachments([attachment]);
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = controller.SendAsync();
            Assert.Empty(vm.Draft);
            Assert.Empty(vm.PendingAttachments);
            if (cancelled)
                port.SendMessageGate.SetCanceled();
            else
                port.SendMessageGate.SetException(new InvalidOperationException("Dispatch failed"));

            Assert.False(await sending);
            Assert.Equal("Restore this message", vm.Draft);
            Assert.Same(attachment, Assert.Single(vm.PendingAttachments));
            Assert.False(vm.IsSending);
            port.SendMessageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            port.SendMessageGate.SetResult(true);
            Assert.True(await controller.SendAsync());
        }
    }

    [Fact]
    public async Task SendAsync_OneOperationAtATime_SecondCallWhileSendingIsBlocked()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("first");
        port.SendMessageGate = new TaskCompletionSource<bool>();

        var firstSend = controller.SendAsync();
        var secondAccepted = await controller.SendAsync();

        Assert.False(secondAccepted);
        Assert.Equal(1, port.SendMessageCallCount);

        port.SendMessageGate.SetResult(true);
        await firstSend;
    }

    [Fact]
    public async Task SendAsync_TwiceBeforeVmDrain_WithHeldDispatcher_OnlyOnePortInvocationThenAllowedAfterCompletion()
    {
        // A dispatcher that holds enqueued work leaves the projected busy state
        // stale. The controller's per-conversation operation gate must still
        // prevent a duplicate provider call for the same conversation.
        var dispatcher = new RecordingUiDispatcher { HasThreadAccess = false, RunEnqueuedImmediately = false };
        var (vm, controller, port, _) = MakeController(dispatcher: dispatcher);
        vm.SetDraft("first");
        dispatcher.FlushPending(); // apply the draft so SendAsync's synchronous admission checks see it.
        port.SendMessageGate = new TaskCompletionSource<bool>();

        var firstSend = controller.SendAsync();

        // The VM's busy-state mutation is queued, not yet applied.
        Assert.False(vm.IsSending);

        var secondAccepted = await controller.SendAsync();

        Assert.False(secondAccepted);
        Assert.Equal(1, port.SendMessageCallCount);

        port.SendMessageGate.SetResult(true);
        var firstAccepted = await firstSend;
        dispatcher.FlushPending();

        Assert.True(firstAccepted);

        // After the first send has fully completed (the gate is released in
        // SendAsync's finally block), a further send must be allowed again.
        port.SendMessageGate = new TaskCompletionSource<bool>();
        vm.SetDraft("second");
        dispatcher.FlushPending();

        var thirdSend = controller.SendAsync();
        port.SendMessageGate.SetResult(true);
        var thirdAccepted = await thirdSend;

        Assert.True(thirdAccepted);
        Assert.Equal(2, port.SendMessageCallCount);
    }

    [Fact]
    public void Disposed_FieldIsDeclaredVolatile()
    {
        // The operation-registration gate protects final admission checks, while
        // public entry points deliberately retain cheap lock-free rejects. Those
        // reads rely on volatile visibility.
        var field = typeof(ChatComposerController).GetField(
            "_disposed",
            BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(field);
        Assert.Contains(typeof(IsVolatile), field!.GetRequiredCustomModifiers());
    }

    [Fact]
    public void TrySelectSession_RequiresLiveRootAndPreservesDraft()
    {
        var (vm, controller, _, _) = MakeController();
        vm.SetDraft("Unsent sidebar draft");
        Assert.False(controller.TrySelectSession("agent:main:main"));
        string? selected = null;
        controller.BindSelectionHandoff(key => selected = key);
        Assert.True(controller.TrySelectSession("agent:research:thread"));
        Assert.Equal("agent:research:thread", selected);
        Assert.Equal("Unsent sidebar draft", vm.Draft);
        controller.Dispose();
        Assert.False(controller.TrySelectSession("agent:main:main"));
        Assert.Equal("agent:research:thread", selected);
    }

    [Fact]
    public async Task SendAsync_NewCommand_HandsCanonicalSessionKeyToBoundSelection()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/new");
        port.ExecuteLifecycleGate = new TaskCompletionSource<ChatLifecycleCommandResult>();
        port.ExecuteLifecycleGate.SetResult(new ChatLifecycleCommandResult(
            ChatLifecycleCommandKind.New,
            Succeeded: true,
            NewSessionKey: "new-session-key"));
        string? handedOff = null;
        controller.BindSelectionHandoff(key => handedOff = key);

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(1, port.ExecuteLifecycleCallCount);
        Assert.Equal(ChatLifecycleCommandKind.New, port.LastLifecycleCall!.Value.Command);
        Assert.Equal("new-session-key", handedOff);
        Assert.Equal(0, port.SendMessageCallCount);
    }

    [Fact]
    public async Task NewNavigationReleasesSetupBindingBeforeAwaitAndReconnectCannotRestoreOldTarget()
    {
        var binding = new OpenClawTray.Presentation.SetupNativeChatBinding();
        var request = new OpenClawTray.Presentation.SetupNativeNavigationRequest(new(
            new(OpenClaw.SetupEngine.SetupCompletionIntent.CustodianOnboarding,
                "test", "endpoint", "provider/model", "main", 1,
                IdentityBinding: new string('A', 64), SessionKey: "session-1"),
            new(OpenClaw.SetupEngine.SetupNativeDestination.Chat, "session-1")));
        binding.Bind(request);
        var presentation = new OpenClawTray.Presentation.SetupNativeChatPresentation();
        presentation.Bind(request);
        string mountedThread = "session-1";
        var actions = new ChatComposerHostActions(null, null, null, null,
            SessionNavigationStarting: () =>
            {
                binding.Invalidate();
                presentation.Bind(binding.Request);
            },
            SessionSelected: (key, previous) =>
            {
                Assert.Equal("session-1", previous);
                mountedThread = key;
            });
        var (vm, controller, port, _) = MakeController(actions);
        using (controller)
        using (vm)
        {
            controller.BindSelectionHandoff(key =>
            {
                Assert.Null(binding.Request);
                Assert.Equal("session-1", mountedThread);
                vm.ApplyInputs(MakeInputs(2, MakeThread(key)));
            });
            vm.SetDraft("/new");
            port.ExecuteLifecycleGate = new();
            var send = controller.SendAsync();
            Assert.False(send.IsCompleted);
            Assert.Null(binding.Request);
            port.ExecuteLifecycleGate.SetResult(new(ChatLifecycleCommandKind.New, true, "session-B"));
            Assert.True(await send);
            Assert.Equal("session-B", mountedThread);

            // Any already-queued setup refresh must be inert after admitted navigation.
            presentation.Evaluate(() => throw new InvalidOperationException("Must not check old owner"),
                _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
                () => Assert.Fail("Must not dispose B"), () => Assert.Fail("Must not hide B"));
            vm.SetDraft("Send to the new conversation");
            Assert.True(await controller.SendAsync());
            Assert.Equal("session-B", port.LastSendMessageCall!.Value.ThreadId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedNew_RespectsLaterNavigationAndPreservesNewerDraft(bool selectAnotherSession)
    {
        var notifications = new List<string>();
        var actions = new ChatComposerHostActions(null, null, null, null,
            SessionSelected: (key, _) => notifications.Add(key));
        var (vm, controller, port, _) = MakeController(actions);
        using (controller)
        using (vm)
        {
            var selected = "session-1";
            controller.BindSelectionHandoff(key => selected = key);
            vm.SetDraft("/new");
            port.ExecuteLifecycleGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var send = controller.SendAsync();
            Assert.False(send.IsCompleted);

            if (selectAnotherSession)
                Assert.True(controller.TrySelectSession("session-user-selected"));
            else
                controller.InvalidatePendingSessionNavigation();
            vm.SetDraft("Newer draft");
            port.ExecuteLifecycleGate.SetResult(new(ChatLifecycleCommandKind.New, true, "late-session"));

            Assert.True(await send);
            Assert.Equal(selectAnotherSession ? "session-user-selected" : "session-1", selected);
            Assert.Equal(selectAnotherSession ? new[] { "session-user-selected" } : [], notifications);
            Assert.Equal("Newer draft", vm.Draft);
            Assert.False(vm.IsSending);
            Assert.Equal(0, port.SendMessageCallCount);

            Assert.True(controller.TrySelectSession("session-after-return"));
            Assert.Equal("session-after-return", selected);
        }
    }

    [Fact]
    public async Task DisposedNewNavigationDoesNotNotifyHostSelection()
    {
        var selected = 0;
        var actions = new ChatComposerHostActions(null, null, null, null,
            SessionSelected: (_, _) => selected++);
        var (vm, controller, port, _) = MakeController(actions);
        using (vm)
        {
            controller.BindSelectionHandoff(_ => Assert.Fail("Stale root handoff"));
            vm.SetDraft("/new");
            port.ExecuteLifecycleGate = new();
            var send = controller.SendAsync();
            controller.Dispose();
            port.ExecuteLifecycleGate.SetResult(new(ChatLifecycleCommandKind.New, true, "session-B"));
            Assert.False(await send);
            Assert.Equal(0, selected);
        }
    }

    [Fact]
    public void SelectionDisposedDuringRootHandoffDoesNotNotifyHost()
    {
        var notifications = 0;
        var actions = new ChatComposerHostActions(null, null, null, null,
            SessionSelected: (_, _) => notifications++);
        var (vm, controller, _, _) = MakeController(actions);
        using (vm)
        {
            controller.BindSelectionHandoff(_ => controller.Dispose());
            Assert.False(controller.TrySelectSession("session-B"));
            Assert.Equal(0, notifications);
        }
    }

    [Fact]
    public async Task HiddenHostCancelsVoiceWithoutLosingDraftOrAcceptingLateTranscript()
    {
        var capture = new TaskCompletionSource<string?>();
        var cleanedUp = new TaskCompletionSource();
        CancellationToken token = default;
        var actions = new ChatComposerHostActions(null, null,
            (ct, _) => { token = ct; return capture.Task; }, null);
        var (vm, controller, _, _) = MakeController(actions);
        using (controller)
        using (vm)
        {
            vm.SetDraft("Keep this draft");
            var attachment = new ChatAttachment { FileName = "keep.png" };
            vm.AddAttachments([attachment]);
            controller.TestOnlyVoiceOperationCleanedUp = () => cleanedUp.TrySetResult();
            controller.StartVoiceRecording();
            Assert.True(vm.IsRecording);
            controller.CancelVoiceRecording();
            Assert.True(token.IsCancellationRequested);
            Assert.False(vm.IsRecording);
            capture.SetResult("Late hidden transcript");
            await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Keep this draft", vm.Draft);
            Assert.Same(attachment, Assert.Single(vm.PendingAttachments));
            Assert.False(controller.IsDisposed);
        }
    }

    [Fact]
    public async Task SendAsync_Compact_UsesQueuePathNotLifecycleExecute()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/compact");

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(1, port.EnqueueCompactCallCount);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
        Assert.Equal(0, port.SendMessageCallCount);
    }

    [Fact]
    public async Task SendAsync_Compact_DisposedWhileEnqueueInFlight_DoesNotReportAccepted()
    {
        // /compact must recheck disposal/generation after its await too, exactly
        // like the ordinary-send and lifecycle-execute paths: an enqueue that
        // resolves true after the controller was disposed must not be reported (or
        // treated) as an accepted send outcome.
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/compact");
        port.EnqueueCompactGate = new TaskCompletionSource<bool>();

        var sendTask = controller.SendAsync();
        Assert.Equal(1, port.EnqueueCompactCallCount);
        controller.Dispose();
        port.EnqueueCompactGate.SetResult(true);
        var accepted = await sendTask;

        Assert.False(accepted);
    }

    [Theory]
    [InlineData("/stop")]
    [InlineData(" /STOP ")]
    public async Task SendAsync_Stop_InvokesStopResponseInsteadOfSendMessage(string input)
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.ApplyInputs(MakeInputs(revision: 2) with { TurnActive = true });
            vm.SetDraft(input);

            var accepted = await controller.SendAsync();

            Assert.True(accepted);
            Assert.Equal(1, port.StopCallCount);
            Assert.Equal("session-1", port.LastStopThreadId);
            Assert.NotNull(port.LastStopToken);
            Assert.Equal(0, port.SendMessageCallCount);
            Assert.Equal(0, port.EnqueueCompactCallCount);
            Assert.Equal(0, port.ExecuteLifecycleCallCount);
            Assert.Equal(string.Empty, vm.Draft);
            Assert.False(vm.IsSending);
        }
    }

    [Fact]
    public async Task SendAsync_Stop_DisposedWhileStopInFlight_DoesNotReportAccepted()
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        {
            vm.SetDraft("/stop");
            port.StopGate = new TaskCompletionSource();

            var sendTask = controller.SendAsync();
            Assert.Equal(1, port.StopCallCount);
            Assert.NotNull(port.LastStopToken);
            Assert.False(port.LastStopToken!.Value.IsCancellationRequested);

            controller.Dispose();
            Assert.True(port.LastStopToken!.Value.IsCancellationRequested);
            port.StopGate.SetResult();
            var accepted = await sendTask;

            Assert.False(accepted);
            Assert.Equal(0, port.SendMessageCallCount);
        }
    }

    [Theory]
    [InlineData("/stop now", false)]
    [InlineData("/stop", true)]
    public async Task SendAsync_StopWithArgumentsOrAttachments_FallsThroughToSendMessage(
        string input,
        bool withAttachment)
    {
        var (vm, controller, port, _) = MakeController();
        using (vm)
        using (controller)
        {
            vm.SetDraft(input);
            if (withAttachment)
                vm.AddAttachments([new ChatAttachment { FileName = "a.png" }]);

            var accepted = await controller.SendAsync();

            Assert.True(accepted);
            Assert.Equal(0, port.StopCallCount);
            Assert.Equal(1, port.SendMessageCallCount);
            Assert.Equal(input, port.LastSendMessageCall!.Value.Message);
        }
    }

    [Fact]
    public async Task AllPublicEntryPoints_NoOpAfterDispose_WithZeroProviderHostOrViewModelCalls()
    {
        var voiceRequestCalls = 0;
        var confirmResetCalls = 0;
        var speakerMuteCalls = 0;
        var actions = new ChatComposerHostActions(
            ConfirmResetAsync: (_, _) => { confirmResetCalls++; return Task.FromResult(true); },
            AttachmentPickerRequest: null,
            VoiceCaptureRequest: (_, _) => { voiceRequestCalls++; return Task.FromResult<string?>("x"); },
            SpeakerMuteChanged: _ => speakerMuteCalls++);
        var (vm, controller, port, _) = MakeController(actions);
        var handoffCalls = 0;
        controller.BindSelectionHandoff(_ => handoffCalls++);

        controller.Dispose();
        Assert.True(controller.IsDisposed);

        // Re-bind after dispose must also no-op (BindSelectionHandoff itself checks
        // disposed before touching the field).
        var rebindHandoffCalls = 0;
        controller.BindSelectionHandoff(_ => rebindHandoffCalls++);

        Assert.False(controller.TrySelectSession("some-thread"));
        controller.Stop();
        controller.CancelQueuedMessage("q1");
        controller.SetModel("model-x");
        controller.ClearModel();
        controller.SetThinkingLevel("high");
        controller.RequestCommandCatalog();
        controller.AddAttachments([new ChatAttachment { FileName = "a.png" }]);
        controller.AddAttachments(new[] { new ChatAttachment { FileName = "b.png" } });
        controller.RemoveAttachment(new ChatAttachment { FileName = "c.png" });
        controller.ToggleSpeakerMuted();
        controller.StartVoiceRecording();
        controller.StopVoiceRecording();
        var sendAccepted = await controller.SendAsync();
        var sendCoreAccepted = await controller
            .SendCoreAsync("thread", "Title", "hello", Array.Empty<ChatAttachment>());

        // Zero calls reached the port, the host actions, or mutated the view model.
        Assert.Equal(0, port.SendMessageCallCount);
        Assert.Equal(0, port.EnqueueCompactCallCount);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
        Assert.Equal(0, port.StopCallCount);
        Assert.Equal(0, port.CancelQueuedCallCount);
        Assert.Equal(0, port.SetModelCallCount);
        Assert.Equal(0, port.ClearModelCallCount);
        Assert.Equal(0, port.SetThinkingLevelCallCount);
        Assert.Equal(0, port.EnsureCommandCatalogCallCount);
        Assert.Equal(0, voiceRequestCalls);
        Assert.Equal(0, confirmResetCalls);
        Assert.Equal(0, speakerMuteCalls);
        Assert.Equal(0, handoffCalls);
        Assert.Equal(0, rebindHandoffCalls);
        Assert.Empty(vm.PendingAttachments);
        Assert.False(vm.IsSpeakerMuted);
        Assert.False(vm.IsRecording);
        Assert.False(sendAccepted);
        Assert.False(sendCoreAccepted);
    }

    [Fact]
    public async Task SendAsync_Reset_ConfirmationDeclined_DoesNotExecute()
    {
        var actions = new ChatComposerHostActions(
            ConfirmResetAsync: (_, _) => Task.FromResult(false),
            null, null, null);
        var (vm, controller, port, _) = MakeController(actions);
        vm.SetDraft("/reset");

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
    }

    [Fact]
    public async Task SendAsync_Reset_ConfirmationAccepted_Executes()
    {
        var actions = new ChatComposerHostActions(
            ConfirmResetAsync: (_, _) => Task.FromResult(true),
            null, null, null);
        var (vm, controller, port, _) = MakeController(actions);
        vm.SetDraft("/reset");
        port.ExecuteLifecycleGate = new TaskCompletionSource<ChatLifecycleCommandResult>();
        port.ExecuteLifecycleGate.SetResult(new ChatLifecycleCommandResult(ChatLifecycleCommandKind.Reset, Succeeded: true));

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(ChatLifecycleCommandKind.Reset, port.LastLifecycleCall!.Value.Command);
    }

    [Fact]
    public async Task SendAsync_Reset_ConfirmationFault_ReturnsFalseAndRestoresSendingState()
    {
        var actions = new ChatComposerHostActions(
            ConfirmResetAsync: (_, _) => Task.FromException<bool>(
                new InvalidOperationException("dialog failed")),
            null, null, null);
        var (vm, controller, port, _) = MakeController(actions);
        vm.SetDraft("/reset");

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.False(vm.IsSending);
        Assert.Equal("/reset", vm.Draft);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
    }

    [Fact]
    public async Task SendAsync_LifecycleFault_ReturnsFalseAndRestoresSendingState()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/new");
        port.ExecuteLifecycleGate = new TaskCompletionSource<ChatLifecycleCommandResult>();
        port.ExecuteLifecycleGate.SetException(new InvalidOperationException("lifecycle failed"));

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.False(vm.IsSending);
        Assert.Equal("/new", vm.Draft);
        Assert.Equal(1, port.ExecuteLifecycleCallCount);
    }

    [Fact]
    public async Task SendAsync_Reset_DisposedWhileConfirmationDialogOpen_DoesNotExecute()
    {
        // Guards against a controller disposed (e.g. provider replaced/host torn
        // down) while the user is still looking at the reset confirmation dialog:
        // the confirmation resuming with "true" must not still execute the
        // destructive reset command against a disposed controller/port.
        var confirmGate = new TaskCompletionSource<bool>();
        var actions = new ChatComposerHostActions(
            ConfirmResetAsync: (_, _) => confirmGate.Task,
            null, null, null);
        var (vm, controller, port, _) = MakeController(actions);
        vm.SetDraft("/reset");

        var sendTask = controller.SendAsync();
        controller.Dispose();
        confirmGate.SetResult(true);
        var accepted = await sendTask;

        Assert.False(accepted);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
    }

    [Fact]
    public async Task SendAsync_New_DisposedBeforeLifecycleExecuteCompletes_DoesNotInvokeSelectionHandoff()
    {
        // Guards against a "/new" whose ExecuteLifecycleCommandAsync resolves after
        // dispose: the stale session-key handoff must not fire into a torn-down root.
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/new");
        port.ExecuteLifecycleGate = new TaskCompletionSource<ChatLifecycleCommandResult>();
        string? handedOff = null;
        controller.BindSelectionHandoff(key => handedOff = key);

        var sendTask = controller.SendAsync();
        controller.Dispose();
        port.ExecuteLifecycleGate.SetResult(new ChatLifecycleCommandResult(
            ChatLifecycleCommandKind.New,
            Succeeded: true,
            NewSessionKey: "new-session-key"));
        var accepted = await sendTask;

        Assert.False(accepted);
        Assert.Null(handedOff);
    }

    [Fact]
    public async Task SendAsync_AttachmentsBypassLifecycleParsing()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("/new");
        vm.AddAttachments(new[] { new ChatAttachment { FileName = "a.png" } });

        var accepted = await controller.SendAsync();

        Assert.True(accepted);
        Assert.Equal(0, port.ExecuteLifecycleCallCount);
        Assert.Equal(1, port.SendMessageCallCount);
        Assert.Equal("/new", port.LastSendMessageCall!.Value.Message);
    }

    [Fact]
    public void Stop_DelegatesExactlyOnceWithCurrentThreadId()
    {
        var (_, controller, port, _) = MakeController();

        controller.Stop();

        // FireAndForget invokes the port call synchronously (only the awaiting of
        // its result is deferred), so the call count is observable immediately —
        // this also preserves call order for rapid successive invocations.
        Assert.Equal(1, port.StopCallCount);
        Assert.Equal("session-1", port.LastStopThreadId);
    }

    [Fact]
    public void CancelQueuedMessage_DelegatesExactId()
    {
        var (_, controller, port, _) = MakeController();

        controller.CancelQueuedMessage("queued-42");

        Assert.Equal(1, port.CancelQueuedCallCount);
        Assert.Equal(("session-1", "queued-42"), port.LastCancelQueuedCall);
    }

    [Fact]
    public void SetModel_DelegatesConcreteModel()
    {
        var (_, controller, port, _) = MakeController();

        controller.SetModel("gpt-5");

        Assert.Equal(1, port.SetModelCallCount);
        Assert.Equal(0, port.ClearModelCallCount);
        Assert.Equal(("session-1", "gpt-5"), port.LastSetModelCall);
    }

    [Fact]
    public async Task ReconcileModelCatalog_LateSupersededResultCannotReplaceSelectedSession()
    {
        var (vm, controller, port, _) = MakeController();
        port.SupportsSessionScopedModelCatalog = true;
        var first = new TaskCompletionSource<ModelsListInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<ModelsListInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        port.SessionModelsBehavior = async (key, _) => key == "session-1"
            ? await first.Task
            : await second.Task;

        var firstInputs = MakeInputs(revision: 2, sessionModelCatalogEligible: true);
        vm.ApplyInputs(firstInputs);
        var firstLoad = controller.ReconcileModelCatalogAsync(firstInputs);
        var secondInputs = MakeInputs(
            revision: 3,
            thread: MakeThread("session-2"),
            sessionModelCatalogEligible: true);
        vm.ApplyInputs(secondInputs);
        var secondLoad = controller.ReconcileModelCatalogAsync(secondInputs);

        second.SetResult(new ModelsListInfo
        {
            Models = [new ModelInfo { Id = "worker-2", Name = "Worker 2" }],
        });
        await secondLoad;
        Assert.Equal("session-2", vm.SessionModelCatalog?.SessionKey);
        Assert.Equal("worker-2", Assert.Single(vm.SessionModelCatalog!.Choices).Id);

        first.SetResult(new ModelsListInfo
        {
            Models = [new ModelInfo { Id = "worker-1", Name = "Worker 1" }],
        });
        await firstLoad;
        Assert.Equal("session-2", vm.SessionModelCatalog?.SessionKey);
        Assert.Equal("worker-2", Assert.Single(vm.SessionModelCatalog!.Choices).Id);
    }

    [Fact]
    public async Task ReconcileModelCatalog_PersistentFailureDisablesScopedChoicesAfterOneRetry()
    {
        var (vm, controller, port, _) = MakeController();
        port.SupportsSessionScopedModelCatalog = true;
        port.SessionModelsBehavior = (_, _) => Task.FromResult<ModelsListInfo?>(null);
        var inputs = MakeInputs(revision: 2, sessionModelCatalogEligible: true);
        vm.ApplyInputs(inputs);

        await controller.ReconcileModelCatalogAsync(inputs);

        Assert.Equal(["session-1", "session-1"], port.RequestedSessionModelKeys);
        Assert.Equal(ChatModelCatalogStatus.Unavailable, vm.SessionModelCatalog?.Status);
        Assert.Empty(vm.SessionModelCatalog!.Choices);
    }

    [Fact]
    public async Task ReconcileModelCatalog_InvalidationRecoversAfterUnavailableCatalog()
    {
        var (vm, controller, port, _) = MakeController();
        using (controller)
        using (vm)
        {
            port.SupportsSessionScopedModelCatalog = true;
            port.SessionModelsBehavior = (_, _) => Task.FromResult<ModelsListInfo?>(null);
            var inputs = MakeInputs(revision: 2, sessionModelCatalogEligible: true);
            vm.ApplyInputs(inputs);
            await controller.ReconcileModelCatalogAsync(inputs);
            Assert.Equal(ChatModelCatalogStatus.Unavailable, vm.SessionModelCatalog?.Status);

            port.SessionModelsBehavior = (_, _) => Task.FromResult<ModelsListInfo?>(new ModelsListInfo
            {
                Models = [new ModelInfo { Id = "worker", Name = "Worker" }],
            });
            port.ModelCatalogRevision++;
            var refreshed = inputs with { Revision = 3, ModelCatalogRevision = port.ModelCatalogRevision };
            vm.ApplyInputs(refreshed);
            await controller.ReconcileModelCatalogAsync(refreshed);

            Assert.Equal(ChatModelCatalogStatus.Ready, vm.SessionModelCatalog?.Status);
            Assert.Equal("worker", Assert.Single(vm.SessionModelCatalog!.Choices).Id);
            Assert.Equal(3, port.RequestedSessionModelKeys.Count);
        }
    }

    [Fact]
    public async Task ReconcileModelCatalog_DistinguishesOpaqueFieldsContainingColons()
    {
        var (vm, controller, port, _) = MakeController();
        port.SupportsSessionScopedModelCatalog = true;
        port.SessionModelsBehavior = (key, _) => Task.FromResult<ModelsListInfo?>(new ModelsListInfo
        {
            Models = [new ModelInfo { Id = key, Name = key }],
        });
        var firstInputs = MakeInputs(
            revision: 2,
            thread: MakeThread("agent:a:b") with
            {
                Model = "c:d",
                ModelProvider = "provider",
                AgentId = "agent",
            },
            sessionModelCatalogEligible: true);
        vm.ApplyInputs(firstInputs);
        await controller.ReconcileModelCatalogAsync(firstInputs);
        var secondInputs = MakeInputs(
            revision: 3,
            thread: MakeThread("agent:a:b:c") with
            {
                Model = "d",
                ModelProvider = "provider",
                AgentId = "agent",
            },
            sessionModelCatalogEligible: true);
        vm.ApplyInputs(secondInputs);

        await controller.ReconcileModelCatalogAsync(secondInputs);

        Assert.Equal(["agent:a:b", "agent:a:b:c"], port.RequestedSessionModelKeys);
        Assert.Equal("agent:a:b:c", vm.SessionModelCatalog?.SessionKey);
    }

    [Theory]
    [InlineData("disconnected", false)]
    [InlineData("connecting", false)]
    [InlineData("connected", true)]
    public void SessionOptions_RejectStaleUnavailableActionsAndResumeAfterReconnect(string state, bool disabled)
    {
        var (vm, controller, port, _) = MakeController();
        using (controller)
        using (vm)
        {
            vm.ApplyInputs(MakeInputs(revision: 2, connectionState: state) with { MessageOptionsDisabled = disabled });
            controller.SetModel("provider/model");
            controller.ClearModel();
            controller.SetThinkingLevel("custom-adaptive");
            controller.ClearThinkingLevel();
            Assert.Equal(0, port.SetModelCallCount);
            Assert.Equal(0, port.ClearModelCallCount);
            Assert.Equal(0, port.SetThinkingLevelCallCount);
            Assert.Equal(0, port.ClearThinkingLevelCallCount);

            vm.ApplyInputs(MakeInputs(revision: 3));
            controller.SetModel("provider/model");
            controller.ClearModel();
            controller.SetThinkingLevel("custom-adaptive");
            controller.ClearThinkingLevel();
            Assert.Equal(1, port.SetModelCallCount);
            Assert.Equal(1, port.ClearModelCallCount);
            Assert.Equal(("session-1", "custom-adaptive"), port.LastSetThinkingLevelCall);
            Assert.Equal(1, port.ClearThinkingLevelCallCount);
        }
    }

    [Fact]
    public void ClearModel_CallsExplicitClearNotSet()
    {
        var (_, controller, port, _) = MakeController();

        controller.ClearModel();

        Assert.Equal(1, port.ClearModelCallCount);
        Assert.Equal(0, port.SetModelCallCount);
    }

    [Fact]
    public void SetModel_RapidSuccessiveCalls_InvokeThePortSynchronouslyInCallOrder()
    {
        // The port call itself must happen synchronously at the call site (only
        // awaiting its completion is deferred), so two rapid model picks reach the
        // provider in the order the user made them, not in whatever order a
        // thread-pool-deferred invocation happens to schedule them.
        var (_, controller, port, _) = MakeController();

        controller.SetModel("first-pick");
        controller.SetModel("second-pick");

        Assert.Equal(new[] { "first-pick", "second-pick" }, port.SetModelCallOrder);
    }

    [Fact]
    public void SetThinkingLevel_DelegatesExactLevel()
    {
        var (_, controller, port, _) = MakeController();

        controller.SetThinkingLevel("high");

        Assert.Equal(1, port.SetThinkingLevelCallCount);
        Assert.Equal(0, port.ClearThinkingLevelCallCount);
        Assert.Equal(("session-1", "high"), port.LastSetThinkingLevelCall);
    }

    [Fact]
    public void ThinkingOptions_RejectStaleUnsupportedChoiceAndAllowExplicitResetWhenUnknown()
    {
        var (vm, controller, port, _) = MakeController();
        using (controller)
        using (vm)
        {
            vm.ApplyInputs(MakeInputs(2, MakeThread(thinkingLevel: "high") with
            {
                ThinkingContext = new(new(), new([new("off", "Off")])),
            }));
            controller.SetThinkingLevel("high");
            controller.SetThinkingLevel("low");
            Assert.Equal(0, port.SetThinkingLevelCallCount);
            controller.SetThinkingLevel("off");
            Assert.Equal(("session-1", "off"), port.LastSetThinkingLevelCall);

            vm.ApplyInputs(MakeInputs(3, MakeThread(thinkingLevel: "high") with { ThinkingContext = null }));
            controller.SetThinkingLevel("off");
            Assert.Equal(1, port.SetThinkingLevelCallCount);
            controller.ClearThinkingLevel();
            Assert.Equal(1, port.ClearThinkingLevelCallCount);
            controller.SetModel("new/model");
            controller.ClearModel();
            Assert.Equal(1, port.SetModelCallCount);
            Assert.Equal(1, port.ClearModelCallCount);
            Assert.Equal(1, port.SetThinkingLevelCallCount);
            Assert.Equal(1, port.ClearThinkingLevelCallCount);

            vm.ApplyInputs(MakeInputs(4, MakeThread() with { ThinkingContext = null }));
            Assert.True(vm.Inputs!.CanChangeSessionOptions);
        }
    }

    [Fact]
    public void ClearThinkingLevel_FromOff_DelegatesExplicitClearNotConcreteLevel()
    {
        var vm = new ChatComposerViewModel(new RecordingUiDispatcher(), initialSpeakerMuted: false);
        vm.ApplyInputs(MakeInputs(thread: MakeThread(thinkingLevel: "off")));
        var port = new FakeChatComposerRuntimePort();
        var controller = new ChatComposerController(
            vm,
            port,
            new ChatComposerHostActions(null, null, null, null));

        controller.ClearThinkingLevel();

        Assert.Equal(1, port.ClearThinkingLevelCallCount);
        Assert.Equal("session-1", port.LastClearThinkingLevelThreadId);
        Assert.Equal(0, port.SetThinkingLevelCallCount);
    }

    [Fact]
    public void RequestCommandCatalog_DelegatesToPort()
    {
        var (_, controller, port, _) = MakeController();

        controller.RequestCommandCatalog();

        Assert.Equal(1, port.EnsureCommandCatalogCallCount);
    }

    [Fact]
    public async Task StartVoiceRecording_AppendsTranscriptOnCompletion()
    {
        var voiceGate = new TaskCompletionSource<string?>();
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (_, _) => voiceGate.Task,
            null);
        var (vm, controller, _, _) = MakeController(actions);

        controller.StartVoiceRecording();
        Assert.True(vm.IsRecording);

        voiceGate.SetResult("hello from voice");
        await Task.Delay(20);

        Assert.False(vm.IsRecording);
        Assert.Equal("hello from voice", vm.Draft);
    }

    [Fact]
    public async Task Dispose_CancelsVoiceAndFencesLateCompletionFromMutatingViewModel()
    {
        var voiceGate = new TaskCompletionSource<string?>();
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (ct, _) => voiceGate.Task,
            null);
        var (vm, controller, _, _) = MakeController(actions);
        controller.StartVoiceRecording();

        controller.Dispose();
        Assert.True(controller.IsDisposed);

        // Late completion arrives after dispose; it must not mutate the view model.
        voiceGate.SetResult("late transcript");
        await Task.Delay(20);

        Assert.Equal(string.Empty, vm.Draft);
    }

    [Fact]
    public void StartVoiceRecording_DisposeWinsBeforeRegistration_DoesNotInvokeHostOrMutateViewModel()
    {
        var requestCalls = 0;
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (_, _) =>
            {
                Interlocked.Increment(ref requestCalls);
                return Task.FromResult<string?>("unexpected");
            },
            null);
        var (vm, controller, _, _) = MakeController(actions);
        using var hookReached = new ManualResetEventSlim();
        using var releaseHook = new ManualResetEventSlim();
        Exception? observed = null;
        controller.TestOnlyBeforeVoiceRegistration = () =>
        {
            hookReached.Set();
            Assert.True(releaseHook.Wait(TimeSpan.FromSeconds(5)));
        };

        var startThread = new Thread(() =>
        {
            try { controller.StartVoiceRecording(); }
            catch (Exception ex) { observed = ex; }
        });
        startThread.Start();
        Assert.True(hookReached.Wait(TimeSpan.FromSeconds(5)));

        controller.Dispose();
        releaseHook.Set();

        Assert.True(startThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(observed);
        Assert.Equal(0, requestCalls);
        Assert.False(vm.IsRecording);
        Assert.Equal(string.Empty, vm.Draft);
    }

    [Fact]
    public void StartVoiceRecording_RegistrationWins_InitiatesBeforeDisposeReturnsAndFencesLateCallbacks()
    {
        var dispatcher = new RecordingUiDispatcher
        {
            HasThreadAccess = false,
            RunEnqueuedImmediately = false,
        };
        var requestCalls = 0;
        CancellationToken requestToken = default;
        Action? recordingStarted = null;
        var voiceResult = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var requestEntered = new ManualResetEventSlim();
        using var releaseRequest = new ManualResetEventSlim();
        using var disposeStarted = new ManualResetEventSlim();
        using var cleanupReached = new ManualResetEventSlim();
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (token, started) =>
            {
                Interlocked.Increment(ref requestCalls);
                requestToken = token;
                recordingStarted = started;
                requestEntered.Set();
                Assert.True(releaseRequest.Wait(TimeSpan.FromSeconds(5)));
                return voiceResult.Task;
            },
            null);
        var (vm, controller, _, _) = MakeController(actions, dispatcher);
        dispatcher.FlushPending();
        controller.TestOnlyVoiceOperationCleanedUp = () => cleanupReached.Set();
        Exception? startException = null;
        Exception? disposeException = null;

        var startThread = new Thread(() =>
        {
            try { controller.StartVoiceRecording(); }
            catch (Exception ex) { startException = ex; }
        });
        startThread.Start();
        Assert.True(requestEntered.Wait(TimeSpan.FromSeconds(5)));

        var disposeThread = new Thread(() =>
        {
            disposeStarted.Set();
            try { controller.Dispose(); }
            catch (Exception ex) { disposeException = ex; }
        });
        disposeThread.Start();
        Assert.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(
            SpinWait.SpinUntil(
                () => (disposeThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5)),
            "Dispose did not block on the held voice-registration gate.");
        Assert.True(disposeThread.IsAlive);

        releaseRequest.Set();
        Assert.True(startThread.Join(TimeSpan.FromSeconds(5)));
        Assert.True(disposeThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(startException);
        Assert.Null(disposeException);
        Assert.Equal(1, requestCalls);
        Assert.True(requestToken.IsCancellationRequested);

        var enqueuedAtDispose = dispatcher.EnqueuedCount;
        recordingStarted?.Invoke();
        voiceResult.SetResult("late transcript");
        Assert.True(cleanupReached.Wait(TimeSpan.FromSeconds(5)));

        Assert.Equal(enqueuedAtDispose, dispatcher.EnqueuedCount);
        Assert.Equal(string.Empty, vm.Draft);
    }

    [Fact]
    public void StartVoiceRecording_SynchronousHostException_IsObservedAndCleansUpOnce()
    {
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (_, _) => throw new InvalidOperationException("synchronous failure"),
            null);
        var (vm, controller, _, _) = MakeController(actions);
        var cleanupCalls = 0;
        controller.TestOnlyVoiceOperationCleanedUp = () => cleanupCalls++;

        var exception = Record.Exception(controller.StartVoiceRecording);

        Assert.Null(exception);
        Assert.False(vm.IsRecording);
        Assert.Equal(1, cleanupCalls);
    }

    [Fact]
    public async Task VoiceStartStopDispose_RaceStress_NeverThrowsAndDisposeRemainsIdempotent()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var requestCalls = 0;
            var voiceResult = new TaskCompletionSource<string?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupReached = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var actions = new ChatComposerHostActions(
                null,
                null,
                VoiceCaptureRequest: (_, _) =>
                {
                    Interlocked.Increment(ref requestCalls);
                    return voiceResult.Task;
                },
                null);
            var (_, controller, _, _) = MakeController(actions);
            controller.TestOnlyVoiceOperationCleanedUp = () => cleanupReached.TrySetResult();

            await Task.WhenAll(
                Task.Run(controller.StartVoiceRecording),
                Task.Run(controller.StopVoiceRecording),
                Task.Run(controller.Dispose),
                Task.Run(controller.Dispose));

            voiceResult.TrySetResult("late");
            if (requestCalls != 0)
                await cleanupReached.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var exception = Record.Exception(controller.Dispose);
            Assert.Null(exception);
            Assert.InRange(requestCalls, 0, 1);
        }
    }

    [Fact]
    public async Task SendAsync_AfterDispose_ReturnsFalseWithoutCallingPort()
    {
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("hello");
        controller.Dispose();

        var accepted = await controller.SendAsync();

        Assert.False(accepted);
        Assert.Equal(0, port.SendMessageCallCount);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var (_, controller, _, _) = MakeController();

        controller.Dispose();
        var exception = Record.Exception(controller.Dispose);

        Assert.Null(exception);
    }

    [Fact]
    public async Task Dispose_LifetimeCancellationCallbackCanWaitForReentrantControllerWork()
    {
        var voiceRequestCalls = 0;
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (_, _) =>
            {
                Interlocked.Increment(ref voiceRequestCalls);
                return Task.FromResult<string?>(null);
            },
            null);
        var (_, controller, port, _) = MakeController(actions);
        controller.Stop();
        Assert.NotNull(port.LastStopToken);

        Task? callbackWork = null;
        var callbackInvoked = false;
        var callbackWorkCompleted = false;
        var callbackObservedDisposed = false;
        using var registration = port.LastStopToken!.Value.Register(() =>
        {
            callbackInvoked = true;
            // Probe lock ownership without waiting for a shared thread-pool worker.
            callbackWork = Task.Factory.StartNew(() =>
            {
                controller.TestOnlyProbeOperationGate();
                callbackObservedDisposed = controller.IsDisposed;
                controller.StartVoiceRecording();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            callbackWorkCompleted = callbackWork.Wait(ReentrancyTimeout);
        });

        var disposeTask = Task.Factory.StartNew(
            controller.Dispose,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        var exception = await Record.ExceptionAsync(
            async () => await disposeTask.WaitAsync(ReentrancyHangGuard));
        if (callbackWork is not null)
            await callbackWork.WaitAsync(ReentrancyHangGuard);

        Assert.Null(exception);
        Assert.True(callbackInvoked);
        Assert.True(callbackWorkCompleted);
        Assert.True(callbackObservedDisposed);
        Assert.True(controller.IsDisposed);
        Assert.Equal(0, voiceRequestCalls);
    }

    [Fact]
    public async Task Dispose_VoiceCancellationCallbackCanWaitForReentrantControllerWork()
    {
        static Task RunOnDedicatedThread(Action action) => Task.Factory.StartNew(() =>
        {
            SynchronizationContext.SetSynchronizationContext(null);
            action();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var voiceRequestCalls = 0;
        CancellationToken voiceToken = default;
        // Let ReceiveVoiceAsync finish on the dedicated completion thread. This
        // checks lock ownership, not whether the shared pool schedules within 2 s.
        var voiceResult = new TaskCompletionSource<string?>();
        var cleanupReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = new ChatComposerHostActions(
            null,
            null,
            VoiceCaptureRequest: (token, _) =>
            {
                Interlocked.Increment(ref voiceRequestCalls);
                voiceToken = token;
                return voiceResult.Task;
            },
            null);
        var (vm, controller, _, _) = MakeController(actions);
        controller.TestOnlyVoiceOperationCleanedUp = () => cleanupReached.TrySetResult();
        await RunOnDedicatedThread(controller.StartVoiceRecording);
        Assert.True(voiceToken.CanBeCanceled);

        Task? callbackWork = null;
        var callbackInvoked = false;
        var callbackWorkCompleted = false;
        var callbackWorkObservedCleanup = false;
        using var registration = voiceToken.Register(() =>
        {
            callbackInvoked = true;
            callbackWork = RunOnDedicatedThread(() =>
            {
                voiceResult.TrySetResult("late transcript");
                callbackWorkObservedCleanup = cleanupReached.Task.Wait(ReentrancyTimeout);
            });
            callbackWorkCompleted = callbackWork.Wait(ReentrancyTimeout);
        });

        var disposeTask = RunOnDedicatedThread(controller.Dispose);
        var exception = await Record.ExceptionAsync(
            async () => await disposeTask.WaitAsync(ReentrancyHangGuard));
        if (callbackWork is not null)
            await callbackWork.WaitAsync(ReentrancyHangGuard);
        await cleanupReached.Task.WaitAsync(ReentrancyHangGuard);

        Assert.Null(exception);
        Assert.True(callbackInvoked);
        Assert.True(callbackWorkCompleted);
        Assert.True(callbackWorkObservedCleanup);
        Assert.Equal(1, voiceRequestCalls);
        Assert.Equal(string.Empty, vm.Draft);
    }

    [Fact]
    public async Task SendAsync_DisposedBetweenEntryAndPortInvocation_ReturnsFalseWithoutUnobservedExceptionAndOnlyTheAlreadyAdmittedPortCall()
    {
        // ClawSweeper-found P2 regression proof: controller methods used to read
        // `_lifetimeCts.Token` (the property getter) after their own disposed
        // check, so a concurrent Dispose() landing between that check and the
        // token read could make the getter throw ObjectDisposedException — most
        // visibly here, in the path SendAsync -> SendCoreAsync ->
        // _port.SendMessageAsync(..., token). That throw was unhandled and would
        // fault the Task this method returns; if the caller does not await/observe
        // it (a typical UI fire-and-forget button handler), that is an unobserved
        // task exception. The fix captures one CancellationToken value in the
        // constructor and never calls the source's Token property getter again.
        //
        // This test uses TestOnlyAfterEntryBeforePortInvocation to deterministically
        // land a concurrent Dispose() exactly in the gap the bug occupied — after
        // SendCoreAsync's entry disposed check, before any port call — then proves
        // the resulting Task completes with `false` (not canceled/faulted from the
        // caller's perspective) and no exception is ever thrown, while the send
        // that had already been admitted still reaches the port exactly once (its
        // token now safely reflecting cancellation) rather than being silently
        // dropped or duplicated.
        var (vm, controller, port, _) = MakeController();
        vm.SetDraft("hello");
        var resumeAfterDispose = new TaskCompletionSource();
        controller.TestOnlyAfterEntryBeforePortInvocation = () => resumeAfterDispose.Task;

        var sendTask = controller.SendAsync();

        controller.Dispose();
        resumeAfterDispose.SetResult();

        Exception? observed = null;
        bool accepted = false;
        try
        {
            accepted = await sendTask;
        }
        catch (Exception ex)
        {
            observed = ex;
        }

        Assert.Null(observed);
        Assert.False(accepted);
        Assert.Equal(1, port.SendMessageCallCount);
        Assert.NotNull(port.LastSendMessageToken);
        Assert.True(port.LastSendMessageToken!.Value.IsCancellationRequested);
    }

    [Fact]
    public async Task SendCoreAsync_DirectCall_DisposedBetweenEntryAndPortInvocation_ReturnsFalseWithoutUnobservedException()
    {
        // Sibling proof for the OTHER SendCoreAsync call site (the root's
        // welcome-screen quick-start suggestion calls SendCoreAsync directly,
        // without going through SendAsync's draft/attachment/send-gate wrapping).
        var (_, controller, port, _) = MakeController();
        var resumeAfterDispose = new TaskCompletionSource();
        controller.TestOnlyAfterEntryBeforePortInvocation = () => resumeAfterDispose.Task;

        var task = controller.SendCoreAsync("session-1", "Test Session", "hello", Array.Empty<ChatAttachment>());

        controller.Dispose();
        resumeAfterDispose.SetResult();

        Exception? observed = null;
        bool accepted = false;
        try
        {
            accepted = await task;
        }
        catch (Exception ex)
        {
            observed = ex;
        }

        Assert.Null(observed);
        Assert.False(accepted);
        Assert.Equal(1, port.SendMessageCallCount);
    }

    [Fact]
    public void Stop_DisposedWhileCallInFlight_CtsCancellationReachesTheInFlightFakePortWithoutUnobservedException()
    {
        // Proves the captured _lifetimeToken really is the same live token the
        // fake port received: canceling it via Dispose() must be observable on
        // the exact CancellationToken value already handed to the in-flight call,
        // and completing that already-in-flight call afterward must not throw or
        // fault (no re-read of a disposed CancellationTokenSource.Token anywhere).
        var (vm, controller, port, _) = MakeController();
        port.StopGate = new TaskCompletionSource();

        controller.Stop();

        Assert.Equal(1, port.StopCallCount);
        Assert.NotNull(port.LastStopToken);
        Assert.False(port.LastStopToken!.Value.IsCancellationRequested);

        controller.Dispose();

        Assert.True(port.LastStopToken!.Value.IsCancellationRequested);

        var exception = Record.Exception(() => port.StopGate.SetResult());
        Assert.Null(exception);
    }

    [Fact]
    public void SetModel_DisposedWhileCallInFlight_CtsCancellationReachesTheInFlightFakePortWithoutUnobservedException()
    {
        var (_, controller, port, _) = MakeController();
        port.SetModelGate = new TaskCompletionSource();

        controller.SetModel("gpt-5.6");

        Assert.Equal(1, port.SetModelCallCount);
        Assert.NotNull(port.LastSetModelToken);
        Assert.False(port.LastSetModelToken!.Value.IsCancellationRequested);

        controller.Dispose();

        Assert.True(port.LastSetModelToken!.Value.IsCancellationRequested);

        var exception = Record.Exception(() => port.SetModelGate.SetResult());
        Assert.Null(exception);
    }

    [Fact]
    public void SetModel_DisposedBetweenEntryAndFireAndForgetInvocation_NoUnobservedExceptionAndCancellationReachesThePort()
    {
        // Deterministic sibling proof for the fire-and-forget family (Stop,
        // CancelQueuedMessage, SetModel, ClearModel, SetThinkingLevel,
        // RequestCommandCatalog all share this exact shape): the race window
        // between the method's own disposed check and its FireAndForget-wrapped
        // synchronous port call is only a few CPU instructions wide, so real OS
        // thread scheduling cannot reliably land inside it (confirmed: 200
        // real-thread racing iterations across the other four sibling methods
        // never reproduced a failure). TestOnlyBeforeFireAndForgetSynchronousInvocation
        // lets this test force a concurrent Dispose() into exactly that gap instead.
        var (_, controller, port, _) = MakeController();
        port.SetModelGate = new TaskCompletionSource();
        var hookReached = new ManualResetEventSlim(false);
        var resumeHook = new ManualResetEventSlim(false);
        controller.TestOnlyBeforeFireAndForgetSynchronousInvocation = () =>
        {
            hookReached.Set();
            Assert.True(resumeHook.Wait(TimeSpan.FromSeconds(5)), "Test did not release the blocked hook in time.");
        };

        var callerThread = new Thread(() => controller.SetModel("gpt-5.6"));
        callerThread.Start();

        Assert.True(hookReached.Wait(TimeSpan.FromSeconds(5)), "FireAndForget hook was not reached in time.");

        // Dispose concurrently while SetModel is blocked before its synchronous
        // port call — this is exactly the gap where the pre-fix code would have
        // re-read the (now-disposed) CancellationTokenSource.Token and thrown.
        controller.Dispose();
        resumeHook.Set();

        Assert.True(callerThread.Join(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, port.SetModelCallCount);
        Assert.NotNull(port.LastSetModelToken);
        Assert.True(
            port.LastSetModelToken!.Value.IsCancellationRequested,
            "The already-in-flight call's token should reflect the concurrent disposal's cancellation.");

        var exception = Record.Exception(() => port.SetModelGate.SetResult());
        Assert.Null(exception);
    }

    [Fact]
    public void RemainingFireAndForgetOperations_ConcurrentWithDispose_NeverThrowOrFault()
    {
        // Sibling race coverage for the remaining fire-and-forget operations that
        // also used to re-read _lifetimeCts.Token at their call site:
        // CancelQueuedMessage, ClearModel, SetThinkingLevel, RequestCommandCatalog.
        // Each is raced against a concurrent Dispose() on a real second thread,
        // many times, with a fresh controller per iteration, asserting neither
        // thread ever observes an exception.
        var operations = new Action<ChatComposerController>[]
        {
            c => c.CancelQueuedMessage("queued-1"),
            c => c.ClearModel(),
            c => c.SetThinkingLevel("high"),
            c => c.RequestCommandCatalog(),
        };

        foreach (var operation in operations)
        {
            for (var iteration = 0; iteration < 200; iteration++)
            {
                var (_, controller, _, _) = MakeController();
                Exception? observed = null;

                var callerThread = new Thread(() =>
                {
                    try
                    {
                        operation(controller);
                    }
                    catch (Exception ex)
                    {
                        observed = ex;
                    }
                });
                var disposeThread = new Thread(() =>
                {
                    try
                    {
                        controller.Dispose();
                    }
                    catch (Exception ex)
                    {
                        observed ??= ex;
                    }
                });

                callerThread.Start();
                disposeThread.Start();
                Assert.True(callerThread.Join(TimeSpan.FromSeconds(5)));
                Assert.True(disposeThread.Join(TimeSpan.FromSeconds(5)));

                Assert.Null(observed);
            }
        }
    }
}
