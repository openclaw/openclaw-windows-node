using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace OpenClawTray.Chat;

/// <summary>
/// The transcript's StackLayout, with a bound on how often it may move its estimated origin
/// within one layout pass. Usage: <c>itemsView.Layout = new ChatTranscriptLayout { Spacing = 4 }</c>,
/// then <see cref="ScrollSettled"/> whenever the list's scroll view becomes idle.
/// </summary>
/// <remarks>
/// StackLayout estimates unrealized rows from the average height, so realizing or recycling a row
/// of another height moves the list's origin. ScrollView does not follow that move while a scroll
/// animates, so ItemsRepeater measures again and can flip the same edge row in and out until WinUI
/// fails the frame with a layout cycle. WinUI never draws again on that thread afterwards.
/// Remove when the supported runtime includes the fix for microsoft-ui-xaml#12490.
/// </remarks>
internal sealed partial class ChatTranscriptLayout : StackLayout
{
    // Matches the proposed upstream fix (microsoft-ui-xaml#13348): long lists can need about ten
    // changes before their origin settles, and WinUI allows 250 layout iterations in a pass.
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

    /// <summary>
    /// Measures once if the last pass held its origin. ScrollView keeps the visible row in place
    /// again once idle, so the reported and arranged origins can meet without moving it.
    /// </summary>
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

    // Layout is synchronous, so the dispatched end always runs after it. Passes that share one dispatcher
    // turn share one budget.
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
