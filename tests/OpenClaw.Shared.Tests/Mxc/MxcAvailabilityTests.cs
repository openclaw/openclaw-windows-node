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
    public void ProbeFailure_LogsTypeHResultAndSdkCode()
    {
        var logger = new ProbeLogger();
        var error = new MxcException(ErrorCode.BackendError, "Controlled native probe failure");
        var result = MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        Assert.Equal(
            "[mxc] operation=probe-failed error=MxcException hresult=0x80131500 code=BackendError nativeCode=none",
            Assert.Single(logger.Warnings));
        Assert.True(result.ProbeErrored);
        Assert.False(result.IsWindowsUnsupported);
    }

    [Fact]
    public void ProbeFailure_LogsInnerChainTypesAndHResults()
    {
        var logger = new ProbeLogger();
        var error = new TypeInitializationException("Probe", new DllNotFoundException("Native load failed"));
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        Assert.Equal(
            "[mxc] operation=probe-failed error=TypeInitializationException hresult=0x80131534 " +
            "inner[1] error=DllNotFoundException hresult=0x80131524",
            Assert.Single(logger.Warnings));
    }

    [Fact]
    public void ProbeFailure_NeverLogsExceptionFreeText()
    {
        const string freeText = "Load failed for ProbeUser at C:\\Users\\ProbeUser\\Private\\mxc.dll token=probe-secret-value\r\nFORGED";
        var mxc = CreateMxcException(ErrorCode.BackendError, freeText, freeText, "0x80070005", freeText);
        mxc.Data["private"] = "never-log-exception-data";
        var error = new TypeInitializationException(freeText, mxc);
        var logger = new ProbeLogger();
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Equal(
            "[mxc] operation=probe-failed error=TypeInitializationException hresult=0x80131534 " +
            "inner[1] error=MxcException hresult=0x80131500 code=BackendError nativeCode=0x80070005",
            warning);
        foreach (var leaked in new[] { "Load failed", "ProbeUser", "Private", "mxc.dll", "probe-secret-value", "FORGED", "never-log-exception-data" })
            Assert.DoesNotContain(leaked, warning);
    }

    [Theory]
    [InlineData("0x80070005", "0x80070005")]
    [InlineData("-2147024891", "-2147024891")]
    [InlineData("5", "5")]
    [InlineData("5\n", "non-numeric")]
    [InlineData(@"C:\Users\ProbeUser\x.dll", "non-numeric")]
    [InlineData("access denied", "non-numeric")]
    public void ProbeFailure_LogsNativeCodeOnlyWhenNumeric(string nativeCode, string expected)
    {
        var logger = new ProbeLogger();
        var error = CreateMxcException(ErrorCode.BackendError, "probe failed", "ProbeContainer", nativeCode, "Update Windows");
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        Assert.EndsWith($" nativeCode={expected}", Assert.Single(logger.Warnings));
    }

    [Fact]
    public void ProbeFailure_BoundsDeepChains()
    {
        var logger = new ProbeLogger();
        Exception error = new DllNotFoundException("root");
        for (var i = 0; i < 20; i++)
            error = new TypeInitializationException("Probe", error);
        MxcAvailability.Probe(logger, () => throw error, () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("inner[7] ", warning);
        Assert.DoesNotContain("inner[8]", warning);
        Assert.EndsWith(" [inner chain truncated]", warning);
    }

    [Fact]
    public void ProbeFailure_DoesNotReadMessage()
    {
        var logger = new ProbeLogger();
        var result = MxcAvailability.Probe(logger, () => throw new ThrowingMessageException(), () => false, () => true);

        Assert.Equal("[mxc] operation=probe-failed error=ThrowingMessageException hresult=0x80131524", Assert.Single(logger.Warnings));
        Assert.True(result.ProbeErrored);
        Assert.False(result.IsSdkReady);
    }

    [Fact]
    public void ProbeFailure_StripsUnsafeCharactersFromTypeNames()
    {
        var hostileName = "Evil\r\nFORGED C:\\Users\\ProbeUser\\mxc_dll " + new string('A', 200);
        var module = System.Reflection.Emit.AssemblyBuilder
            .DefineDynamicAssembly(new("ProbeHostileTypes"), System.Reflection.Emit.AssemblyBuilderAccess.Run)
            .DefineDynamicModule("ProbeHostileTypes");
        var type = module.DefineType(hostileName, System.Reflection.TypeAttributes.Public, typeof(Exception));
        type.DefineDefaultConstructor(System.Reflection.MethodAttributes.Public);
        var inner = (Exception)Activator.CreateInstance(type.CreateType())!;
        var logger = new ProbeLogger();
        MxcAvailability.Probe(logger, () => throw new TypeInitializationException("Probe", inner), () => false, () => true);

        var warning = Assert.Single(logger.Warnings);
        var expectedName = ("EvilFORGEDCUsersProbeUsermxc_dll" + new string('A', 200))[..128] + "…";
        Assert.Equal(
            "[mxc] operation=probe-failed error=TypeInitializationException hresult=0x80131534 " +
            $"inner[1] error={expectedName} hresult=0x80131500",
            warning);
        Assert.DoesNotContain('\r', warning);
        Assert.DoesNotContain('\n', warning);
        Assert.DoesNotContain(@"C:\", warning);
    }

    // SDK 1.0.0 only sets Operation, NativeCode and Remediation through this internal constructor.
    private static MxcException CreateMxcException(
        ErrorCode code, string message, string operation, string nativeCode, string remediation)
    {
        var ctor = typeof(MxcException).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [typeof(ErrorCode), typeof(string), typeof(string), typeof(string), typeof(string)], null);
        Assert.NotNull(ctor);
        return (MxcException)ctor.Invoke([code, message, operation, nativeCode, remediation]);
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
