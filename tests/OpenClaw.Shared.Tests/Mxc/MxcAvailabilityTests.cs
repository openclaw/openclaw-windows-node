using Microsoft.Mxc.Sdk.V1;
using OpenClaw.Shared.Mxc;
using Xunit;

namespace OpenClaw.Shared.Tests.Mxc;

public class MxcAvailabilityTests
{
    internal static ProbeOutput BaseProbe(bool session = false) => new()
    {
        Tier = IsolationTier.BaseContainer,
        NeedsDaclAugmentation = false,
        Probes = new()
        {
            BaseContainerApiPresent = true, BaseContainerSupportsDenyPaths = true,
            IsolationSessionAvailable = session, UiCapabilities = new(),
        },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void UnsupportedSku_NeverLoadsNativeSdk(bool? server)
    {
        var called = false;
        var result = MxcAvailability.Probe(null, () => { called = true; return BaseProbe(); }, () => server, () => true);
        Assert.False(called);
        Assert.True(result.ProbeSuppressedBySkuGate);
        Assert.False(result.CanRunSystemRunSandbox);
        Assert.Null(result.IsolationSessionCapability);
        Assert.Equal(server == true, result.IsWindowsUnsupported);
    }

    [Fact]
    public void NonWindows_DoesNotProbeSkuOrSdk()
    {
        var result = MxcAvailability.Probe(null, () => throw new Exception(), () => throw new Exception(), () => false);
        Assert.False(result.IsSdkReady);
        Assert.False(result.IsWindowsUnsupported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionOsCapability_IsIndependentOfProcessTier(bool session)
    {
        var probe = BaseProbe(session);
        var result = MxcAvailability.Probe(null, () => probe, () => false, () => true);
        Assert.True(result.CanRunSystemRunSandbox);
        Assert.Equal(session, result.IsolationSessionCapability);
        Assert.Equal(session, result.IsIsolationSessionAvailable);
    }

    [Fact]
    public void NativeLoadFailure_LeavesSessionUnknownNotFalse()
    {
        var result = MxcAvailability.Probe(null, () => throw new DllNotFoundException(), () => false, () => true);
        Assert.True(result.ProbeErrored);
        Assert.False(result.IsSdkReady);
        Assert.Null(result.IsolationSessionCapability);
        Assert.False(result.IsWindowsUnsupported);
    }

    [Fact]
    public void ProbeFailure_LogsMessageHResultAndSdkCode()
    {
        var logger = new ProbeLogger();
        var error = new MxcException(ErrorCode.BackendError, "Controlled native probe failure");
        var result = MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("operation=probe-failed error=MxcException", warning);
        Assert.Contains("Controlled native probe failure", warning);
        Assert.Contains("hresult=0x80131500", warning);
        Assert.Contains("code=BackendError", warning);
        Assert.True(result.ProbeErrored);
        Assert.False(result.IsWindowsUnsupported);
    }

    [Fact]
    public void ProbeFailure_LogsInnerChainWithoutSecretsOrLogInjection()
    {
        var logger = new ProbeLogger();
        var inner = new DllNotFoundException(
            "Native load failed token=probe-secret-value at C:\\Users\\ProbeUser\\private.dll\r\nFORGED");
        var error = new TypeInitializationException("Probe", inner);
        error.Data["private"] = "never-log-exception-data";
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("inner[1]", warning);
        Assert.Contains("DllNotFoundException", warning);
        Assert.Contains("Native load failed", warning);
        Assert.Contains("hresult=0x80131524", warning);
        Assert.DoesNotContain("ProbeUser", warning);
        Assert.DoesNotContain("probe-secret-value", warning);
        Assert.DoesNotContain("never-log-exception-data", warning);
        Assert.DoesNotContain('\r', warning);
        Assert.DoesNotContain('\n', warning);
    }

    [Fact]
    public void ProbeFailure_BoundsOversizedMessagesAndDeepChains()
    {
        var logger = new ProbeLogger();
        Exception error = new DllNotFoundException(new string('x', 20_000) + " token=private-tail");
        for (var i = 0; i < 20; i++)
            error = new TypeInitializationException("Probe", error);
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.True(warning.Length <= 8192);
        Assert.Contains("[inner chain truncated]", warning);
        logger.Warnings.Clear();
        MxcAvailability.Probe(logger, () => throw new DllNotFoundException(
            new string('x', 20_000) + " token=private-tail"), () => false, () => true);
        warning = Assert.Single(logger.Warnings);
        Assert.Contains("[oversized diagnostic omitted]", warning);
        Assert.DoesNotContain("private-tail", warning);

        logger.Warnings.Clear();
        error = new DllNotFoundException(new string('\u2028', 500));
        for (var i = 0; i < 7; i++)
            error = new TypeInitializationException(new string('\u2028', 500), error);
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);
        warning = Assert.Single(logger.Warnings);
        Assert.True(warning.Length <= 8192);
        Assert.EndsWith(" [diagnostics truncated]", warning);
        var body = warning[..^" [diagnostics truncated]".Length];
        Assert.DoesNotMatch(@"\\u(?![0-9A-F]{4})", body);
        Assert.Equal(0, body.Replace("\\\\", "").Replace("\\\"", "").Count(c => c == '"') % 2);
    }

    [Fact]
    public void ProbeFailure_FallsBackToTypeWhenMessageThrows()
    {
        var logger = new ProbeLogger();
        var result = MxcAvailability.Probe(logger, () => throw new ThrowingMessageException(), () => false, () => true);

        Assert.Equal("[mxc] operation=probe-failed error=ThrowingMessageException", Assert.Single(logger.Warnings));
        Assert.True(result.ProbeErrored);
        Assert.False(result.IsSdkReady);
    }

    [Fact]
    public void ProbeFailure_KeepsLocalizedTextReadable()
    {
        var logger = new ProbeLogger();
        MxcAvailability.Probe(logger, () => throw new DllNotFoundException(
            "Échec du chargement: 無効なハンドル \"quoted\"\u0085next"), () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("message=\"Échec du chargement: 無効なハンドル \\\"quoted\\\"\\u0085next\"", warning);
    }

    [Fact]
    public void ProbeFailure_LogsSdkOperationNativeCodeAndRemediation()
    {
        // SDK 1.0.0 only constructs these fields internally; the pinned constructor shape is part of the fixture.
        var ctor = typeof(MxcException).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [typeof(ErrorCode), typeof(string), typeof(string), typeof(string), typeof(string)], null);
        Assert.NotNull(ctor);
        var error = (MxcException)ctor.Invoke(
            [ErrorCode.BackendError, "Native probe failed", "ProbeContainer", "0x80070005", "Update Windows"]);
        var logger = new ProbeLogger();
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("operation=\"ProbeContainer\"", warning);
        Assert.Contains("nativeCode=\"0x80070005\"", warning);
        Assert.Contains("remediation=\"Update Windows\"", warning);
    }

    [Theory]
    [InlineData(@"Load failed: \\192.0.2.15\Users\example\Private\mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: \\[fe80::1]\c$\Users\bob\x.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: C:\Users\Jane Example", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: \\srv\Users$\bob", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: //srv/Team Share/Private/mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: \\?\UNC\fileserver\share\otheruser\mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: C:/Users/otheruser", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: C:\repo\src\Users\UserService.cs", "message=\"Load failed: <path>\"")]
    [InlineData(@"path:\\fileserver\share\mxc.dll", "message=\"path:<path>\"")]
    [InlineData("""{"path":"\\\\fileserver\\Users\\otheruser\\mxc.dll","code":126} retry later""",
        "message=\"{\\\"path\\\":\\\"<path>\\\",\\\"code\\\":126} retry later\"")]
    [InlineData(@"Pattern \d+\s+\w+ and \\d+ under HKLM\SOFTWARE\Microsoft\Windows",
        @"message=""Pattern \\d+\\s+\\w+ and \\\\d+ under HKLM\\SOFTWARE\\Microsoft\\Windows""")]
    [InlineData("Load failed: file://fileserver/share/Private/mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: file:///C:/Users/otheruser/Private/mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: /home/otheruser/Private/mxc.so", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: /Users/otheruser/Private/mxc.dylib", "message=\"Load failed: <path>\"")]
    [InlineData("Load failed: $HOME/.ssh/id_rsa Private", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: %APPDATA%\Private\mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: %LOCALAPPDATA%\Private\mxc.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: 192.0.2.15\share\otheruser\x.dll", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: <host>\x\otheruser", "message=\"Load failed: <path>\"")]
    [InlineData(@"Load failed: <ipv6>/share/otheruser", "message=\"Load failed: <path>\"")]
    [InlineData("See https://example.test/docs for help", "message=\"See https://<host>/docs for help\"")]
    [InlineData(@"see C:\a\x.dll [Win32:5]", "message=\"see <path>\"")]
    [InlineData(@"Device \Device\HarddiskVolume3\mxc.dll and /var/lib/mxc unchanged",
        @"message=""Device \\Device\\HarddiskVolume3\\mxc.dll and /var/lib/mxc unchanged""")]
    [InlineData("Plain probe failure: access/denial, code 5.", "message=\"Plain probe failure: access/denial, code 5.\"")]
    [InlineData("first line\nsecond line", "message=\"first line\\u000Asecond line\"")]
    public void ProbeFailure_ReplacesRootedPathsWithPlaceholder(string message, string expected)
    {
        var logger = new ProbeLogger();
        MxcAvailability.Probe(logger, () => throw new DllNotFoundException(message), () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains(expected, warning);
        foreach (var name in new[] { "fileserver", "otheruser", "Jane", "Example", "example", "bob", "Team", "Private" })
            Assert.DoesNotContain(name, warning);
    }

    [Theory]
    [InlineData(Environment.SpecialFolder.UserProfile)]
    [InlineData(Environment.SpecialFolder.ApplicationData)]
    [InlineData(Environment.SpecialFolder.LocalApplicationData)]
    [InlineData(Environment.SpecialFolder.MyDocuments)]
    public void ProbeFailure_ReplacesSanitizerFolderPlaceholdersWithPlaceholder(Environment.SpecialFolder folder)
    {
        var root = Environment.GetFolderPath(folder);
        Assert.False(string.IsNullOrEmpty(root));
        var logger = new ProbeLogger();
        MxcAvailability.Probe(
            logger,
            () => throw new DllNotFoundException($"Load failed: {Path.Combine(root, "SecretProj", "x.dll")}"),
            () => false,
            () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("message=\"Load failed: <path>\"", warning);
        Assert.DoesNotContain("SecretProj", warning);
        Assert.DoesNotContain("%", warning);
    }

    private sealed class ThrowingMessageException : DllNotFoundException
    {
        public override string Message => throw new InvalidOperationException("message unavailable");
    }

    private sealed class ProbeLogger : IOpenClawLogger
    {
        public List<string> Warnings { get; } = [];
        public void Info(string message) { }
        public void Debug(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? ex = null) { }
    }

    [Theory]
    [InlineData(IsolationTier.AppContainerBfs, false, true)]
    [InlineData(IsolationTier.AppContainerDacl, false, true)]
    [InlineData(IsolationTier.AppContainerBfs, true, false)]
    [InlineData(IsolationTier.BaseContainer, false, false)]
    [InlineData(null, false, false)]
    public void OnlySuccessfulKnownWeakerTierWithoutBaseApi_ConfirmsUnsupportedWindows(
        IsolationTier? tier, bool baseApi, bool unsupported)
    {
        var probe = new ProbeOutput
        {
            Tier = tier, NeedsDaclAugmentation = false,
            Probes = new() { BaseContainerApiPresent = baseApi, UiCapabilities = new() },
        };
        var result = MxcAvailability.Probe(null, () => probe, () => false, () => true);
        Assert.Equal(unsupported, result.IsWindowsUnsupported);
    }

    [Fact]
    public void ErrorVerdict_CannotAuthorizeUncontainedExecution()
    {
        Assert.False(new MxcAvailability(false, false, false, [], probeErrored: true,
            isWindowsUnsupported: true).IsWindowsUnsupported);
        Assert.False(MxcAvailability.Probe(null, () => throw new EntryPointNotFoundException(),
            () => false, () => true).IsWindowsUnsupported);
    }

    [Theory]
    [InlineData("base-container", false, true)]
    [InlineData("base-container", true, false)]
    [InlineData("appcontainer-bfs", false, false)]
    [InlineData("appcontainer-dacl", true, false)]
    [InlineData(null, false, false)]
    public void ProcessAdmission_RequiresUnaugmentedBaseContainer(string? tier, bool dacl, bool admitted)
    {
        var availability = new MxcAvailability(true, true, true, [], isolationTier: tier, needsDaclAugmentation: dacl,
            supportsProtectedPathDenies: true);
        Assert.Equal(admitted, availability.CanRunSystemRunSandbox);
        Assert.True(availability.IsIsolationSessionAvailable);
    }
}
