namespace OpenClawTray.Chat;

internal readonly record struct TailNavigationRequest(int Index, string DisplayedTailKey);

// Initial navigation defers coordinates until dispatch, but retains the originating generation.
internal readonly record struct InitialTailNavigationRequest(int Version)
{
    public bool TryResolve(
        int currentVersion,
        int currentTailIndex,
        string? currentDisplayedTailKey,
        int itemCount,
        out TailNavigationRequest request)
    {
        request = default;
        return Version == currentVersion
            && TailNavigationPolicy.TryCapture(
                currentTailIndex,
                currentDisplayedTailKey,
                itemCount,
                out request);
    }
}

internal static class TailNavigationPolicy
{
    private const double TailVisibilityTolerance = 1;

    // One wheel detent is 120 units. Keep fractional distances for high-resolution wheels.
    public static double CompactWheelDistance(int delta, double lineHeight) =>
        -delta / 120.0 * lineHeight;

    // Unlike follow intent, landing must reject overshoot after the extent shrinks.
    public static bool IsAtBottom(double verticalOffset, double scrollableHeight) =>
        Math.Abs(scrollableHeight - verticalOffset) <= TailVisibilityTolerance;

    public static bool TryCapture(
        int tailIndex,
        string? displayedTailKey,
        int itemCount,
        out TailNavigationRequest request)
    {
        if (tailIndex < 0 || tailIndex >= itemCount || string.IsNullOrEmpty(displayedTailKey))
        {
            request = default;
            return false;
        }

        request = new TailNavigationRequest(tailIndex, displayedTailKey);
        return true;
    }

    public static bool CanExecute(
        TailNavigationRequest request,
        int currentTailIndex,
        string? currentDisplayedTailKey,
        int itemCount) =>
        request.Index >= 0
        && request.Index < itemCount
        && request.Index == currentTailIndex
        && string.Equals(
            request.DisplayedTailKey,
            currentDisplayedTailKey,
            StringComparison.Ordinal);

    // Initial history positioning must land even if an intermediate view change
    // reported a position away from the tail; only reflow correction is follow-gated.
    public static bool CanDispatch(bool reflowCorrection, bool following) =>
        !reflowCorrection || following;

    public static bool CanFollowTail(bool following, bool initialPending) =>
        following && !initialPending;
}

internal sealed class TailNavigationQueue
{
    private (int Version, TailNavigationRequest Request)? _pending;

    public bool Enqueue(int version, TailNavigationRequest request)
    {
        _pending = (version, request);
        if (IsScheduled)
            return false;

        IsScheduled = true;
        return true;
    }

    public bool TryDequeue(int currentVersion, out TailNavigationRequest request)
    {
        IsScheduled = false;
        var pending = _pending;
        _pending = null;
        if (pending is not { } value || value.Version != currentVersion)
        {
            request = default;
            return false;
        }

        request = value.Request;
        return true;
    }

    public void Clear() => _pending = null;

    public void SchedulingFailed()
    {
        IsScheduled = false;
        _pending = null;
    }

    public bool IsScheduled { get; private set; }
}

internal enum InitialTailLanding
{
    Wait,
    Landed,
    Retry,
    CorrectOffset,
    GiveUp,
}

// Content-free value copy for the existing GiveUp warning. It never retains the
// target object or correlation/generation identities and cannot drive navigation.
internal readonly record struct InitialTailDiagnosticSnapshot(
    int ObservedFrames,
    int Retries,
    int SettledFrames,
    bool HasExpectedTarget,
    bool HasCorrelation,
    bool BringCompleted,
    bool AttemptActive);

// One attempt's numeric observations, never navigation inputs. Null means the
// read was unavailable; zero is a real observed offset. No native objects survive.
internal readonly record struct InitialTailAttemptDiagnostics(
    double? ProposedOffset,
    double? BringOffset,
    double? BringScrollableHeight,
    int? TargetIndex,
    double? CompletedOffset,
    double? CompletedScrollableHeight,
    bool? CompletionSourceItemMatches,
    double? MaxObservedOffset);

