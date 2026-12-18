// <summary>
// App-owned dependencies transferred to the presentation composition root. The App, not the DI
// container, retains ownership of these singleton instances and disposes them during shutdown.
// Usage:
//   var context = new AppServiceContext(dispatcher, commands, settings, approvals, permissions, sessionEnding);
//   services.AddOpenClawTrayCore(context);
// </summary>

using OpenClaw.Shared;
using OpenClaw.Shared.ExecApprovals;
using OpenClaw.Connection.LocalAi;
using OpenClawTray.Services;

namespace OpenClawTray.Presentation;

/// <summary>
/// Carries the already-constructed, App-owned singletons that the composition root
/// registers as pre-built instances. Registering them as instances (rather than
/// letting the container construct them) means the DI container never disposes them,
/// so App keeps sole ownership of their lifetime and there is no double-dispose.
/// </summary>
internal sealed class AppServiceContext
{
    public AppServiceContext(
        IUiDispatcher dispatcher,
        IAppCommands appCommands,
        SettingsManager settings,
        IExecApprovalsPresentationStore execApprovalsStore,
        IPermissionsPageRuntimeHost permissionsRuntimeHost,
        ISessionEndingSignal sessionEnding,
        ILocalAiRuntime? localAiRuntime = null,
        ILocalAiModelSwitcher? localAiModelSwitcher = null,
        IDefaultModelGatewayService? defaultModelGateway = null,
        IModelProviderGatewayService? modelProviderGateway = null)
    {
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        AppCommands = appCommands ?? throw new ArgumentNullException(nameof(appCommands));
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        ExecApprovalsStore = execApprovalsStore ?? throw new ArgumentNullException(nameof(execApprovalsStore));
        PermissionsRuntimeHost = permissionsRuntimeHost ?? throw new ArgumentNullException(nameof(permissionsRuntimeHost));
        SessionEnding = sessionEnding ?? throw new ArgumentNullException(nameof(sessionEnding));
        LocalAiRuntime = localAiRuntime;
        LocalAiModelSwitcher = localAiModelSwitcher;
        DefaultModelGateway = defaultModelGateway;
        ModelProviderGateway = modelProviderGateway;
    }

    public IUiDispatcher Dispatcher { get; }
    public IAppCommands AppCommands { get; }
    public SettingsManager Settings { get; }
    public IExecApprovalsPresentationStore ExecApprovalsStore { get; }
    public IPermissionsPageRuntimeHost PermissionsRuntimeHost { get; }
    public ISessionEndingSignal SessionEnding { get; }
    public ILocalAiRuntime? LocalAiRuntime { get; }
    public ILocalAiModelSwitcher? LocalAiModelSwitcher { get; }
    public IDefaultModelGatewayService? DefaultModelGateway { get; }
    public IModelProviderGatewayService? ModelProviderGateway { get; }
}
