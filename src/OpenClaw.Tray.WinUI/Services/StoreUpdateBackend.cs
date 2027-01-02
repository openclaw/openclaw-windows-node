// Adapts the Windows Store APIs to the manual update workflow.
// Usage: check, prepare settings, revalidate owner/deadline, then request installation.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using global::Windows.Services.Store;

namespace OpenClawTray.Services;

/// <summary>Retains a window-owned Store context and its exact update collection.</summary>
internal sealed class StoreUpdateBackend : IStoreUpdateBackend
{
    private readonly StoreContext _context;
    private readonly Action _saveSettings;
    private readonly Func<bool> _isOwnerAvailable;
    private IReadOnlyList<StorePackageUpdate>? _updates;

    public StoreUpdateBackend(IntPtr ownerWindow, Action saveSettings, Func<bool> isOwnerAvailable)
    {
        if (ownerWindow == IntPtr.Zero)
            throw new InvalidOperationException("Store updates require a visible owner window.");
        _saveSettings = saveSettings;
        _isOwnerAvailable = isOwnerAvailable;
        _context = StoreContext.GetDefault();
        WinRT.Interop.InitializeWithWindow.Initialize(_context, ownerWindow);
    }

    public bool IsOwnerAvailable => _isOwnerAvailable();

    /// <summary>Saves settings before the workflow's final deadline and owner checks.</summary>
    public void PrepareInstall() => _saveSettings();

    /// <summary>Queries updates for this app identity, including its optional packages.</summary>
    public async Task<bool> CheckAsync()
    {
        _updates = await _context.GetAppAndOptionalStorePackageUpdatesAsync();
        return _updates.Count > 0;
    }

    /// <summary>Requests Windows-owned consent, download and installation on the UI thread.</summary>
    public async Task<StoreUpdateState> InstallAsync()
    {
        if (_updates is not { Count: > 0 })
            throw new InvalidOperationException("A successful Store check must precede installation.");
        var result = await _context.RequestDownloadAndInstallStorePackageUpdatesAsync(_updates);
        Logger.Info($"Store update result: {result.OverallState}");
        return result.OverallState switch
        {
            StorePackageUpdateState.Completed => StoreUpdateState.Completed,
            StorePackageUpdateState.Canceled => StoreUpdateState.Canceled,
            StorePackageUpdateState.ErrorLowBattery or StorePackageUpdateState.ErrorWiFiRecommended
                or StorePackageUpdateState.ErrorWiFiRequired or StorePackageUpdateState.OtherError
                => StoreUpdateState.Failed,
            _ => StoreUpdateState.Unknown
        };
    }
}
