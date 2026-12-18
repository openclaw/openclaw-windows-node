namespace OpenClaw.SetupEngine;

/// <summary>
/// Opt-in for asking again while a restarted Gateway answers <c>unavailable</c>. <paramref name="RequireCurrent"/>
/// runs before every repeated request and throws when the connection it must use is no longer current.
/// </summary>
internal sealed record SetupNotReadyRetry(Action RequireCurrent, TimeSpan Wait)
{
    public static SetupNotReadyRetry For(Action requireCurrent) =>
        new(requireCurrent, SetupModelVerification.DefaultNotReadyWait);
}

internal static class SetupModelVerification
{
    /// <summary>
    /// How long a post-restart check keeps asking while the Gateway answers <c>unavailable</c>.
    /// A restarted Gateway reports <c>unavailable</c> until its configuration reload settles and asks
    /// the caller to retry. The same status also covers failures that never recover (no configured
    /// model, nothing listening at the provider), so the wait stays short.
    /// </summary>
    internal static readonly TimeSpan DefaultNotReadyWait = TimeSpan.FromSeconds(30);

    private const string NotReadyStatus = "unavailable";
    private static readonly TimeSpan MaximumNotReadyDelay = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> GatewayFailureStatuses =
        ["auth", "rate_limit", "billing", "timeout", "format", NotReadyStatus, "unknown"];

    internal static void RequireAvailable(GatewayAiSetupVerification result, int attempts = 1)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Ok)
            return;
        // Only documented statuses reach the message (and the setup log); anything else is "invalid".
        var status = result.Status is { } value && GatewayFailureStatuses.Contains(value) ? value : "invalid";
        throw new InvalidOperationException(
            $"The primary model is currently unavailable for verification (status: {status}, attempts: {attempts}).");
    }

    /// <summary>
    /// Verifies the configured model. With <paramref name="notReadyRetry"/>, an <c>unavailable</c> reply is
    /// asked again after a short delay, within its wait and the single
    /// <see cref="SetupNativeCompletionTiming.ModelVerification"/> budget.
    /// </summary>
    internal static async Task<GatewayAiSetupCompletion> VerifyAsync(
        GatewayAiSetupClient client, string modelRef, CancellationToken ct, TimeProvider? timeProvider = null,
        SetupNotReadyRetry? notReadyRetry = null)
    {
        try
        {
            var (result, attempts) = await SetupNativeCompletionTiming.RunAsync(
                token => VerifyUntilReadyAsync(client, modelRef, notReadyRetry, timeProvider ?? TimeProvider.System, token),
                SetupNativeCompletionTiming.ModelVerification, SetupNativeCompletionPhase.ModelVerification, ct, timeProvider);
            ct.ThrowIfCancellationRequested();
            RequireAvailable(result, attempts);
            return client.GetVerifiedCompletion();
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("The Gateway verification contract or response is currently unavailable.", error);
        }
    }

    private static async Task<(GatewayAiSetupVerification Result, int Attempts)> VerifyUntilReadyAsync(
        GatewayAiSetupClient client, string modelRef, SetupNotReadyRetry? retry, TimeProvider clock, CancellationToken ct)
    {
        var wait = retry?.Wait ?? TimeSpan.Zero;
        var started = clock.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            var result = await client.VerifyConfiguredAsync(modelRef, ct);
            if (result.Ok || result.Status != NotReadyStatus)
                return (result, attempt);
            var delay = NotReadyDelay(attempt);
            if (clock.GetElapsedTime(started) + delay > wait)
                return (result, attempt);
            await Task.Delay(delay, clock, ct);
            // A late wake-up must not start a request past the advertised wait.
            if (clock.GetElapsedTime(started) > wait)
                return (result, attempt);
            retry!.RequireCurrent();
        }
    }

    /// <summary>1, 2, 4, then 5 seconds between requests.</summary>
    private static TimeSpan NotReadyDelay(int attempt)
    {
        var delay = TimeSpan.FromSeconds(1 << Math.Min(attempt - 1, 3));
        return delay < MaximumNotReadyDelay ? delay : MaximumNotReadyDelay;
    }
}