// Values at our callback only: later native listeners may still change the args.
// Null is an unavailable/failed read, not false. Never used to control navigation.
internal readonly record struct InitialTailBringOptionsObservation(
    bool? CancelAtCallback,
    bool? AnimationDesiredAtCallback);

// A dispatched bring-into-view can be dropped or reset by a concurrent layout
// (for example a session switch restoring cached rows), leaving the reader at
// the top. Initial positioning stays pending until the settled view is at the tail.
internal sealed class InitialTailConfirmation
{
    // ItemsView retains its bring target as an anchor for four rendering callbacks
    // after ScrollCompleted. Do not interrupt that native layout stabilization.
    public const int SettledFramesBeforeDecision = 4;
    public const int MaxRetries = 3;
    public const int MaxObservedFrames = 120;
    // Reserve an equal share of the existing observation budget for each attempt
    // when no native bring event arrives.
    public const int MissingBringFramesBeforeDecision = MaxObservedFrames / (MaxRetries + 1);

    private int _settledFrames;
    private int _retries;
    private int _observedFrames;
    private int _generation;
    private int? _correlationId;
    private object? _targetItem;
    private bool _bringCompleted;
    private bool _attemptActive;
    private bool _offsetCorrection;
    private InitialTailAttemptDiagnostics _attemptDiagnostics;
    private InitialTailBringOptionsObservation _bringOptionsObservation;

    public InitialTailBringOptionsObservation BringOptionsObservation => _bringOptionsObservation;

    public InitialTailAttemptDiagnostics AttemptDiagnostics => _attemptDiagnostics;

    public InitialTailDiagnosticSnapshot Diagnostics => new(
        _observedFrames, _retries, _settledFrames, _targetItem is not null,
        _correlationId is not null, _bringCompleted, _attemptActive);

    public int Reset(object? targetItem = null)
    {
        _retries = 0;
        _observedFrames = 0;
        BeginAttempt(targetItem);
        return ++_generation;
    }

    public bool IsCurrent(int generation) => generation == _generation;

    public bool CanCorrectOffset(object? targetItem) =>
        !_attemptActive && _bringCompleted && _correlationId is not null
        && targetItem is not null && ReferenceEquals(_targetItem, targetItem);

    public void Invalidate()
    {
        _generation++;
        _attemptActive = false;
        _targetItem = null;
        _attemptDiagnostics = default;
        _bringOptionsObservation = default;
    }

    public void BeginAttempt(object? targetItem = null)
    {
        _settledFrames = 0;
        _correlationId = null;
        _targetItem = targetItem;
        _bringCompleted = false;
        _attemptActive = true;
        _offsetCorrection = false;
        _attemptDiagnostics = default;
        _bringOptionsObservation = default;
    }

    public void OffsetCorrectionStarted(int correlationId)
    {
        if (!_attemptActive || _targetItem is null || correlationId < 0)
            return;

        _offsetCorrection = true;
        _correlationId = correlationId;
        _bringCompleted = false;
        _settledFrames = 0;
    }

    public void BringingIntoView(int correlationId, object? targetItem,
        (double ProposedOffset, double Offset, double ScrollableHeight)? geometry = null, int? targetIndex = null)
    {
        if (!_attemptActive || _offsetCorrection || correlationId < 0 || _targetItem is null
            || !ReferenceEquals(_targetItem, targetItem))
            return;

        _correlationId = correlationId;
        _bringCompleted = false;
        _settledFrames = 0;
        _bringOptionsObservation = default;
        _attemptDiagnostics = _attemptDiagnostics with
        {
            ProposedOffset = Finite(geometry?.ProposedOffset),
            BringOffset = Finite(geometry?.Offset),
            BringScrollableHeight = Finite(geometry?.ScrollableHeight),
            TargetIndex = targetIndex,
            CompletedOffset = null,
            CompletedScrollableHeight = null,
            CompletionSourceItemMatches = null,
        };
        ObserveOffset(geometry?.Offset);
    }

    public void ObserveBringOptions(int correlationId, object? targetItem,
        bool? cancelAtCallback, bool? animationDesiredAtCallback)
    {
        if (!_attemptActive || _correlationId != correlationId || _targetItem is null
            || !ReferenceEquals(_targetItem, targetItem))
            return;

        _bringOptionsObservation = new(cancelAtCallback, animationDesiredAtCallback);
    }

