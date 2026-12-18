// Named, environment-overridable bounds for the Windows AI helper protocol.
//
// Usage:
//   var limits = HelperLimits.FromEnvironment(Environment.GetEnvironmentVariable);
//   var deadline = limits.DefaultDeadline;
//
// Defaults are justified by the Aion Instruct Preview SDK documentation:
// - Cold model initialization compiles NPU caches and "can take several minutes", so the default
//   per-request deadline is 10 minutes and the ceiling is 30 minutes.
// - Moderation is bounded to 1 MiB of UTF-8, so prompt and system prompt are each limited to
//   1 MiB of UTF-8 before dispatch.
// - A request line holds at most one escaped prompt plus one system prompt, so 4 Mi characters
//   bounds the read buffer without rejecting a valid 1 MiB prompt that JSON-escapes non-ASCII.
namespace OpenClaw.WindowsAi.Helper.Protocol;

/// <summary>Immutable protocol limits. Invalid environment overrides fall back to defaults.</summary>
internal sealed record HelperLimits(
    TimeSpan DefaultDeadline,
    TimeSpan MaxDeadline,
    int MaxRequestChars,
    int MaxPromptUtf8Bytes,
    TimeSpan ShutdownDrain)
{
    public const string DefaultDeadlineEnv = "OPENCLAW_WINDOWS_AI_HELPER_DEFAULT_DEADLINE_MS";
    public const string MaxDeadlineEnv = "OPENCLAW_WINDOWS_AI_HELPER_MAX_DEADLINE_MS";
    public const string MaxRequestCharsEnv = "OPENCLAW_WINDOWS_AI_HELPER_MAX_REQUEST_CHARS";
    public const string ShutdownDrainEnv = "OPENCLAW_WINDOWS_AI_HELPER_SHUTDOWN_DRAIN_MS";

    public const int DefaultDeadlineMs = 10 * 60 * 1000;
    public const int MaxDeadlineMs = 30 * 60 * 1000;
    public const int DefaultMaxRequestChars = 4 * 1024 * 1024;
    public const int SdkModerationMaxUtf8Bytes = 1024 * 1024;
    public const int DefaultShutdownDrainMs = 5 * 1000;

    public static HelperLimits Default { get; } = new(
        TimeSpan.FromMilliseconds(DefaultDeadlineMs),
        TimeSpan.FromMilliseconds(MaxDeadlineMs),
        DefaultMaxRequestChars,
        SdkModerationMaxUtf8Bytes,
        TimeSpan.FromMilliseconds(DefaultShutdownDrainMs));

    public static HelperLimits FromEnvironment(Func<string, string?> read)
    {
        var max = ReadPositive(read, MaxDeadlineEnv, MaxDeadlineMs);
        var defaultDeadline = Math.Min(ReadPositive(read, DefaultDeadlineEnv, DefaultDeadlineMs), max);
        return Default with
        {
            DefaultDeadline = TimeSpan.FromMilliseconds(defaultDeadline),
            MaxDeadline = TimeSpan.FromMilliseconds(max),
            MaxRequestChars = ReadPositive(read, MaxRequestCharsEnv, DefaultMaxRequestChars),
            ShutdownDrain = TimeSpan.FromMilliseconds(ReadPositive(read, ShutdownDrainEnv, DefaultShutdownDrainMs)),
        };
    }

    private static int ReadPositive(Func<string, string?> read, string name, int fallback) =>
        int.TryParse(read(name), out var value) && value > 0 ? value : fallback;
}
