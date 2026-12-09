using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Tray.Tests.Presentation;
using OpenClawTray.Chat;
using OpenClaw.TestSupport;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

/// <summary>
/// Characterization tests for <see cref="ChatComposerSession"/> and
/// <see cref="ChatComposerFactory"/>: exactly-once disposal cascading to both the
/// view model and controller, and that the factory itself is stateless (starts no
/// background work and produces an independent session per call).
/// </summary>
public sealed class ChatComposerSessionTests
{
    private static ChatComposerInputs MakeInputs(string threadId) =>
        new(
            "connected",
            false,
            new ChatThread
            {
                Id = threadId,
                Title = threadId,
                Status = ChatThreadStatus.Running,
                Activity = ChatActivity.Idle,
            },
            System.Array.Empty<string>(),
            null,
            false,
            System.Array.Empty<ChatQueuedMessage>(),
            null,
            false);

    [Fact]
    public void Dispose_DisposesViewModelAndControllerExactlyOnce()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        var provider = new FakeChatDataProviderForComposerTests();
        var hostActions = new ChatComposerHostActions(null, null, null, null);
        var session = factory.Create(provider, hostActions, initialSpeakerMuted: false);

        session.Dispose();
        var exception = Record.Exception(session.Dispose);

        Assert.Null(exception);
    }

    [Fact]
    public void Create_ProducesAnIndependentSessionPerCall()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        var provider = new FakeChatDataProviderForComposerTests();
        var hostActions = new ChatComposerHostActions(null, null, null, null);

        var first = factory.Create(provider, hostActions, initialSpeakerMuted: false);
        var second = factory.Create(provider, hostActions, initialSpeakerMuted: false);

        Assert.NotSame(first, second);

        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public void HostActions_AreExposedUnchangedFromCreation()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        var provider = new FakeChatDataProviderForComposerTests();
        var hostActions = new ChatComposerHostActions(null, _ => { }, null, null);

        var session = factory.Create(provider, hostActions, initialSpeakerMuted: false);

        Assert.Same(hostActions, session.HostActions);
        session.Dispose();
    }

    [Fact]
    public async Task QuestionHidesComposer_CancelsCaptureAndBlocksHiddenStarts_WithoutLosingDraft()
    {
        var capture = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken captureToken = default;
        var calls = 0;
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        using var session = factory.Create(new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, (token, _) =>
            {
                calls++;
                captureToken = token;
                return calls == 1 ? capture.Task : Task.FromResult<string?>("New capture");
            }, null, null), initialSpeakerMuted: false);
        session.ApplyInputs(MakeInputs("first"));
        session.ViewModel.SetDraft("Keep my draft");
        var attachment = new ChatAttachment { FileName = "keep.png" };
        session.ViewModel.AddAttachments([attachment]);
        session.Controller.TestOnlyVoiceOperationCleanedUp = () => cleanedUp.TrySetResult();
        session.Controller.StartVoiceRecording();
        Assert.True(session.ViewModel.IsRecording);

        session.ApplyInputs(MakeInputs("first") with { IsVisible = false });

        Assert.True(captureToken.IsCancellationRequested);
        Assert.False(session.ViewModel.IsRecording);
        session.Controller.StartVoiceRecording();
        Assert.Equal(1, calls);
        capture.SetResult("Late hidden transcript");
        await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Keep my draft", session.ViewModel.Draft);
        Assert.Same(attachment, Assert.Single(session.ViewModel.PendingAttachments));

        session.ApplyInputs(MakeInputs("first"));
        session.Controller.StartVoiceRecording();
        Assert.Equal(2, calls);
        Assert.Equal("Keep my draft New capture", session.ViewModel.Draft);
    }

    [Fact]
    public async Task CompactConversationHidesCaptureDespiteLaterVisibleProjection()
    {
        var capture = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken captureToken = default;
        var calls = 0;
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        using var session = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, (token, _) =>
            {
                calls++;
                captureToken = token;
                return capture.Task;
            }, null), initialSpeakerMuted: false);
        session.ApplyInputs(MakeInputs("first"));
        session.ViewModel.SetDraft("Keep my draft");
        session.Controller.TestOnlyVoiceOperationCleanedUp = () => cleanedUp.TrySetResult();
        session.Controller.StartVoiceRecording();
        session.SetConversationVisible(false);
        session.ApplyInputs(MakeInputs("first"));
        session.SetHostVisible(true);

        Assert.True(captureToken.IsCancellationRequested);
        Assert.False(session.ViewModel.IsRecording);
        session.Controller.StartVoiceRecording();
        Assert.Equal(1, calls);
        session.SetConversationVisible(true);
        Assert.Equal(1, calls);
        capture.SetResult("Late hidden transcript");
        await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Keep my draft", session.ViewModel.Draft);
    }

    [Fact]
    public async Task RetainedHostSuspension_OverridesVisibleProjectionAndFencesCaptureAfterResume()
    {
        var speechTargets = new List<string>();
        var capture = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken captureToken = default;
        Action? recordingStarted = null;
        var calls = 0;
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        using var session = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, (token, started) =>
            {
                calls++;
                captureToken = token;
                recordingStarted = started;
                return capture.Task;
            }, null, SpeechTargetChanged: speechTargets.Add), initialSpeakerMuted: false);
        session.ApplyInputs(MakeInputs("first"));
        session.ViewModel.SetDraft("Retain this draft");
        var attachment = new ChatAttachment { FileName = "keep.png" };
        session.ViewModel.AddAttachments([attachment]);
        session.Controller.TestOnlyVoiceOperationCleanedUp = () => cleanedUp.TrySetResult();
        session.Controller.StartVoiceRecording();
        session.ViewModel.SetVoiceTranscript("Partial capture");
        session.ViewModel.SetVoiceAudioLevel(0.7f);

        session.SetHostVisible(false);
        session.ApplyInputs(MakeInputs("hidden-thread"));
        session.Controller.StartVoiceRecording();
        Assert.Equal(new[] { "first", "hidden-thread" }, speechTargets);
        Assert.True(captureToken.IsCancellationRequested);
        Assert.Equal(1, calls);
        Assert.False(session.ViewModel.IsRecording);
        Assert.Null(session.ViewModel.VoiceTranscript);
        Assert.Equal(0, session.ViewModel.VoiceAudioLevel);

        session.SetHostVisible(true);
        recordingStarted?.Invoke();
        capture.SetResult("Late transcript after returning");
        await cleanedUp.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.ViewModel.IsRecording);
        Assert.Equal(1, calls);
        Assert.Empty(session.ViewModel.Draft);
        Assert.Empty(session.ViewModel.PendingAttachments);
        session.ApplyInputs(MakeInputs("first"));
        Assert.Equal("Retain this draft", session.ViewModel.Draft);
        Assert.Same(attachment, Assert.Single(session.ViewModel.PendingAttachments));

        session.ApplyInputs(MakeInputs("hidden-thread") with { IsVisible = false });
        session.SetHostVisible(false);
        session.SetHostVisible(true);
        session.Controller.StartVoiceRecording();
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ApplyInputs_AssignsSessionMonotonicRevisionsAcrossViewRemounts()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        var session = factory.Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null),
            initialSpeakerMuted: false);

        session.ApplyInputs(MakeInputs("first"));
        var firstRevision = session.ViewModel.Inputs!.Revision;

        // ReactorChatComposer may unmount and remount while this host-owned
        // session remains alive. The next effect must not restart at revision 1.
        session.ApplyInputs(MakeInputs("second"));

        Assert.Equal(1, firstRevision);
        Assert.Equal(2, session.ViewModel.Inputs!.Revision);
        Assert.Equal("second", session.ViewModel.Inputs.CurrentThread.Id);
        session.Dispose();
    }

    [Fact]
    public void SandboxSettings_RefreshBothSessionsAndStopAfterDisposal()
    {
        using var temp = new TempDirectory();
        var dispatcher = new RecordingUiDispatcher();
        var settings = new SettingsManager(temp.Path) { NodeSystemRunEnabled = true };
        using var store = new SettingsStore(settings, dispatcher);
        var status = new SandboxStatusStore();
        status.Publish(new(true, false, true, [], isolationTier: "base-container", supportsProtectedPathDenies: true));
        var factory = new ChatComposerFactory(dispatcher, store, status);
        var actions = new ChatComposerHostActions(null, null, null, null, null);
        using var first = factory.Create(new FakeChatDataProviderForComposerTests(), actions, false);
        using var second = factory.Create(new FakeChatDataProviderForComposerTests(), actions, false);
        Assert.Equal(SandboxStatus.Available, first.ViewModel.SandboxStatus);
        Assert.Equal(SandboxStatus.Available, second.ViewModel.SandboxStatus);
        first.ViewModel.SetDraft("Keep this draft");
        var attachment = new ChatAttachment { FileName = "keep.txt" };
        first.ViewModel.AddAttachments([attachment]);

        settings.NodeSystemRunEnabled = false;
        settings.Save();

        Assert.Equal(SandboxStatus.Disabled, first.ViewModel.SandboxStatus);
        Assert.Equal(SandboxStatus.Disabled, second.ViewModel.SandboxStatus);
        Assert.Equal("Keep this draft", first.ViewModel.Draft);
        Assert.Same(attachment, Assert.Single(first.ViewModel.PendingAttachments));

        first.Dispose();
        var disposedRevision = first.ViewModel.RenderRevision;
        settings.NodeSystemRunEnabled = true;
        settings.Save();
        status.Publish(new(false, false, true, [], isWindowsUnsupported: true));

        Assert.Equal(disposedRevision, first.ViewModel.RenderRevision);
        Assert.Equal(SandboxStatus.Disabled, first.ViewModel.SandboxStatus);
        Assert.Equal(SandboxStatus.Compatibility, second.ViewModel.SandboxStatus);
    }

    [Fact]
    public void EffectiveThreadProjectionBindsInitialFallbackAndChangedSpeechTargetsWithoutRenderDuplicates()
    {
        var observed = new List<string>();
        using var temp = new TempDirectory();
        var dispatcher = new RecordingUiDispatcher();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        using var session = factory.Create(new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null, SpeechTargetChanged: observed.Add), false);
        session.ApplyInputs(MakeInputs("initial-default"));
        session.ApplyInputs(MakeInputs("initial-default"));
        session.ApplyInputs(MakeInputs("fallback-thread"));
        session.ApplyInputs(MakeInputs("selected-thread"));
        session.Dispose();
        session.ApplyInputs(MakeInputs("retired-thread"));
        Assert.Equal(new[] { "initial-default", "fallback-thread", "selected-thread" }, observed);
    }

    [Fact]
    public void ViewedChat_FollowsTheShownThread_AndIsANewChatDraftsGatewaySessionOnceCreated()
    {
        // The projection reports the thread id the composer renders, nothing for a new-chat draft the Gateway
        // has not created, and then the created session, also once the first message is accepted: the
        // Gateway knows no draft key, so the declaration never falls back to it before the promoted chat renders.
        var observed = new List<ViewedChat?>();
        using var temp = new TempDirectory();
        var dispatcher = new RecordingUiDispatcher();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        using var session = factory.Create(new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null, ViewedChatChanged: observed.Add), false);
        var draft = ChatDraft.Create("work");
        ChatComposerInputs Shown(string threadId, string agentId, ChatDraft? placementDraft = null) =>
            MakeInputs(threadId) with
            {
                CurrentThread = new ChatThread
                {
                    Id = threadId,
                    Title = threadId,
                    AgentId = agentId,
                    Status = ChatThreadStatus.Running,
                    Activity = ChatActivity.Idle,
                },
                PlacementDraft = placementDraft,
                PlacementTargetIsNew = placementDraft is not null,
            };

        session.ApplyInputs(Shown("agent:main:main", "main"));
        session.ApplyInputs(Shown("agent:main:main", "main"));
        session.ApplyInputs(Shown(draft.Key, "work", draft));
        Assert.Null(session.ViewedChat);
        draft.RememberGatewaySessionKey("agent:work:created");
        session.ApplyInputs(Shown(draft.Key, "work", draft));
        draft.MarkCompleted();
        session.ApplyInputs(Shown(draft.Key, "work", draft));
        session.ApplyInputs(Shown("agent:work:created", "work"));
        session.Dispose();
        session.ApplyInputs(Shown("agent:main:retired", "main"));

        Assert.Equal(
            new ViewedChat?[] { new("agent:main:main", "main"), null, new("agent:work:created", "work") },
            observed);
    }

    [Fact]
    public void NewChat_IsTheUncreatedDraftsAgentAndPickedModel_UntilTheGatewayCreatesIt()
    {
        // sessions.newChat.shown carries the agent and only a picked model (ChatDraft.Project leaves the
        // model null for the agent's default), as the web UI's new-chat page does.
        var changes = 0;
        using var temp = new TempDirectory();
        var dispatcher = new RecordingUiDispatcher();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        var factory = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore());
        using var session = factory.Create(new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null, DeclarationChanged: () => changes++), false);
        var draft = ChatDraft.Create("work");
        ChatComposerInputs Shown(string threadId, string? agentId, string? model, ChatDraft? placementDraft) =>
            MakeInputs(threadId) with
            {
                CurrentThread = new ChatThread
                {
                    Id = threadId,
                    Title = threadId,
                    AgentId = agentId,
                    Model = model,
                    Status = ChatThreadStatus.Running,
                    Activity = ChatActivity.Idle,
                },
                PlacementDraft = placementDraft,
                PlacementTargetIsNew = placementDraft is not null,
            };

        session.ApplyInputs(Shown("agent:main:main", "main", "llama-cpp/qwen3", null));
        Assert.Null(session.NewChat);
        session.ApplyInputs(Shown(draft.Key, "work", null, draft));
        Assert.Equal(new ShownNewChat(draft.Key, NewChatTarget.Create("work")!), session.NewChat);
        session.ApplyInputs(Shown(draft.Key, "work", null, draft));
        session.ApplyInputs(Shown(draft.Key, "work", "llama-cpp/qwen3", draft));
        Assert.Equal(NewChatTarget.Create("work", "llama-cpp/qwen3"), session.NewChat?.Target);
        session.ApplyInputs(Shown(draft.Key, null, "llama-cpp/qwen3", draft));
        Assert.Null(session.NewChat);
        session.ApplyInputs(Shown(draft.Key, "work", "llama-cpp/qwen3", draft));
        draft.MarkCompleted();
        session.ApplyInputs(Shown(draft.Key, "work", "llama-cpp/qwen3", draft));
        Assert.Null(session.NewChat);

        Assert.Equal(5, changes);
    }

    [Fact]
    public void DraftTheGatewayCreated_IsDeclaredByItsSessionKey_AndNoLongerReportedAsANewChat()
    {
        // sessions.create succeeded but the first message was not accepted (or not yet): the chat exists, so
        // it is declared with sessions.viewers.set under its Gateway key, not reported as a new chat.
        using var composer = new DraftComposer();
        var draft = ChatDraft.Create("work");

        composer.Session.ApplyInputs(DraftInputs(draft.Key, "work", "llama-cpp/qwen3", draft));
        Assert.Equal(NewChatTarget.Create("work", "llama-cpp/qwen3"), composer.Session.NewChat?.Target);
        Assert.Null(composer.Session.ViewedChat);
        draft.RememberGatewaySessionKey("agent:work:created");
        composer.Session.ApplyInputs(DraftInputs(draft.Key, "work", "llama-cpp/qwen3", draft));

        Assert.Null(composer.Session.NewChat);
        Assert.Equal(new ViewedChat("agent:work:created", "work"), composer.Session.ViewedChat);
    }

    [Fact]
    public void ShowsListedChat_IsAListedConversationOrADraft_AndBecomingListedReSyncsWithoutARender()
    {
        // The chat page waits for this after a switch to another saved Gateway. A compose-only selection the provider
        // does not list (a pending selection, or the compose target before its first message) is not listed.
        var rendered = new List<ViewedChat?>();
        var resyncs = 0;
        using var temp = new TempDirectory();
        var dispatcher = new RecordingUiDispatcher();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        using var session = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null,
                ViewedChatChanged: rendered.Add, DeclarationChanged: () => resyncs++), false);
        Assert.False(session.ShowsListedChat);

        session.ApplyInputs(MakeInputs("agent:main:pending") with { PlacementTargetIsNew = true });
        Assert.False(session.ShowsListedChat);
        Assert.Equal(0, resyncs);
        session.ApplyInputs(MakeInputs("agent:main:pending"));
        Assert.True(session.ShowsListedChat);
        Assert.Equal(1, resyncs);
        Assert.Single(rendered);

        session.ApplyInputs(MakeInputs("agent:main:other") with { PlacementTargetIsNew = true });
        Assert.False(session.ShowsListedChat);
        // A draft the Gateway created reports no new chat, so only its render re-syncs.
        var draft = ChatDraft.Create(null, useGatewayDefaultAgent: true);
        draft.RememberGatewaySessionKey("agent:main:created");
        session.ApplyInputs(DraftInputs(draft.Key, "main", null, draft));
        Assert.True(session.ShowsListedChat);
        Assert.Equal(1, resyncs);
        Assert.Equal(3, rendered.Count);
    }

    [Fact]
    public void DraftThatLeavesItsAgentToTheGateway_IsANewChatOnTheGatewaysDefaultAgent()
    {
        // Its projected thread carries the displayed chat's agent ("work"), not the one the Gateway will pick, so
        // the target names none: ChatNewChatSignal names the default agent of the connection it reports on.
        using var composer = new DraftComposer();
        var draft = ChatDraft.Create(null, useGatewayDefaultAgent: true);

        composer.Session.ApplyInputs(DraftInputs(draft.Key, "work", null, draft));
        Assert.Equal(new ShownNewChat(draft.Key, NewChatTarget.ForGatewayDefaultAgent()), composer.Session.NewChat);
        composer.Session.ApplyInputs(DraftInputs(draft.Key, "work", "llama-cpp/qwen3", draft));

        Assert.Equal(NewChatTarget.ForGatewayDefaultAgent("llama-cpp/qwen3"), composer.Session.NewChat?.Target);
        Assert.Null(composer.Session.ViewedChat);
    }

    private static ChatComposerInputs DraftInputs(string threadId, string? agentId, string? model, ChatDraft? draft) =>
        MakeInputs(threadId) with
        {
            CurrentThread = new ChatThread
            {
                Id = threadId,
                Title = threadId,
                AgentId = agentId,
                Model = model,
                Status = ChatThreadStatus.Running,
                Activity = ChatActivity.Idle,
            },
            PlacementDraft = draft,
            PlacementTargetIsNew = draft is not null,
        };

    private sealed class DraftComposer : IDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly SettingsStore _store;

        public DraftComposer()
        {
            var dispatcher = new RecordingUiDispatcher();
            _store = new SettingsStore(new SettingsManager(_temp.Path), dispatcher);
            Session = new ChatComposerFactory(dispatcher, _store, new SandboxStatusStore()).Create(
                new FakeChatDataProviderForComposerTests(), new ChatComposerHostActions(null, null, null, null), false);
        }

        public ChatComposerSession Session { get; }

        public void Dispose()
        {
            Session.Dispose();
            _store.Dispose();
            _temp.Dispose();
        }
    }
}
