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
    public void DontShowAgain_AnOlderQueuedSettingsNotificationCannotTurnVisitsBackOn()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        var settings = new SettingsManager(temp.Path);
        using var store = new SettingsStore(settings, dispatcher);
        using var session = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null),
            initialSpeakerMuted: false);

        // A background save of an unrelated setting queues its notification, which still has visits on...
        dispatcher.HasThreadAccess = false;
        dispatcher.RunEnqueuedImmediately = false;
        settings.NotifyBuild = false;
        settings.Save();

        // ...then "Dismiss and don't show again" turns visits off on the UI thread, so the newer snapshot lands first.
        dispatcher.HasThreadAccess = true;
        session.DisableLobsterVisits();
        Assert.False(session.ViewModel.LobsterVisitsEnabled);

        dispatcher.FlushPending();

        Assert.False(store.Current.ShowLobsterVisits);
        Assert.False(session.ViewModel.LobsterVisitsEnabled);
    }

    [Fact]
    public void RetainedHostSuspension_HidesTheLobsterVisitorSurfaceUntilTheComposerShows()
    {
        var dispatcher = new RecordingUiDispatcher();
        using var temp = new TempDirectory();
        using var store = new SettingsStore(new SettingsManager(temp.Path), dispatcher);
        using var session = new ChatComposerFactory(dispatcher, store, new SandboxStatusStore()).Create(
            new FakeChatDataProviderForComposerTests(),
            new ChatComposerHostActions(null, null, null, null),
            initialSpeakerMuted: false);
        session.ApplyInputs(MakeInputs("new-session"));
        Assert.True(session.ViewModel.LobsterVisitorSurfaceVisible);

        // Full Settings suspends the retained chat surface without unmounting the composer.
        session.SetHostVisible(false);
        Assert.False(session.ViewModel.LobsterVisitorSurfaceVisible);
        session.ApplyInputs(MakeInputs("new-session"));
        Assert.False(session.ViewModel.LobsterVisitorSurfaceVisible);

        session.SetHostVisible(true);
        Assert.True(session.ViewModel.LobsterVisitorSurfaceVisible);

        session.ApplyInputs(MakeInputs("new-session") with { IsVisible = false });
        Assert.False(session.ViewModel.LobsterVisitorSurfaceVisible);
    }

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
}
