using System.Runtime.InteropServices;
using Microsoft.Mxc.Sdk.V1;

namespace OpenClaw.Shared.Mxc;

/// <summary>SDK component readiness, process admission and independent OS session capability.</summary>
public sealed class MxcAvailability
{
    private const int MaxDiagnosticInputChars = 4096;
    private const int MaxDiagnosticFieldChars = 512;
    private const int MaxDiagnosticExceptions = 8;
    private const int MaxProbeFailureLogChars = 8192;

    public bool IsAppContainerAvailable { get; }
    public bool IsIsolationSessionAvailable { get; }
    public bool? IsolationSessionCapability { get; }
    public bool IsSdkReady { get; }
    public bool ProbeSuppressedBySkuGate { get; }
    public bool ProbeErrored { get; }
    public string? IsolationTier { get; }
    public bool NeedsDaclAugmentation { get; }
    public bool SupportsProtectedPathDenies { get; }
    /// <summary>Positive OS verdict only. Load errors and request incompatibility never authorize host execution.</summary>
    public bool IsWindowsUnsupported { get; }
    public IReadOnlyList<string> Warnings { get; }
    public IReadOnlyList<string> UnsupportedReasons { get; }
    public bool CanRunSystemRunSandbox => IsSdkReady && IsAppContainerAvailable &&
        IsolationTier == "base-container" && !NeedsDaclAugmentation && SupportsProtectedPathDenies;
    public bool HasAnyBackend => IsSdkReady && (IsAppContainerAvailable || IsIsolationSessionAvailable);
    public IReadOnlyList<string> SystemRunSandboxUnsupportedReasons =>
        CanRunSystemRunSandbox ? [] : UnsupportedReasons.Count > 0 ? UnsupportedReasons :
        ["MXC BaseContainer without host ACL mutation is unavailable. Update Windows or repair the application. Uncertain or failed containment blocks commands."];

    public MxcAvailability(bool isAppContainerAvailable, bool isIsolationSessionAvailable,
        bool isSdkReady, IReadOnlyList<string> unsupportedReasons, bool probeErrored = false,
        string? isolationTier = null, bool needsDaclAugmentation = false,
        IReadOnlyList<string>? warnings = null, bool probeSuppressedBySkuGate = false,
        bool? isolationSessionCapability = null, bool supportsProtectedPathDenies = false,
        bool isWindowsUnsupported = false)
    {
        IsAppContainerAvailable = isAppContainerAvailable;
        IsIsolationSessionAvailable = isIsolationSessionAvailable;
        IsSdkReady = isSdkReady;
        UnsupportedReasons = unsupportedReasons;
        ProbeErrored = probeErrored;
        IsolationTier = isolationTier;
        NeedsDaclAugmentation = needsDaclAugmentation;
        Warnings = warnings ?? [];
        ProbeSuppressedBySkuGate = probeSuppressedBySkuGate;
        IsolationSessionCapability = isolationSessionCapability;
        SupportsProtectedPathDenies = supportsProtectedPathDenies;
        IsWindowsUnsupported = isWindowsUnsupported && !probeErrored;
    }

    public static MxcAvailability Probe(IOpenClawLogger? logger = null) =>
        Probe(logger, null, null, null);

