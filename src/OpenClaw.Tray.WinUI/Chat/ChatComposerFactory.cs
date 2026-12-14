using OpenClaw.Chat;
using OpenClawTray.Presentation;
using System;

namespace OpenClawTray.Chat;

/// <summary>
/// Production <see cref="IChatComposerFactory"/>. Borrows shared presentation
/// services; each session owns its settings subscription.
/// </summary>
internal sealed class ChatComposerFactory(
    IUiDispatcher dispatcher, ISettingsStore settingsStore, SandboxStatusStore sandboxStatus,
    SandboxFolderAccessService? folders = null) : IChatComposerFactory
{
    private readonly IUiDispatcher _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    private readonly ISettingsStore _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
    private readonly SandboxStatusStore _sandboxStatus = sandboxStatus ?? throw new ArgumentNullException(nameof(sandboxStatus));
    private readonly ChatFolderRailState _folderRail = new();

    public ChatComposerSession Create(
        IChatDataProvider provider,
        ChatComposerHostActions hostActions,
        bool initialSpeakerMuted)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(hostActions);

        var port = new ChatComposerRuntimePort(provider);
        var viewModel = new ChatComposerViewModel(_dispatcher, initialSpeakerMuted);
        var placement = provider.PlacementGateway is { } gateway
            ? new ChatPlacementController(gateway, _dispatcher) : null;
        var controller = new ChatComposerController(viewModel, port, hostActions, placement);
        return new ChatComposerSession(viewModel, controller, hostActions, _settingsStore, _sandboxStatus, placement, folders, _dispatcher, _folderRail);
    }
}
