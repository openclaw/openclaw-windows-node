// Decides when the composer's visitor is on screen, and holds its visit while the Hub hides a retained composer.
// A minimized or occluded window is upstream's hidden tab (visibilitychange): the owner stops acting and cancels a
// pending pet, while arrivals keep their time. Full Settings is different: it hides the chat surface but keeps the
// composer mounted, whereas upstream's Settings route unmounts the composer, so nothing visits there. The Hub keeps
// the same opening and suspends it instead. The owner sees a hidden host, and every visit, act, interaction and
// offline timer holds until the composer shows again. Nothing arrives, leaves, acts or reacts unseen, and the opening
// resumes with the time it had left. Pure, no WinUI, so the Tray tests link this file directly.
//
// Usage (the visitor owns one per mounted opening):
//   var presence = new LobsterVisitorPresence(new DispatcherLobsterScheduler(DispatcherQueue));
//   var owner = new LobsterVisitOwner(presence, journal);   // the owner's clock and timers run through it
//   presence.SetWindowVisible(xamlRoot.IsHostVisible);
//   presence.SetSurfaceVisible(inputs.SurfaceVisible);      // false while full Settings hides the composer
//   presence.Attach(owner);
//   presence.HandlePointerMoved(pointerX, spriteCenterX);   // ignored unless the visitor is on screen
namespace OpenClawTray.Chat.LobsterVisits;

internal sealed class LobsterVisitorPresence(ILobsterVisitScheduler clock) : ILobsterVisitScheduler
{
    private readonly ILobsterVisitScheduler _clock = clock;
    private readonly List<HeldTimer> _timers = [];
    private LobsterVisitOwner? _owner;
    private bool _windowVisible = true, _surfaceVisible = true, _highContrast;
    private double _heldSince, _heldMs;

    /// <summary>The composer is on screen: its window is shown and full Settings is not hiding the chat surface.</summary>
    internal bool IsShown => _windowVisible && _surfaceVisible;

    /// <summary>Visit time: excludes every span the surface spent hidden, so held timers resume where they stopped.</summary>
    public double ElapsedMs => (_surfaceVisible ? _clock.ElapsedMs : _heldSince) - _heldMs;

    public DateTime LocalNow => _clock.LocalNow;

    public IDisposable Schedule(double delayMs, Action callback)
    {
        var timer = new HeldTimer(this, ElapsedMs + Math.Max(0, delayMs), callback);
        _timers.Add(timer);
        if (_surfaceVisible)
            timer.Arm();
        return timer;
    }

    /// <summary>Starts driving <paramref name="owner"/>'s hidden-host state; it must already use this scheduler.</summary>
    internal void Attach(LobsterVisitOwner owner)
    {
        _owner = owner;
        owner.SetHostVisible(OwnerVisible);
    }

    /// <summary>Window shown or restored. Returns whether anything changed.</summary>
    internal bool SetWindowVisible(bool visible)
    {
        if (visible == _windowVisible)
            return false;
        _windowVisible = visible;
        _owner?.SetHostVisible(OwnerVisible);
        return true;
    }

    /// <summary>High Contrast hides the decorative visitor like a hidden host. Returns whether anything changed.</summary>
    internal bool SetHighContrast(bool highContrast)
    {
        if (highContrast == _highContrast)
            return false;
        _highContrast = highContrast;
        _owner?.SetHostVisible(OwnerVisible);
        return true;
    }

    /// <summary>
    /// The retained chat surface hidden by full Settings, or shown again. Hiding pauses the owner and holds every
    /// pending timer; showing re-arms each with its remaining time, then resumes the owner. Returns whether anything
    /// changed.
    /// </summary>
    internal bool SetSurfaceVisible(bool visible)
    {
        if (visible == _surfaceVisible)
            return false;
        if (!visible)
        {
            _heldSince = _clock.ElapsedMs;
            _surfaceVisible = false;
            _owner?.SetHostVisible(false);
            foreach (var timer in _timers)
                timer.Hold();
            return true;
        }
        _heldMs += _clock.ElapsedMs - _heldSince;
        _surfaceVisible = true;
        foreach (var timer in _timers.ToArray())
            timer.Arm();
        _owner?.SetHostVisible(OwnerVisible);
        return true;
    }

    /// <summary>Gaze follows the pointer only while the visitor can be seen.</summary>
    internal void HandlePointerMoved(double pointerX, double spriteCenterX)
    {
        if (OwnerVisible)
            _owner?.HandlePointerMoved(pointerX, spriteCenterX);
    }

    private bool OwnerVisible => IsShown && !_highContrast;

    private sealed class HeldTimer(LobsterVisitorPresence presence, double due, Action callback) : IDisposable
    {
        private IDisposable? _armed;

        internal void Arm() => _armed ??= presence._clock.Schedule(Math.Max(0, due - presence.ElapsedMs), Fire);

        internal void Hold()
        {
            _armed?.Dispose();
            _armed = null;
        }

        public void Dispose()
        {
            presence._timers.Remove(this);
            Hold();
        }

        private void Fire()
        {
            _armed = null;
            if (presence._timers.Remove(this))
                callback();
        }
    }
}