    internal static MxcAvailability Probe(IOpenClawLogger? logger,
        Func<ProbeOutput>? sdkProbe, Func<bool?>? windowsServerProvider, Func<bool>? windowsProvider)
    {
        if (!(windowsProvider?.Invoke() ?? OperatingSystem.IsWindows()))
            return new(false, false, false, ["MXC requires Windows."]);
        var server = (windowsServerProvider ?? DetectWindowsServerSku)();
        if (server != false)
            return new(false, false, false,
                [server == true ? "Windows Server does not support OpenClaw MXC containment." :
                    "The Windows client SKU could not be verified. Commands are blocked."],
                probeErrored: server is null, probeSuppressedBySkuGate: true,
                isWindowsUnsupported: server == true);
        try
        {
            var probe = (sdkProbe ?? (() => MxcContainer.Probe()))();
            var session = probe.Probes.IsolationSessionAvailable;
            var tier = probe.Tier switch
            {
                Microsoft.Mxc.Sdk.V1.IsolationTier.BaseContainer => "base-container",
                Microsoft.Mxc.Sdk.V1.IsolationTier.AppContainerBfs => "appcontainer-bfs",
                Microsoft.Mxc.Sdk.V1.IsolationTier.AppContainerDacl => "appcontainer-dacl",
                _ => null,
            };
            (logger ?? NullLogger.Instance).Info(
                $"[mxc] operation=probe sdkReady=true processTier={tier ?? "unknown"} session={session} error={probe.Error is not null}");
            return new(probe.Tier is not null && probe.Error is null, session, true,
                probe.Error is null ? [] : ["The MXC native probe could not admit process containment. Update Windows or repair the application."],
                probeErrored: probe.Error is not null, isolationTier: tier,
                needsDaclAugmentation: probe.NeedsDaclAugmentation != false,
                warnings: probe.Warnings, isolationSessionCapability: session,
                supportsProtectedPathDenies: probe.Probes.BaseContainerSupportsDenyPaths,
                isWindowsUnsupported: probe.Error is null &&
                    !probe.Probes.BaseContainerApiPresent &&
                    probe.Tier is Microsoft.Mxc.Sdk.V1.IsolationTier.AppContainerBfs or Microsoft.Mxc.Sdk.V1.IsolationTier.AppContainerDacl);
        }
        catch (Exception ex) when (ex is MxcException or DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or System.Text.Json.JsonException or TypeInitializationException)
        {
            (logger ?? NullLogger.Instance).Warn(SafeFormatProbeFailure(ex));
            return new(false, false, false,
                ["The official MXC SDK native components could not be loaded or probed. Repair the installation and retry."],
                probeErrored: true);
        }
    }

    private const string ProbeFailurePrefix = "[mxc] operation=probe-failed";
    private const string ProbePathPlaceholder = "<path>";
    private static readonly TimeSpan ProbePathPatternTimeout = TimeSpan.FromMilliseconds(250);

    // Runs after TokenSanitizer. Replaces each rooted path (drive `X:\` or `X:/`, UNC or `\\?\` including
    // JSON-escaped forms, `//host/`, sanitizer host tokens `<host>`, `<ip>` or `<ipv6>` followed by a separator,
    // `file:` URLs, or the sanitizer's folder
    // placeholders %USERPROFILE%, %APPDATA%, %LOCALAPPDATA% and $HOME) through to the next quote or line
    // break with a fixed placeholder, so no directory, share, server or user name can be logged. Same-line
    // text after a path is dropped too (fail closed). Unrooted text such as `HKLM\SOFTWARE\...`, `\d+`,
    // `\Device\...` or `/var/lib/...` is left alone.
    private static readonly System.Text.RegularExpressions.Regex ProbePathPattern = new(
        """
        (?:
          (?<![A-Za-z0-9])[A-Za-z]:[\\/]
          | \\{2,}(?:\?\\|[^\\/\s"]+[\\/])
          | (?<![:/])//[^/\s"]+/
          | (?<!//)<(?:host|ip|ipv6)>[\\/]
          | (?i:\bfile:/)
          | %(?:USERPROFILE|APPDATA|LOCALAPPDATA)%
          | \$HOME
        )
        [^"\r\n\u0085\u2028\u2029]*
        """,
        System.Text.RegularExpressions.RegexOptions.IgnorePatternWhitespace |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        ProbePathPatternTimeout);

    private static string ShortenProbePaths(string value) => ProbePathPattern.Replace(value, ProbePathPlaceholder);

