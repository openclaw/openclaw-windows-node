// Intent and placement of the chat header's Details card, after the web chat inspector
// (openclaw/openclaw ui/src/pages/chat/components/chat-details.tsx and chat-details-geometry.ts @ 66e3d4d0).
// Window chrome attaches its title-bar toggle and forwards gestures; the chat root reports facts after rendering:
//   details.SetTriggerAttached(chatShown);
//   details.SetTitleRowHeight(titleRowHeight);  // forwarded by ChatConversationPanelState
//   details.Sync(presentationKey, measuredWidth, hasEnvironment, snapshot?.HasContent == true);
//   details.Toggle(keyboard: false);   // toggle click
//   details.DismissOutside();          // pointer press outside the card and its toggle
//   .Margin(0, details.TopFor(conversationTop), 0, CardGap)  // card placement
// A wide conversation docks the card beside the transcript until the user toggles it off. A narrow one
// floats it above the conversation only after an explicit open; Escape or a press outside closes it.
namespace OpenClawTray.Chat;

/// <summary>UI-thread-owned state of the Details card for one mounted conversation.</summary>
internal sealed class ChatSessionDetailsState
{
    internal const double CardWidth = 300;
    internal const double InlineInset = 13;
    /// <summary>Space above and below the card, and the least space left of a narrowed one.</summary>
    internal const double CardGap = 8;
    /// <summary>Trailing conversation width a docked card reserves.</summary>
    internal const double DockedSpace = CardWidth + InlineInset;
    /// <summary>The web's 768px reading column and its two 30px gutters, beside the docked card.</summary>
    internal const double DockMinimumWidth = 768 + 2 * 30 + DockedSpace;
    internal const int MotionMilliseconds = 280;

    private enum Intent { Auto, Open, Closed }

    private readonly record struct View(
        bool Opened, bool Docked, bool ShouldRead, bool ShowsTrigger, bool Animate, bool Closing);

    private Intent _intent;
    private string? _presentation;
    private bool _attached;
    private bool _conversationVisible = true;
    private bool _wide;
    private bool _known;
    private bool _hasContent;
    private bool _closing;
    private double _titleRowHeight;
    // Only the first opening of this mount slides in; later automatic openings appear in place.
    private bool _entrancePending = true;

    internal event Action? Changed;

    /// <summary>The window shows the toggle and the side panel does not cover the conversation.</summary>
    internal bool Presented => _attached && _conversationVisible;
    /// <summary>Known environment facts or loaded section content.</summary>
    internal bool Available => _known || _hasContent;
    internal bool Opened => Available && Presented && WantsPanel;
    /// <summary>Remains rendered until the close motion has finished.</summary>
    internal bool Rendered => Opened || _closing;
    internal bool Closing => _closing;
    /// <summary>Opened beside a conversation wide enough to keep its reading column; otherwise it floats.</summary>
    internal bool Docked => Rendered && _wide;
    /// <summary>
    /// The conversation gives up <see cref="DockedSpace"/> for a docked card. Unlike <see cref="Docked"/> it ends
    /// when the close begins, so the chat slides back while the card slides out.
    /// </summary>
    internal bool Reserving => Opened && _wide;
    /// <summary>Reads run while the card is wanted, and until known facts establish the toggle.</summary>
    internal bool ShouldRead => Presented && (WantsPanel || !_known);
    internal bool ShowsTrigger => Presented && Available;
    /// <summary>
    /// The current opening slides in, and the chat slides aside with it. Keyboard toggles and automatic re-openings
    /// appear at once, and a resize that docks or floats an open card ends it.
    /// </summary>
    internal bool Animate { get; private set; }

    /// <summary>The card's width inside a conversation of <paramref name="conversationWidth"/> pixels.</summary>
    internal static double WidthFor(double conversationWidth) =>
        Math.Clamp(conversationWidth - InlineInset - CardGap, 0, CardWidth);