    public void ScrollCompleted(int correlationId,
        (double Offset, double ScrollableHeight)? geometry = null,
        object? currentSourceItem = null, bool sourceReadSucceeded = false)
    {
        if (!_attemptActive || _correlationId != correlationId)
            return;

        _bringCompleted = true;
        _settledFrames = 0;
        _attemptDiagnostics = _attemptDiagnostics with
        {
            CompletedOffset = Finite(geometry?.Offset),
            CompletedScrollableHeight = Finite(geometry?.ScrollableHeight),
            CompletionSourceItemMatches = sourceReadSucceeded
                ? _targetItem is not null && ReferenceEquals(_targetItem, currentSourceItem) : null,
        };
        ObserveOffset(geometry?.Offset);
    }

    public void ObserveOffset(double? offset)
    {
        if (_attemptActive && _correlationId is not null && Finite(offset) is { } value)
            _attemptDiagnostics = _attemptDiagnostics with
            {
                MaxObservedOffset = Math.Max(_attemptDiagnostics.MaxObservedOffset ?? value, value),
            };
    }

    private static double? Finite(double? value) =>
        value is { } number && double.IsFinite(number) ? number : null;

    public void GeometryChanged() => _settledFrames = 0;

    public InitialTailLanding Observe(bool idle, bool nearBottom)
    {
        if (++_observedFrames > MaxObservedFrames)
            return InitialTailLanding.GiveUp;

        if (!idle || !_attemptActive || (_correlationId is not null && !_bringCompleted))
        {
            _settledFrames = 0;
            return InitialTailLanding.Wait;
        }

        var framesToSettle = _bringCompleted
            ? SettledFramesBeforeDecision
            : MissingBringFramesBeforeDecision;
        if (++_settledFrames < framesToSettle)
            return InitialTailLanding.Wait;

        _attemptActive = false;
        if (nearBottom)
            return InitialTailLanding.Landed;

        if (_retries >= MaxRetries)
            return InitialTailLanding.GiveUp;

        _retries++;
        _settledFrames = 0;
        return _bringCompleted ? InitialTailLanding.CorrectOffset : InitialTailLanding.Retry;
    }
}

internal enum InitialTailVerdict
{
    Wait,
    Reissue,
    Exhausted,
    Done,
}

// A confirmed landing can precede a later projection of the same request (for example
// a restored session that renders two rows, then four). The follow and reflow paths
// that handle that growth do not verify their outcome, and a reflow can cancel the
// staged follow bring, so the view could stay at the old offset while following.
// For one bounded window after the landing, a settled view that is following but not
// at the tail after the tail grew re-issues the staged tail bring. Without growth, a
// following view near the tail is the reader's position and is left alone. The budget
// is fixed for the window, never replenished, and the window never resumes once it ends.
internal sealed class InitialTailVerification
{
    public const int MaxReissues = 2;
    public const int MaxObservedFrames = InitialTailConfirmation.MaxObservedFrames;

    private int _generation;
    private bool _active;
    private bool _reissuePending;
    private bool _tailGrew;
    private int _observedFrames;
    private int _settledFrames;
    private int _reissues;

    public int Start()
    {
        _active = true;
        _reissuePending = false;
        _tailGrew = false;
        _observedFrames = 0;
        _settledFrames = 0;
        _reissues = 0;
        return ++_generation;
    }

    public void Stop()
    {
        _active = false;
        _reissuePending = false;
        _generation++;
    }

    public bool IsCurrent(int generation) => _active && generation == _generation;

    public void GeometryChanged() => _settledFrames = 0;

    // A later projection changed the tail row or grew the extent after the landing.
    public void TailGrew()
    {
        if (_active)
            _tailGrew = true;
    }

    // Any arrival at the tail settles the growth; only new growth can owe another re-issue,
    // so a reader who then moves slightly away is not pulled back.
    public void ReachedTail() => _tailGrew = false;

    // A queued or realizing re-issue still has growth to recover; arrival at the tail revokes it.
    public bool OwesReissue => _active && _tailGrew;