    // Exception members such as Message are virtual; a throwing override must not skip Probe's fallback result.
    private static string SafeFormatProbeFailure(Exception exception)
    {
        try { return FormatProbeFailure(exception); }
        catch (Exception) { return $"{ProbeFailurePrefix} error={exception.GetType().Name}"; }
    }

    private static string FormatProbeFailure(Exception exception)
    {
        var fields = new List<string>();
        Exception? current = exception;
        for (var depth = 0; current is not null && depth < MaxDiagnosticExceptions; depth++)
        {
            fields.Add($"{(depth == 0 ? "" : $"inner[{depth}] ")}error={current.GetType().Name}");
            fields.Add($"hresult=0x{current.HResult:X8}");
            fields.Add($"message={DiagnosticField(current.Message)}");
            if (current is MxcException mxc)
            {
                fields.Add($"code={mxc.Code}");
                fields.Add($"operation={DiagnosticField(mxc.Operation)}");
                fields.Add($"nativeCode={DiagnosticField(mxc.NativeCode)}");
                fields.Add($"remediation={DiagnosticField(mxc.Remediation)}");
            }
            current = current.InnerException;
        }
        if (current is not null)
            fields.Add("[inner chain truncated]");

        // Append whole fields only, so the cap never splits an escape sequence or a quoted value.
        const string truncated = " [diagnostics truncated]";
        var text = new System.Text.StringBuilder(ProbeFailurePrefix);
        for (var i = 0; i < fields.Count; i++)
        {
            var reserve = i == fields.Count - 1 ? 0 : truncated.Length;
            if (text.Length + 1 + fields[i].Length + reserve > MaxProbeFailureLogChars)
                return text.Append(truncated).ToString();
            text.Append(' ').Append(fields[i]);
        }
        return text.ToString();
    }

    private static string DiagnosticField(string? value)
    {
        // Never cut raw text before redaction: a partial credential can evade the sanitizer.
        // Omit arbitrary Data and stack traces; only the SDK's documented fields are included.
        if (value?.Length > MaxDiagnosticInputChars)
            return "\"[oversized diagnostic omitted]\"";
        var safe = ShortenProbePaths(TokenSanitizer.SanitizeLogMessage(value));
        if (safe.Length > MaxDiagnosticFieldChars)
        {
            var cut = char.IsHighSurrogate(safe[MaxDiagnosticFieldChars - 1]) ?
                MaxDiagnosticFieldChars - 1 : MaxDiagnosticFieldChars;
            safe = safe[..cut] + " [truncated]";
        }
        return QuoteDiagnostic(safe);
    }

    // Minimal escaping keeps localized text readable while preventing line and field injection.
    private static string QuoteDiagnostic(string value)
    {
        var text = new System.Text.StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            if (c is '"' or '\\')
                text.Append('\\').Append(c);
            else if (char.IsControl(c) || c is '\u2028' or '\u2029')
                text.Append($"\\u{(int)c:X4}");
            else
                text.Append(c);
        }
        return text.Append('"').ToString();
    }

    internal static bool? DetectWindowsServerSku()
    {
        try
        {
            var info = new OsVersionInfoEx
            {
                OsVersionInfoSize = (uint)Marshal.SizeOf<OsVersionInfoEx>(),
                ServicePack = "", ProductType = 1,
            };
            var mask = VerSetConditionMask(0, 0x80, 1);
            return VerifyVersionInfo(ref info, 0x80, mask) ? false :
                Marshal.GetLastWin32Error() == 1150 ? true : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
            BadImageFormatException or MarshalDirectiveException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersionInfoEx
    {
        public uint OsVersionInfoSize, MajorVersion, MinorVersion, BuildNumber, PlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? ServicePack;
        public ushort ServicePackMajor, ServicePackMinor, SuiteMask;
        public byte ProductType, Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VerifyVersionInfo(ref OsVersionInfoEx info, uint typeMask, ulong conditionMask);
    [DllImport("kernel32.dll")]
    private static extern ulong VerSetConditionMask(ulong mask, uint typeMask, byte condition);
}