    /// <summary>
    /// The card's top margin in a conversation <paramref name="conversationTop"/> pixels below the window top.
    /// Like the web card below its pane header, it sits one gap below the title row holding its toggle.
    /// </summary>
    internal double TopFor(double conversationTop) =>
        Math.Max(CardGap, _titleRowHeight + CardGap - conversationTop);

    /// <summary>The window's title row, which can extend over the conversation; 0 when the host has none.</summary>
    internal void SetTitleRowHeight(double height)
    {
        if (!double.IsFinite(height) || Math.Abs(height - _titleRowHeight) < 0.5) return;
        _titleRowHeight = height;
        Changed?.Invoke();
    }

    private bool WantsPanel => _intent == Intent.Open || _intent == Intent.Auto && _wide;
    private bool Waiting => Presented && WantsPanel && !Available;

    /// <summary>The window shows or withdraws the toggle. Withdrawal forgets an explicit open but keeps a dismissal.</summary>
    internal void SetTriggerAttached(bool attached)
    {
        if (_attached == attached) return;
        var before = Capture();
        _attached = attached;
        if (!attached && _intent == Intent.Open) _intent = Intent.Auto;
        if (!attached) _closing = false;
        Publish(before, _entrancePending);
    }

    /// <summary>The side panel covers or uncovers the conversation. Intent is kept for its return.</summary>
    internal void SetConversationVisible(bool visible)
    {
        if (_conversationVisible == visible) return;
        var before = Capture();
        _conversationVisible = visible;
        if (!visible) _closing = false;
        Publish(before, _entrancePending);
    }

    /// <summary>
    /// Reports the conversation's presentation identity, measured width and content facts. A new
    /// presentation restarts automatic placement; a null width keeps the last measurement.
    /// </summary>
    internal void Sync(string? presentation, double? width, bool known, bool hasContent)
    {
        var before = Capture();
        // Content arriving while the wanted card waits for it slides in.
        var arrival = _presentation == presentation && Waiting;
        if (_presentation != presentation)
        {
            _presentation = presentation;
            _intent = Intent.Auto;
            _closing = false;
        }
        if (width is { } measured)
        {
            _wide = measured >= DockMinimumWidth;
            if (Presented && measured > 0 && !_wide) _entrancePending = false;
        }
        _known = known;
        _hasContent = hasContent;
        if (!Available) _closing = false;
        Publish(before, arrival || _entrancePending);
    }

    /// <summary>The toggle's click. A keyboard toggle shows the card without motion.</summary>
    internal void Toggle(bool keyboard)
    {
        if (Opened)
        {
            Close();
            return;
        }

        var before = Capture();
        if (Presented)
        {
            _intent = Intent.Open;
            _closing = false;
        }
        else return;
        Publish(before, !keyboard);
    }

    /// <summary>A press outside the card and its toggle closes a floating card only.</summary>
    internal void DismissOutside()
    {
        if (Opened && !Docked) Close();
    }

    /// <summary>Escape closes a floating card, or a docked one holding focus. Returns whether it closed.</summary>
    internal bool TryEscape(bool focusInside)
    {
        if (!Opened || Docked && !focusInside) return false;
        Close();
        return true;
    }

    private void Close()
    {
        var before = Capture();
        _intent = Intent.Closed;
        _closing = before.Opened;
        Publish(before, animateOpening: false);
    }

    internal void CompleteClose()
    {
        if (!_closing) return;
        var before = Capture();
        _closing = false;
        Publish(before, animateOpening: false);
    }

    private void Publish(View before, bool animateOpening)
    {
        if (!Opened) Animate = false;
        else
        {
            _closing = false;
            if (!before.Opened) Animate = animateOpening;
            else if (before.Docked != Docked) Animate = false;
        }
        if (Opened) _entrancePending = false;
        if (Capture() != before) Changed?.Invoke();
    }

    private View Capture() => new(Opened, Docked, ShouldRead, ShowsTrigger, Animate, _closing);
}
