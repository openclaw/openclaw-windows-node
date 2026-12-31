using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OpenClawTray.Chat;

// StackLayout for the transcript. It estimates unbuilt rows from the average height, so building or
// recycling an uneven row moves the list's origin. When ScrollView does not follow that move, ItemsRepeater
// measures again and can flip one edge row until WinUI fails the frame and never draws again on the thread.
// This bounds how often the origin may flip in one pass. Usage: itemsView.Layout = new ChatTranscriptLayout
// { Spacing = 4 }, then ScrollSettled when the scroll view is idle. Remove with microsoft-ui-xaml#12490.
internal sealed partial class ChatTranscriptLayout : StackLayout
{
    // Matches the proposed upstream fix (microsoft-ui-xaml#13348). WinUI allows 250 iterations in a pass.
    private const int MaximumOriginReversals = 12;
    // The origin alternates, so the one the pass began with usually returns within a change or two.
    // If it does not, hold anyway: rows may shift once, but the app keeps drawing.
    private const int MaximumReversalsToRestoreRows = MaximumOriginReversals + 6;
    private const double OriginTolerance = 1;

    // The origin rows are arranged from. While held, it differs from the reported LayoutOrigin.
    private double _rowOrigin;
    private double _passRowOrigin;
    private double _lastOriginMove;
    private int _originReversals;
    private bool _inPass;
    private bool _originHeld;

    // Measures once if the last pass held its origin, now that ScrollView keeps the visible row in place.
    public void ScrollSettled()
    {
        if (_originHeld)
            InvalidateMeasure();
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        BeginPass();
        var reported = context.LayoutOrigin;
        var size = base.MeasureOverride(context, availableSize);

        _rowOrigin = context.LayoutOrigin.Y;
        var move = _rowOrigin - reported.Y;
        if (move * _lastOriginMove < 0)
            _originReversals++;
        if (move != 0)
            _lastOriginMove = move;

        // Without a reported move, ItemsRepeater does not measure again to follow one. Stop where the
        // rows are back at the origin this pass began with, so nothing on screen moves.
        _originHeld = _originReversals > MaximumReversalsToRestoreRows
            || _originReversals > MaximumOriginReversals
                && Math.Abs(_rowOrigin - _passRowOrigin) <= OriginTolerance;
        if (_originHeld)
            context.LayoutOrigin = reported;
        return size;
    }

    // Layout is synchronous, so the dispatched end always runs after it. One dispatcher turn is one pass.
    private void BeginPass()
    {
        if (_inPass)
            return;
        _passRowOrigin = _rowOrigin;
        _originReversals = 0;
        _lastOriginMove = 0;
        _inPass = DispatcherQueue.GetForCurrentThread().TryEnqueue(
            DispatcherQueuePriority.High, () => _inPass = false);
    }
}
