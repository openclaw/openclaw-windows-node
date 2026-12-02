using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OpenClaw.Shared;
using OpenClaw.TestSupport;
using OpenClawTray.Pages;

namespace OpenClaw.Tray.Tests;

public sealed class DiagnosticsDeviceIdentityTests
{
    private const string StepTimeoutVariable = "OPENCLAW_TEST_DEVICE_IDENTITY_WAIT_TIMEOUT_SECONDS";
    private static readonly TimeSpan StepTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(StepTimeoutVariable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);
    private const string NonblockingTimeoutVariable = "OPENCLAW_TEST_DEVICE_IDENTITY_NONBLOCKING_TIMEOUT_SECONDS";
    private static readonly TimeSpan NonblockingTimeout =
        int.TryParse(Environment.GetEnvironmentVariable(NonblockingTimeoutVariable), out var nonblockingSeconds)
            && nonblockingSeconds > 0 ? TimeSpan.FromSeconds(nonblockingSeconds) : TimeSpan.FromSeconds(5);

    [Fact]
    public void TryReadCopyFields_ReadsAnIdentityWrittenByDeviceIdentity()
    {
        using var directory = new TempDirectory();
        var identity = new DeviceIdentity(directory.Path);
        identity.Initialize();

        Assert.True(DiagnosticsDeviceIdentity.TryReadCopyFields(directory.Path, out var fields));

        Assert.Equal(identity.DeviceId, fields.DeviceId);
        Assert.Equal(identity.PublicKeyBase64Url,
            fields.PublicKey.TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.Equal($"{identity.DeviceId[..16]}…{identity.DeviceId[^6..]}",
            DiagnosticsDeviceIdentity.Shorten(fields.DeviceId));
    }

    [Theory]
    [InlineData("DeviceId", "not-a-device-id")]
    [InlineData("PublicKeyBase64", "not-base64")]
    [InlineData("PrivateKeyBase64", "not-base64")]
    public void TryReadCopyFields_RejectsInvalidIdentityWithoutRewritingIt(string property, string invalidValue)
    {
        using var directory = new TempDirectory();
        new DeviceIdentity(directory.Path).Initialize();
        var path = directory.Combine("device-key-ed25519.json");
        var identity = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        identity[property] = invalidValue;
        File.WriteAllText(path, identity.ToJsonString());
        var before = SHA256.HashData(File.ReadAllBytes(path));

        var exception = Assert.Throws<DeviceIdentityLoadException>(() =>
            DiagnosticsDeviceIdentity.TryReadCopyFields(directory.Path, out _));

        Assert.DoesNotContain(invalidValue, exception.InnerException?.Message ?? exception.Message);
        Assert.True(before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))),
            "Diagnostics must not rewrite an invalid identity.");
    }

    [Fact]
    public void TryReadCopyFields_DoesNotCreateAMissingIdentity()
    {
        using var directory = new TempDirectory();
        var exception = Assert.Throws<DeviceIdentityLoadException>(() =>
            DiagnosticsDeviceIdentity.TryReadCopyFields(directory.Path, out _));

        Assert.IsType<FileNotFoundException>(exception.InnerException);
        Assert.False(File.Exists(directory.Combine("device-key-ed25519.json")));
    }

    [Fact]
    public async Task TryReadCopyFields_DoesNotReadWhileAnIdentityWriterOwnsTheLock()
    {
        using var directory = new TempDirectory();
        var identity = new DeviceIdentity(directory.Path);
        identity.Initialize();
        var path = Path.GetFullPath(directory.Combine("device-key-ed25519.json"));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        var mutexName = OperatingSystem.IsWindows()
            ? $@"Local\OpenClaw.DeviceIdentity.{hash}"
            : $"OpenClaw.DeviceIdentity.{hash}";
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = Task.Factory.StartNew(() =>
        {
            using var mutex = new Mutex(false, mutexName);
            if (!mutex.WaitOne(StepTimeout))
                throw new TimeoutException("The identity writer lock was not acquired.");
            try
            {
                acquired.Set();
                if (!release.Wait(StepTimeout))
                    throw new TimeoutException("The identity writer lock was not released.");
            }
            finally { mutex.ReleaseMutex(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            Assert.True(acquired.Wait(StepTimeout), "The identity writer did not acquire its lock.");
            var read = Task.Factory.StartNew(
                () => DiagnosticsDeviceIdentity.TryReadCopyFields(directory.Path, out _),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.False(await read.WaitAsync(NonblockingTimeout));
        }
        finally
        {
            release.Set();
            await writer.WaitAsync(StepTimeout);
        }

        Assert.True(DiagnosticsDeviceIdentity.TryReadCopyFields(directory.Path, out var fields));
        Assert.Equal(identity.DeviceId, fields.DeviceId);
    }
}
