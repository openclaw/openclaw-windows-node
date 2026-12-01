// Filters TabView selection events caused by programmatic reconciliation.
// Usage: gate.DuringReconciliation(RemoveStaleTabs); gate.ForwardUserSelection(id, SelectTab);
using System;

namespace OpenClawTray.Chat;

/// <summary>Prevents programmatic TabView changes from being forwarded as user selections.</summary>
internal sealed class ChatBrowserTabSelectionGate
{
    private int _reconciliationDepth;

    /// <summary>Runs a TabView update while suppressing selection callbacks it raises.</summary>
    internal void DuringReconciliation(Action update)
    {
        ArgumentNullException.ThrowIfNull(update);
        _reconciliationDepth++;
        try
        {
            update();
        }
        finally
        {
            _reconciliationDepth--;
        }
    }

    /// <summary>Forwards a selection only when it was not raised during reconciliation.</summary>
    internal bool ForwardUserSelection(string tabId, Action<string> forward)
    {
        ArgumentNullException.ThrowIfNull(forward);
        if (_reconciliationDepth > 0)
            return false;

        forward(tabId);
        return true;
    }
}