    // The dispatched re-issue ran (started or not); its own work is now visible as pending.
    public void ReissueDispatched()
    {
        _reissuePending = false;
        _settledFrames = 0;
    }

    public InitialTailVerdict Observe(bool idle, bool operationPending, bool following, bool atBottom)
    {
        if (!_active)
            return InitialTailVerdict.Done;

        // Only reader intent clears following; the window never resumes after it.
        if (!following)
        {
            Stop();
            return InitialTailVerdict.Done;
        }

        if (atBottom)
            ReachedTail();

        if (++_observedFrames > MaxObservedFrames)
        {
            Stop();
            return atBottom || !_tailGrew ? InitialTailVerdict.Done : InitialTailVerdict.Exhausted;
        }

        if (!idle || operationPending || _reissuePending)
        {
            _settledFrames = 0;
            return InitialTailVerdict.Wait;
        }

        if (++_settledFrames < InitialTailConfirmation.SettledFramesBeforeDecision)
            return InitialTailVerdict.Wait;

        _settledFrames = 0;
        // At the tail, or away from it without new growth, keep watching: a later
        // projection can still grow the tail within the window.
        if (atBottom || !_tailGrew)
            return InitialTailVerdict.Wait;

        if (_reissues >= MaxReissues)
        {
            Stop();
            return InitialTailVerdict.Exhausted;
        }

        _reissues++;
        _reissuePending = true;
        return InitialTailVerdict.Reissue;
    }
}

internal sealed class TailReflowCorrection
{
    /// <summary>
    /// Bounds the extent-growth corrections one content revision or one viewport resize may
    /// start. Virtualized rows can keep remeasuring taller after a correction (for example after
    /// a UI Automation scroll to the end at a new width), so one credit does not always reach the
    /// true end. Native remeasurement itself never grants more.
    /// </summary>
    public const int MaxGrowthCorrections = 8;
    private const int MaxLandingRetries = 2;
    private bool _available;
    private object? _contentRevision;
    private int _growthCredits;
    private int _landingRetries;

    public void Arm() => _available = true;

    // A resize reflows rows at the new width with no new content revision, and rows realized
    // afterwards keep remeasuring, so it grants one correction plus the bounded growth and
    // landing budgets. A UI Automation scroll to the end after a resize can need every one.
    public void ViewportResized()
    {
        Arm();
        _growthCredits = MaxGrowthCorrections;
        _landingRetries = 0;
    }

    public void ContentChanged(object revision)
    {
        if (ReferenceEquals(_contentRevision, revision))
            return;

        _contentRevision = revision;
        _growthCredits = MaxGrowthCorrections;
        _landingRetries = 0;
    }

    // A correction targets an absolute offset that is applied after later layout. When
    // streaming growth or virtual-row estimates move the tail meanwhile, it lands short.
    // Retry from the new geometry, bounded per content revision so estimate churn cannot loop.
    public bool ArmAfterLanding(bool following, bool atBottom)
    {
        if (!following || atBottom || _landingRetries >= MaxLandingRetries)
            return false;

        _landingRetries++;
        Arm();
        return true;
    }

    public void ArmForExtentGrowth(
        bool following, bool atBottom, bool initialPending, bool readerOwnsAnchor, bool correctionPending = false)
    {
        // A correction still waiting for layout reads the newest extent when it dispatches, so
        // growth seen meanwhile needs no credit: the budget counts corrections, not extent events.
        if (_growthCredits <= 0 || !following || atBottom || initialPending || readerOwnsAnchor || correctionPending)
            return;

        // A correction can itself remeasure virtual rows. Only another content revision or
        // viewport resize, not another native extent event, refills the bounded budget.
        _growthCredits--;
        Arm();
    }

    // A pending initial request already targets the tail. Starting a correction
    // then would merge with it and impose the correction's follow gate on it.
    public bool TryConsume(bool following, bool nearBottom, bool initialPending)
    {
        if (!_available || !following || nearBottom || initialPending)
            return false;

        _available = false;
        return true;
    }

    public void Clear()
    {
        _available = false;
        _growthCredits = 0;
        _landingRetries = 0;
    }
}
