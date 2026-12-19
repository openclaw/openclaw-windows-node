using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;
using OpenClaw.Shared;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.ExecApprovals;
using OpenClaw.TestSupport;

namespace OpenClaw.Shared.Tests;

/// <summary>
/// Unit tests for each capability: SystemCapability, CanvasCapability,
/// ScreenCapability, CameraCapability.
/// Tests execute logic, arg parsing, event raising, and error paths.
/// No hardware or UI dependencies.
/// </summary>
[Collection(ResolveExecutablePathCollection.Name)]
public class SystemCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_SystemNotify()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("system.notify"));
        Assert.True(cap.CanHandle("system.run"));
        Assert.False(cap.CanHandle("system.unknown"));
        Assert.Equal("system", cap.Category);
    }

    [Fact]
    public async Task Notify_RaisesEvent_WithArgs()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        SystemNotifyArgs? received = null;
        cap.NotifyRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "n1",
            Command = "system.notify",
            Args = Parse("""{"title":"Hello","body":"World","sound":false}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal("Hello", received!.Title);
        Assert.Equal("World", received.Body);
        Assert.False(received.PlaySound);
    }

    [Fact]
    public async Task Notify_DefaultsTitle_WhenMissing()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        SystemNotifyArgs? received = null;
        cap.NotifyRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "n2",
            Command = "system.notify",
            Args = Parse("""{"body":"Just body"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Equal("OpenClaw", received!.Title);
    }

    [Fact]
    public async Task UnknownCommand_ReturnsError()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "n3",
            Command = "system.unknown",
            Args = Parse("""{}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Unknown command", res.Error);
    }

    [Fact]
    public void CanHandle_SystemWhich()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("system.which"));
    }

    [Fact]
    public async Task Which_FindsKnownBins()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        // cmd.exe should always exist on Windows
        var req = new NodeInvokeRequest
        {
            Id = "w1",
            Command = "system.which",
            Args = Parse("""{"bins":["cmd"]}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var payload = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("bins", out var binsEl));
        // cmd should resolve on Windows
        if (OperatingSystem.IsWindows())
        {
            Assert.True(binsEl.TryGetProperty("cmd", out var cmdPath));
            Assert.Contains("cmd", cmdPath.GetString()!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Which_OmitsMissingBins()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "w2",
            Command = "system.which",
            Args = Parse("""{"bins":["totally_nonexistent_binary_xyz123"]}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var payload = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("bins", out var binsEl));
        Assert.False(binsEl.TryGetProperty("totally_nonexistent_binary_xyz123", out _));
    }

    [Fact]
    public async Task Which_RejectsPathsWithSeparators()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "w3",
            Command = "system.which",
            Args = Parse("""{"bins":["..\\..\\etc\\passwd","../../../bin/sh"]}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var payload = JsonSerializer.Deserialize<JsonElement>(
            JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("bins", out var binsEl));
        // Both should be rejected (contain path separators)
        Assert.Empty(binsEl.EnumerateObject());
    }

    [Fact]
    public async Task Which_ReturnsErrorWhenNoBins()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "w4",
            Command = "system.which",
            Args = Parse("""{"bins":[]}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
    }

    [Fact]
    public void ResolveExecutable_FindsCmdOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = SystemCapability.ResolveExecutable("cmd");
        Assert.NotNull(path);
        Assert.EndsWith(".exe", path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveExecutable_RejectsPathTraversal()
    {
        Assert.Null(SystemCapability.ResolveExecutable("..\\cmd"));
        Assert.Null(SystemCapability.ResolveExecutable("../bin/sh"));
        Assert.Null(SystemCapability.ResolveExecutable("C:\\Windows\\cmd"));
        Assert.Null(SystemCapability.ResolveExecutable("NUL"));
        Assert.Null(SystemCapability.ResolveExecutable("CON"));
        Assert.Null(SystemCapability.ResolveExecutable("COM1"));
        Assert.Null(SystemCapability.ResolveExecutable("LPT1.exe"));
    }

    [Fact]
    public void ResolveExecutable_RejectsDriveRelativeNameEvenWhenThatFileExists()
    {
        if (!OperatingSystem.IsWindows()) return;

        var name = "openclaw-which-probe-" + Guid.NewGuid().ToString("N");
        var created = Path.Combine(Directory.GetCurrentDirectory(), name + ".exe");
        File.WriteAllBytes(created, [0x4D, 0x5A]);
        var decoy = Path.Combine(Path.GetTempPath(), "openclaw-which-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(decoy);
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(created)) ?? "";
            Assert.True(root.Length == 3 && root[1] == ':' && char.IsAsciiLetter(root[0]));
            var driveRelative = $"{root[0]}:{name}";
            Assert.True(File.Exists(driveRelative + ".exe"));

            using var env = new EnvironmentScope()
                .Set("PATH", decoy)
                .Set("PATHEXT", ".EXE");
            Assert.Null(SystemCapability.ResolveExecutable(driveRelative));
        }
        finally
        {
            if (File.Exists(created))
                File.Delete(created);
            if (Directory.Exists(decoy))
                Directory.Delete(decoy, recursive: true);
        }
    }

    [Fact]
    public async Task RunPrepare_ReturnsCommandText_ForArray()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "p1",
            Command = "system.run.prepare",
            Args = Parse("""{"command":["echo","hello world"]}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        var payload = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("cmdText", out var cmdText));
        Assert.Contains("echo", cmdText.GetString());
    }

    [Fact]
    public async Task RunPrepare_RejectsStringCommand()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "p2",
            Command = "system.run.prepare",
            Args = Parse("""{"command":"hostname","rawCommand":"hostname"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("command-array-required", res.Error);
    }

    [Fact]
    public async Task RunPrepare_ReturnsPlan_WithArgvAndCwd()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "p3",
            Command = "system.run.prepare",
            Args = Parse("""{"command":["ls","-la"],"cwd":"/tmp","agentId":"agent1","sessionKey":"spoofed"}"""),
            SessionKey = "trusted-session"
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        var payload = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("plan", out var plan));
        Assert.True(plan.TryGetProperty("argv", out var argv));
        Assert.Equal(2, argv.GetArrayLength());
        Assert.True(plan.TryGetProperty("cwd", out var cwd));
        Assert.Equal("/tmp", cwd.GetString());
        Assert.True(plan.TryGetProperty("agentId", out var agentId));
        Assert.Equal("agent1", agentId.GetString());
        Assert.Equal("trusted-session", plan.GetProperty("sessionKey").GetString());
    }

    [Fact]
    public async Task RunPrepare_PreservesCanonicalWrapperArgv()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "p-shell",
            Command = "system.run.prepare",
            Args = Parse(
                """{"command":["cmd.exe","/d","/s","/c","echo hi"],"rawCommand":"echo hi"}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(res.Payload));
        Assert.Equal("echo hi", payload.GetProperty("cmdText").GetString());
        var plan = payload.GetProperty("plan");
        Assert.Equal(
            ["cmd.exe", "/d", "/s", "/c", "echo hi"],
            plan.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.False(plan.TryGetProperty("requestedShell", out _));
        Assert.False(plan.TryGetProperty("effectiveShell", out _));
    }

    [Fact]
    public async Task RunPrepare_ReturnsError_WhenMissingCommand()
    {
        var cap = new SystemCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "p4",
            Command = "system.run.prepare",
            Args = Parse("""{}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("missing-command", res.Error);
    }

    private class FakeCommandRunner : ICommandRunner
    {
        public string Name => "fake";
        public CommandRequest? LastRequest { get; private set; }
        public CommandResult Result { get; set; } = new()
        {
            Stdout = "ok",
            Stderr = "",
            ExitCode = 0,
            TimedOut = false,
            DurationMs = 1
        };

        public Task<CommandResult> RunAsync(CommandRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public void Commands_IncludeRunByDefault()
    {
        // Backward-compatibility: the no-arg path used by every existing test
        // and call-site must keep advertising system.run + system.run.prepare.
        var cap = new SystemCapability(NullLogger.Instance);
        Assert.Contains("system.run", cap.Commands);
        Assert.Contains("system.run.prepare", cap.Commands);
        Assert.Contains("system.notify", cap.Commands);
        Assert.Contains("system.which", cap.Commands);
        Assert.Contains("system.execApprovals.get", cap.Commands);
        Assert.Contains("system.execApprovals.set", cap.Commands);
    }

    [Fact]
    public void Commands_OmitRunWhenIncludeRunCommandsFalse()
    {
        // "Run system tools" toggle off: the run commands disappear from the
        // declared command list (the handshake's connect message + MCP
        // tools/list) while the rest of the system category stays.
        var cap = new SystemCapability(NullLogger.Instance, includeRunCommands: false);
        Assert.DoesNotContain("system.run", cap.Commands);
        Assert.DoesNotContain("system.run.prepare", cap.Commands);
        Assert.Contains("system.notify", cap.Commands);
        Assert.Contains("system.which", cap.Commands);
        Assert.Contains("system.execApprovals.get", cap.Commands);
        Assert.Contains("system.execApprovals.set", cap.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_SystemRun_ReturnsDisabledErrorWhenIncludeRunCommandsFalse()
    {
        // Even if a stale gateway allowlist still routes system.run to us
        // (commands are snapshotted at pairing-approval time), the capability
        // must refuse before V2 dispatch runs.
        var cap = new SystemCapability(NullLogger.Instance, includeRunCommands: false);
        var resp = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "rn1",
            Command = "system.run",
            Args = Parse("""{"cmd":"echo hello"}""")
        });
        Assert.False(resp.Ok);
        Assert.Contains("Run system tools", resp.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_SystemRunPrepare_ReturnsDisabledErrorWhenIncludeRunCommandsFalse()
    {
        var cap = new SystemCapability(NullLogger.Instance, includeRunCommands: false);
        var resp = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "rp1",
            Command = "system.run.prepare",
            Args = Parse("""{"cmd":"echo hello"}""")
        });
        Assert.False(resp.Ok);
        Assert.Contains("Run system tools", resp.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_OtherSystemCommands_StillWorkWhenIncludeRunCommandsFalse()
    {
        // system.notify must keep working — the toggle only gates the run
        // commands. Notifications and the exec-approval reader/writer stay
        // available so the user can still inspect their policy from the
        // operator console.
        var cap = new SystemCapability(NullLogger.Instance, includeRunCommands: false);
        var resp = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "n1",
            Command = "system.notify",
            Args = Parse("""{"title":"Hello","body":"World","sound":false}""")
        });
        Assert.True(resp.Ok);
    }

    [Fact]
    public async Task ExecApprovalsGet_ReturnsV2NodeHostShape()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir));

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "get-v2",
                Command = "system.execApprovals.get",
                Args = Parse("""{}""")
            });

            Assert.True(response.Ok);
            var payload = JsonSerializer.SerializeToElement(response.Payload);
            Assert.EndsWith("exec-approvals.json", payload.GetProperty("path").GetString());
            Assert.True(payload.GetProperty("exists").GetBoolean());
            Assert.False(payload.TryGetProperty("baseHash", out _));
            var file = payload.GetProperty("file");
            Assert.Equal(1, file.GetProperty("version").GetInt32());
            var defaults = file.GetProperty("defaults");
            Assert.Equal("allowlist", defaults.GetProperty("security").GetString());
            Assert.Equal("on-miss", defaults.GetProperty("ask").GetString());
            Assert.Equal("deny", defaults.GetProperty("askFallback").GetString());
            Assert.False(defaults.GetProperty("autoAllowSkills").GetBoolean());
            Assert.Equal(JsonValueKind.Object, file.GetProperty("agents").ValueKind);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_UpdatesPolicyWithoutAddingRemoteGrant()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);
            var before = await store.GetSnapshotAsync();
            var file = V2File();

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-v2",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = before.Hash, file },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.True(response.Ok);
            var payload = JsonSerializer.SerializeToElement(response.Payload);
            Assert.NotEqual(before.Hash, payload.GetProperty("hash").GetString());
            Assert.False(payload.TryGetProperty("baseHash", out _));
            var defaults = payload.GetProperty("file").GetProperty("defaults");
            Assert.Equal("allowlist", defaults.GetProperty("security").GetString());
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_RequiresBaseHash()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir));

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-no-hash",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(new { file = V2File("git *") }, ExecApprovalsStore.JsonOptions)
            });

            Assert.False(response.Ok);
            Assert.Contains("baseHash", response.Error);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_RejectsStaleBaseHash()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);
            _ = await store.GetSnapshotAsync();

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-stale",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = new string('0', 64), file = V2File("git *") },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.False(response.Ok);
            Assert.Contains("changed", response.Error);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.*")]
    [InlineData("cmd *")]
    [InlineData("Remove-Item *")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    public async Task ExecApprovalsSet_RejectsUnsafeV2AllowlistEntries(string pattern)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);
            var before = await store.GetSnapshotAsync();

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-unsafe",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = before.Hash, file = V2File(pattern) },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.False(response.Ok);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_RejectsRemoteFullSecurity()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);
            var before = await store.GetSnapshotAsync();
            var file = V2File("git *");
            file.Defaults!.Security = ExecSecurity.Full;

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-full",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = before.Hash, file },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.False(response.Ok);
            Assert.Contains("less restrictive", response.Error);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_UnchangedAbsoluteGrant_RoundTrips()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            Assert.True(await store.AddAllowlistEntryAsync(
                "main",
                @"C:\Program Files\Git\cmd\git.exe"));
            var before = await store.GetSnapshotAsync();
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-roundtrip",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = before.Hash, file = before.File },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.True(response.Ok);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecApprovalsSet_RemovingExistingGrant_IsAllowed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
            Assert.True(await store.AddAllowlistEntryAsync(
                "main",
                @"C:\Program Files\Git\cmd\git.exe"));
            var before = await store.GetSnapshotAsync();
            before.File.Agents!["main"].Allowlist = [];
            var cap = new SystemCapability(NullLogger.Instance);
            cap.SetApprovalsStore(store);

            var response = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "set-remove",
                Command = "system.execApprovals.set",
                Args = JsonSerializer.SerializeToElement(
                    new { baseHash = before.Hash, file = before.File },
                    ExecApprovalsStore.JsonOptions)
            });

            Assert.True(response.Ok);
            Assert.Empty(store.ResolveReadOnly("main").Allowlist);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

        [Theory]
        [InlineData(ExecSecurity.Deny, ExecAsk.OnMiss, ExecSecurity.Deny, false,
            ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Deny, false, "security")]
        [InlineData(ExecSecurity.Allowlist, ExecAsk.Always, ExecSecurity.Deny, false,
            ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Deny, false, "ask")]
        [InlineData(ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Deny, false,
            ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Allowlist, false, "askFallback")]
        [InlineData(ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Deny, false,
            ExecSecurity.Allowlist, ExecAsk.OnMiss, ExecSecurity.Deny, true, "autoAllowSkills")]
        public async Task ExecApprovalsSet_RejectsLessRestrictivePolicy(
            ExecSecurity currentSecurity,
            ExecAsk currentAsk,
            ExecSecurity currentFallback,
            bool currentAutoAllowSkills,
            ExecSecurity desiredSecurity,
            ExecAsk desiredAsk,
            ExecSecurity desiredFallback,
            bool desiredAutoAllowSkills,
            string expectedField)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
                var initial = await store.GetSnapshotAsync();
                var current = V2File("**/where.exe");
                SetPolicy(
                    current,
                    currentSecurity,
                    currentAsk,
                    currentFallback,
                    currentAutoAllowSkills);
                Assert.NotNull(await store.ReplaceAsync(initial.Hash, current));
                var before = await store.GetSnapshotAsync();
                var desired = before.File;
                SetPolicy(
                    desired,
                    desiredSecurity,
                    desiredAsk,
                    desiredFallback,
                    desiredAutoAllowSkills);

                var cap = new SystemCapability(NullLogger.Instance);
                cap.SetApprovalsStore(store);
                var response = await cap.ExecuteAsync(new NodeInvokeRequest
                {
                    Id = "set-weaker",
                    Command = "system.execApprovals.set",
                    Args = JsonSerializer.SerializeToElement(
                        new { baseHash = before.Hash, file = desired },
                        ExecApprovalsStore.JsonOptions)
                });

                Assert.False(response.Ok);
                Assert.Contains(expectedField, response.Error, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("less restrictive", response.Error, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task ExecApprovalsSet_AllowsMoreRestrictivePolicy()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
                var initial = await store.GetSnapshotAsync();
                var current = V2File("**/where.exe");
                SetPolicy(
                    current,
                    ExecSecurity.Allowlist,
                    ExecAsk.OnMiss,
                    ExecSecurity.Allowlist,
                    currentAutoAllowSkills: true);
                Assert.NotNull(await store.ReplaceAsync(initial.Hash, current));
                var before = await store.GetSnapshotAsync();
                var desired = before.File;
                SetPolicy(
                    desired,
                    ExecSecurity.Deny,
                    ExecAsk.Always,
                    ExecSecurity.Deny,
                    currentAutoAllowSkills: false);

                var cap = new SystemCapability(NullLogger.Instance);
                cap.SetApprovalsStore(store);
                var response = await cap.ExecuteAsync(new NodeInvokeRequest
                {
                    Id = "set-tighter",
                    Command = "system.execApprovals.set",
                    Args = JsonSerializer.SerializeToElement(
                        new { baseHash = before.Hash, file = desired },
                        ExecApprovalsStore.JsonOptions)
                });

                Assert.True(response.Ok);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }

            [Fact]
            public async Task ExecApprovalsSet_PreservesExistingFullWhileTighteningAsk()
            {
                var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
                    var initial = await store.GetSnapshotAsync();
                    var current = V2File("**/where.exe");
                    SetPolicy(
                        current,
                        ExecSecurity.Full,
                        ExecAsk.OnMiss,
                        ExecSecurity.Full,
                        currentAutoAllowSkills: true);
                    Assert.NotNull(await store.ReplaceAsync(initial.Hash, current));
                    var before = await store.GetSnapshotAsync();
                    var desired = before.File;
                    SetPolicy(
                        desired,
                        ExecSecurity.Full,
                        ExecAsk.Always,
                        ExecSecurity.Full,
                        currentAutoAllowSkills: false);

                    var cap = new SystemCapability(NullLogger.Instance);
                    cap.SetApprovalsStore(store);
                    var response = await cap.ExecuteAsync(new NodeInvokeRequest
                    {
                        Id = "set-preserve-full",
                        Command = "system.execApprovals.set",
                        Args = JsonSerializer.SerializeToElement(
                            new { baseHash = before.Hash, file = desired },
                            ExecApprovalsStore.JsonOptions)
                    });

                    Assert.True(response.Ok);
                }
                finally
                {
                    Directory.Delete(tempDir, true);
                }
            }

            [Theory]
            [InlineData("defaults", "security", -1)]
            [InlineData("defaults", "ask", 99)]
            [InlineData("defaults", "askFallback", 99)]
            [InlineData("wildcard", "security", -1)]
            [InlineData("wildcard", "ask", 99)]
            [InlineData("wildcard", "askFallback", 99)]
            [InlineData("agent", "security", -1)]
            [InlineData("agent", "ask", 99)]
            [InlineData("agent", "askFallback", 99)]
            public async Task ExecApprovalsSet_RejectsNumericEnumValues(
                string scope,
                string field,
                int value)
            {
                var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    var store = new ExecApprovalsStore(tempDir, NullLogger.Instance, stateDirOverride: tempDir);
                    var before = await store.GetSnapshotAsync();
                    var policy = $"\"{field}\":{value}";
                    var fileJson = scope switch
                    {
                        "defaults" =>
                            $"{{\"version\":1,\"defaults\":{{{policy}}},\"agents\":{{}}}}",
                        "wildcard" =>
                            $"{{\"version\":1,\"defaults\":{{}},\"agents\":{{\"*\":{{{policy}}}}}}}",
                        _ =>
                            $"{{\"version\":1,\"defaults\":{{}},\"agents\":{{\"main\":{{{policy}}}}}}}",
                    };
                    var argsJson =
                        $"{{\"baseHash\":\"{before.Hash}\",\"file\":{fileJson}}}";

                    var cap = new SystemCapability(NullLogger.Instance);
                    cap.SetApprovalsStore(store);
                    var response = await cap.ExecuteAsync(new NodeInvokeRequest
                    {
                        Id = "set-numeric-enum",
                        Command = "system.execApprovals.set",
                        Args = Parse(argsJson),
                    });

                    Assert.False(response.Ok);
                    Assert.Contains(
                        "Invalid exec approvals file",
                        response.Error,
                        StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    Directory.Delete(tempDir, true);
                }
            }

            private static ExecApprovalsFile V2File(string? pattern = null) => new()
    {
        Version = 1,
        Defaults = new ExecApprovalsDefaults
        {
            Security = ExecSecurity.Allowlist,
            Ask = ExecAsk.OnMiss,
            AskFallback = ExecSecurity.Deny,
            AutoAllowSkills = false,
        },
        Agents = new Dictionary<string, ExecApprovalsAgent>
        {
            ["main"] = new()
            {
                Security = ExecSecurity.Allowlist,
                Ask = ExecAsk.OnMiss,
                AskFallback = ExecSecurity.Deny,
                AutoAllowSkills = false,
                Allowlist = pattern is null
                    ? []
                    :
                    [
                        new ExecAllowlistEntry
                        {
                            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                            Pattern = pattern,
                        },
                    ],
            },
        },
    };

    private static void SetPolicy(
        ExecApprovalsFile file,
        ExecSecurity security,
        ExecAsk ask,
        ExecSecurity askFallback,
        bool currentAutoAllowSkills)
    {
        file.Defaults ??= new ExecApprovalsDefaults();
        file.Defaults.Security = security;
        file.Defaults.Ask = ask;
        file.Defaults.AskFallback = askFallback;
        file.Defaults.AutoAllowSkills = currentAutoAllowSkills;
        file.Agents ??= new Dictionary<string, ExecApprovalsAgent>();
        if (!file.Agents.TryGetValue("main", out var main))
        {
            main = new ExecApprovalsAgent();
            file.Agents["main"] = main;
        }
        main.Security = security;
        main.Ask = ask;
        main.AskFallback = askFallback;
        main.AutoAllowSkills = currentAutoAllowSkills;
    }
}

public class BrowserProxyCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task BrowserProxy_ForwardsToLocalControlPortWithBearerAuth()
    {
        var handler = new CapturingHandler("""{"ok":true,"url":"https://example.com"}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "secret-token",
            handler);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-1",
            Command = "browser.proxy",
            Args = Parse("""{"method":"POST","path":"/snapshot","query":{"format":"aria"},"profile":"openclaw","body":{"limit":1},"timeoutMs":5000}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://127.0.0.1:18791/snapshot?format=aria&profile=openclaw", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("secret-token", handler.LastRequest.Headers.Authorization?.Parameter);

        var payload = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(res.Payload));
        Assert.True(payload.TryGetProperty("result", out var result));
        Assert.True(result.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task BrowserProxy_UnverifiedControlListener_DoesNotSendBearerToken()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "secret-token",
            handler,
            authorizeEndpointAsync: (_, _) => Task.FromResult(false));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-blocked",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/snapshot"}""")
        });

        Assert.False(res.Ok);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task BrowserProxy_RemoteGatewayWithoutOverride_DoesNotSendTokenToLocalFallback()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "wss://gateway.example.com:18789",
            "secret-token",
            handler);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-remote-no-fallback",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/status"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("explicit browser-control port", res.Error);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task BrowserProxy_ControlPortOverride_TargetsConfiguredPort()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18790",
            "secret-token",
            handler,
            controlPortOverride: 18791);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-port-override",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/status"}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(handler.LastRequest);
        // Without the override the derived port would be 18790 + 2 = 18792; the override
        // pins it to the tunnelled browser-control port (a WSL2 gateway forwarded to
        // the Windows host) instead.
        Assert.Equal("http://127.0.0.1:18791/status", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task BrowserProxy_TunnelActive_NoOverride_TargetsTunnelLocalPortPlusTwo()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        // Managed SSH tunnel, gateway reached locally on 9000, browser-control on the
        // companion forward (tunnel local + 2). No override -> resolved from the active tunnel.
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:9000",
            "secret-token",
            handler,
            useSshTunnel: true,
            sshTunnelLocalPort: 9100);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-tunnel",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/status"}""")
        });

        Assert.True(res.Ok);
        Assert.Equal("http://127.0.0.1:9102/status", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task BrowserProxy_OverrideWins_OverActiveTunnel()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:9000",
            "secret-token",
            handler,
            controlPortOverride: 19000,
            useSshTunnel: true,
            sshTunnelLocalPort: 9100);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-override-tunnel",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/status"}""")
        });

        Assert.True(res.Ok);
        // Override pins the port regardless of the active tunnel.
        Assert.Equal("http://127.0.0.1:19000/status", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task BrowserProxy_ControlPortOverride_RealHttpRoundTripHitsOverridePort()
    {
        // Unlike the mock-handler tests above, this drives the real HttpClient end-to-end:
        // a genuine loopback HTTP server stands in for the browser-control host, and we assert
        // the override actually directs a real TCP/HTTP request to the configured port. The
        // gateway URL's port (18790) would derive control port 18792 — the wrong, unreachable
        // port in a port-remapping tunnel — so a successful round-trip proves the override.
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var hostPort = ((IPEndPoint)server.LocalEndpoint).Port;

        string? requestLine = null;
        string? authHeader = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var serverTask = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            var buffer = new byte[4096];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n"))
            {
                var n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }

            var headerLines = sb.ToString().Split("\r\n");
            requestLine = headerLines.Length > 0 ? headerLines[0] : null;
            foreach (var line in headerLines)
            {
                if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    authHeader = line["Authorization:".Length..].Trim();
            }

            const string body = "{\"ok\":true}";
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cts.Token);
            await stream.FlushAsync(cts.Token);
        }, cts.Token);

        try
        {
            var cap = new BrowserProxyCapability(
                NullLogger.Instance,
                "ws://127.0.0.1:18790",
                "shared-gateway-token",
                handler: null, // real HttpClient -> real socket
                controlPortOverride: hostPort);

            var res = await cap.ExecuteAsync(new NodeInvokeRequest
            {
                Id = "browser-real-roundtrip",
                Command = "browser.proxy",
                Args = Parse("""{"method":"GET","path":"/status"}""")
            });

            await serverTask;

            Assert.True(res.Ok, $"expected ok, got error: {res.Error}");
            Assert.Equal("GET /status HTTP/1.1", requestLine);
            Assert.NotNull(authHeader);
            // the per-gateway shared token reached the real host over the wire at the override port
            Assert.Contains("shared-gateway-token", authHeader!);
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task BrowserProxy_UnverifiedListener_DoesNotSendTheRequest()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "shared-gateway-token",
            handler,
            controlPortOverride: 18791,
            authorizeEndpointAsync: (_, _) => Task.FromResult(false));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-unverified-listener",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/tabs"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("could not be verified", res.Error);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task BrowserProxy_ControlPortOverrideOutOfRange_ReturnsError()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "secret-token",
            new CapturingHandler("""{"ok":true}"""),
            controlPortOverride: 70000);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-port-override-invalid",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/status"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("browser-control port is outside the valid TCP port range", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_RejectsAbsoluteUrlPath()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "secret-token",
            new CapturingHandler("""{"ok":true}"""));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-2",
            Command = "browser.proxy",
            Args = Parse("""{"path":"https://example.com"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("must be a local control path", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_ReturnsUnauthorizedAsAuthError()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "wrong-token",
            new CapturingHandler("Unauthorized", HttpStatusCode.Unauthorized));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-3",
            Command = "browser.proxy",
            Args = Parse("""{"path":"/"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("authentication", res.Error);
        Assert.Contains("Verify the gateway token saved in Settings", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_UnauthorizedWithoutTokenExplainsMissingSharedToken()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "",
            new CapturingHandler("Unauthorized", HttpStatusCode.Unauthorized));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-unauthenticated",
            Command = "browser.proxy",
            Args = Parse("""{"path":"/"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("unauthenticated request", res.Error);
        Assert.Contains("no gateway shared token saved", res.Error);
        Assert.Contains("Settings", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_RetriesUnauthorizedWithPasswordAuth()
    {
        var handler = new BrowserProxyAuthFallbackHandler();
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "browser-secret",
            handler);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-4",
            Command = "browser.proxy",
            Args = Parse("""{"method":"DELETE","path":"/tabs/1","body":{"reason":"test"}}""")
        });

        Assert.True(res.Ok);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization?.Scheme);
        Assert.Equal("Basic", handler.Requests[1].Headers.Authorization?.Scheme);
        Assert.Equal(
            Convert.ToBase64String(Encoding.UTF8.GetBytes(":browser-secret")),
            handler.Requests[1].Headers.Authorization?.Parameter);
        Assert.True(handler.Requests[1].Headers.TryGetValues("x-openclaw-password", out var passwordValues));
        Assert.Contains("browser-secret", passwordValues);
    }

    [Fact]
    public async Task BrowserProxy_UnreachableHostExplainsGatewayPlusTwoAndSshForward()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "browser-secret",
            new ThrowingBrowserProxyHandler());

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-5",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("127.0.0.1:18791", res.Error);
        Assert.Contains("gateway port + 2", res.Error);
        Assert.Contains("ssh -N -L 18791:127.0.0.1:<remote-gateway-port+2>", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_UnreachableHostUsesRemoteGatewayPortInSshGuidance()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:28789",
            "browser-secret",
            new ThrowingBrowserProxyHandler(),
            sshRemoteGatewayPort: 18789);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "browser-6",
            Command = "browser.proxy",
            Args = Parse("""{"method":"GET","path":"/"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("127.0.0.1:28791", res.Error);
        Assert.Contains("ssh -N -L 28791:127.0.0.1:18791", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_EmptyPath_ReturnsError()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "token",
            new CapturingHandler("""{"ok":true}"""));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "bp-empty-path",
            Command = "browser.proxy",
            Args = Parse("""{"path":""}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("path required", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_SlashlessPrependedPath_NormalizesWithLeadingSlash()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "token",
            handler);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "bp-no-leading-slash",
            Command = "browser.proxy",
            Args = Parse("""{"path":"snapshot"}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(handler.LastRequest);
        Assert.StartsWith("/snapshot", handler.LastRequest!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task BrowserProxy_DoubleSlashPath_ReturnsError()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "token",
            new CapturingHandler("""{"ok":true}"""));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "bp-double-slash",
            Command = "browser.proxy",
            Args = Parse("""{"path":"//evil.com/inject"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("local control path", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_GatewayPortAbove65533_ReturnsError()
    {
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:65534",   // control port would be 65536 — out of range
            "token",
            new CapturingHandler("""{"ok":true}"""));

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "bp-port-overflow",
            Command = "browser.proxy",
            Args = Parse("""{"path":"/"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("port", res.Error);
    }

    [Fact]
    public async Task BrowserProxy_QueryAndProfileAppendedToUri()
    {
        var handler = new CapturingHandler("""{"ok":true}""");
        var cap = new BrowserProxyCapability(
            NullLogger.Instance,
            "ws://127.0.0.1:18789",
            "token",
            handler);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "bp-query-profile",
            Command = "browser.proxy",
            Args = Parse("""{"path":"/tabs","query":{"active":"true"},"profile":"work"}""")
        });

        Assert.True(res.Ok);
        var requestUri = handler.LastRequest!.RequestUri!.ToString();
        Assert.Contains("active=true", requestUri);
        Assert.Contains("profile=work", requestUri);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task TicketedLoopbackTransport_ProcessProxyRouting_IsIsolated(
        bool useDefaultHandler, bool boardDocument, bool aliasHost)
    {
        var testHost = FindBrowserProxyTestHost();
        using var directory = new TempDirectory();
        var body = boardDocument ? "<!doctype html><p>synthetic board</p>" : "{\"ok\":true}";
        using var proxy = new LoopbackHttpResponder(
            "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        using var control = new LoopbackHttpResponder(Encoding.UTF8.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: {(boardDocument ? "text/html" : "application/json")}\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"));
        int proxyPort = proxy.Port;
        int controlPort = control.Port;
        int gatewayPort = controlPort - 2;

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(testHost);
        start.ArgumentList.Add(!boardDocument ? "--browser-proxy"
            : aliasHost ? "--board-document-alias" : "--board-document");
        start.ArgumentList.Add(gatewayPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(useDefaultHandler ? "default-handler" : "production");
        foreach (var variable in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
            "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            start.Environment.Remove(variable);
        start.Environment["HTTP_PROXY"] = $"http://127.0.0.1:{proxyPort}";
        start.Environment["ALL_PROXY"] = $"http://127.0.0.1:{proxyPort}";
        start.Environment["OPENCLAW_TRAY_DATA_DIR"] = directory.Combine("data");
        start.Environment["OPENCLAW_TRAY_APPDATA_DIR"] = directory.Combine("roaming");
        start.Environment["OPENCLAW_TRAY_LOCALAPPDATA_DIR"] = directory.Combine("local");
        Process? child = null;
        try
        {
            child = Process.Start(start);
            Assert.NotNull(child);
            Console.WriteLine(
                $"proxy-fixture pid={child.Id} start={child.StartTime.ToUniversalTime():O} " +
                $"exe={start.FileName} args={string.Join(" ", start.ArgumentList)} " +
                $"controlPort={controlPort} proxyPort={proxyPort} dataRoot={directory.Path}");
            var standardOutput = ReadToEndOnDedicatedThread(child.StandardOutput);
            var standardError = ReadToEndOnDedicatedThread(child.StandardError);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var output = await standardOutput;
            var error = await standardError;
            Assert.True(child.ExitCode == (useDefaultHandler ? 1 : 0),
                $"Proxy fixture exited {child.ExitCode}: {error}\n{output}\n" +
                $"proxy responder fault: {proxy.Fault}\ncontrol responder fault: {control.Fault}");
            Assert.Null(proxy.Fault);
            Assert.Null(control.Fault);
            Assert.Equal(useDefaultHandler ? 1 : 0, proxy.Connections);
            Assert.Equal(useDefaultHandler ? 0 : 1, control.Connections);
            if (boardDocument)
            {
                Assert.Contains("/__openclaw__/board/k/w/index.html?bt=synthetic-view-ticket",
                    useDefaultHandler ? proxy.LastRequest : control.LastRequest);
                if (!useDefaultHandler)
                {
                    Assert.Null(proxy.LastRequest);
                    Assert.Contains("<!doctype html><p>synthetic board</p>", output);
                    if (aliasHost)
                        Assert.Contains($"Host: app.localhost:{controlPort}\r\n", control.LastRequest);
                }
            }
        }
        finally
        {
            try
            {
                if (child is not null && !child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                child?.Dispose();
            }
        }
    }

    // Redirected process pipes are synchronous on Windows, so ReadToEndAsync would hold a pool
    // worker for the child's whole lifetime.
    private static Task<string> ReadToEndOnDedicatedThread(StreamReader reader) =>
        Task.Factory.StartNew(
            reader.ReadToEnd,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    /// <summary>
    /// Serves one canned HTTP response per loopback connection on a dedicated thread. The
    /// out-of-process client enforces its own deadline, so the responder must not depend on
    /// this test process's thread pool, which parallel tests can starve.
    /// </summary>
    private sealed class LoopbackHttpResponder : IDisposable
    {
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _response;
        private readonly Thread _thread;
        private TcpClient? _current;
        private int _connections;
        private string? _lastRequest;
        private Exception? _fault;
        private volatile bool _stopping;

        public LoopbackHttpResponder(byte[] response)
        {
            _response = response;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(Serve) { IsBackground = true, Name = $"loopback-http-{Port}" };
            _thread.Start();
        }

        public int Port { get; }
        public int Connections => Volatile.Read(ref _connections);
        public string? LastRequest => Volatile.Read(ref _lastRequest);
        public Exception? Fault => Volatile.Read(ref _fault);

        private void Serve()
        {
            try
            {
                while (true)
                {
                    using TcpClient accepted = _listener.AcceptTcpClient();
                    Volatile.Write(ref _current, accepted);
                    Interlocked.Increment(ref _connections);
                    using NetworkStream stream = accepted.GetStream();
                    var buffer = new byte[4096];
                    var read = stream.Read(buffer);
                    Volatile.Write(ref _lastRequest, Encoding.UTF8.GetString(buffer, 0, read));
                    stream.Write(_response);
                }
            }
            catch (Exception) when (_stopping)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _fault, ex);
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Stop();
            Volatile.Read(ref _current)?.Dispose();
            _thread.Join(StopTimeout);
        }
    }

    private static string FindBrowserProxyTestHost()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "openclaw-windows-node.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var configuration = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        Assert.False(string.IsNullOrWhiteSpace(configuration));
        var host = Path.Combine(root.FullName, "tests", "OpenClaw.Shared.TestHost",
            "bin", configuration, "net10.0", "OpenClaw.Shared.TestHost.dll");
        Assert.True(File.Exists(host), $"Browser proxy test host was not built: {host}");
        return host;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _response;
        private readonly HttpStatusCode _statusCode;

        public HttpRequestMessage? LastRequest { get; private set; }

        public CapturingHandler(string response, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _response = response;
            _statusCode = statusCode;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_response)
            });
        }
    }

    private sealed class BrowserProxyAuthFallbackHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var hasPasswordHeader =
                request.Headers.TryGetValues("x-openclaw-password", out var passwordValues) &&
                passwordValues.Contains("browser-secret");
            var isBasic = request.Headers.Authorization?.Scheme == "Basic";
            var status = hasPasswordHeader && isBasic ? HttpStatusCode.OK : HttpStatusCode.Unauthorized;
            var response = status == HttpStatusCode.OK ? """{"ok":true}""" : "Unauthorized";

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(response)
            });
        }
    }

    private sealed class ThrowingBrowserProxyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }
}

public class CanvasCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_AllCanvasCommands()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("canvas.present"));
        Assert.True(cap.CanHandle("canvas.hide"));
        Assert.True(cap.CanHandle("canvas.navigate"));
        Assert.True(cap.CanHandle("canvas.eval"));
        Assert.True(cap.CanHandle("canvas.snapshot"));
        Assert.True(cap.CanHandle("canvas.a2ui.push"));
        Assert.True(cap.CanHandle("canvas.a2ui.pushJSONL"));
        Assert.True(cap.CanHandle("canvas.a2ui.reset"));
        Assert.True(cap.CanHandle("canvas.a2ui.dump"));
        Assert.True(cap.CanHandle("canvas.caps"));
        Assert.False(cap.CanHandle("canvas.unknown"));
        Assert.Equal("canvas", cap.Category);
    }

    [Fact]
    public async Task Present_RaisesEvent_WithArgs()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        CanvasPresentArgs? received = null;
        cap.PresentRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "c1",
            Command = "canvas.present",
            Args = Parse("""{"url":"https://example.com","width":1024,"height":768,"title":"Test","alwaysOnTop":true}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal("https://example.com", received!.Url);
        Assert.Equal(1024, received.Width);
        Assert.Equal(768, received.Height);
        Assert.Equal("Test", received.Title);
        Assert.True(received.AlwaysOnTop);
    }

    [Fact]
    public async Task Present_UsesDefaults_WhenArgsMissing()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        CanvasPresentArgs? received = null;
        cap.PresentRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "c2",
            Command = "canvas.present",
            Args = Parse("""{}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Equal(800, received!.Width);
        Assert.Equal(600, received.Height);
        Assert.Equal("Canvas", received.Title);
        Assert.False(received.AlwaysOnTop);
    }

    [Fact]
    public async Task Hide_RaisesEvent()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        bool hideRaised = false;
        cap.HideRequested += (s, e) => hideRaised = true;

        var req = new NodeInvokeRequest { Id = "c3", Command = "canvas.hide", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.True(hideRaised);
    }

    [Fact]
    public async Task Navigate_ReturnsError_WhenUrlMissing()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c4", Command = "canvas.navigate", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("url", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Eval_AcceptsJavaScriptParam()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        string? evaledScript = null;
        cap.EvalRequested += (script) =>
        {
            evaledScript = script;
            return Task.FromResult("42");
        };

        var req = new NodeInvokeRequest
        {
            Id = "c5",
            Command = "canvas.eval",
            Args = Parse("""{"javaScript":"document.title"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Equal("document.title", evaledScript);
    }

    [Fact]
    public async Task Eval_ReturnsError_WhenNoScript()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c6", Command = "canvas.eval", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("script", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Eval_ReturnsError_WhenNoHandler()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "c7",
            Command = "canvas.eval",
            Args = Parse("""{"script":"test"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Snapshot_ReturnsError_WhenNoHandler()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c8", Command = "canvas.snapshot", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A2UIPush_ReturnsError_WhenNoJsonl()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c9", Command = "canvas.a2ui.push", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("jsonl", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A2UIPush_RaisesEvent_WithJsonl()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        CanvasA2UIArgs? received = null;
        cap.A2UIPushRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "c10",
            Command = "canvas.a2ui.push",
            Args = Parse("""{"jsonl":"{\"type\":\"text\"}"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Contains("text", received!.Jsonl);
    }

    [Fact]
    public async Task A2UIPushJSONL_RaisesSameEventAsPush()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        CanvasA2UIArgs? received = null;
        cap.A2UIPushRequested += (s, a) => received = a;

        var req = new NodeInvokeRequest
        {
            Id = "c10b",
            Command = "canvas.a2ui.pushJSONL",
            Args = Parse("""{"jsonl":"{\"type\":\"text\",\"value\":\"legacy\"}"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Contains("legacy", received!.Jsonl);
    }

    [Fact]
    public async Task A2UIReset_RaisesEvent()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        bool resetRaised = false;
        cap.A2UIResetRequested += (s, e) => resetRaised = true;

        var req = new NodeInvokeRequest { Id = "c11", Command = "canvas.a2ui.reset", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.True(resetRaised);
    }

    [Fact]
    public async Task Navigate_InvokesHandler_WithCanonicalUrl()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        string? handlerSawUrl = null;
        cap.NavigateRequested += url =>
        {
            handlerSawUrl = url;
            return Task.FromResult("browser");
        };

        var req = new NodeInvokeRequest
        {
            Id = "c12",
            Command = "canvas.navigate",
            Args = Parse("""{"url":"https://example.com/page"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Equal("https://example.com/page", handlerSawUrl);
    }

    [Fact]
    public async Task Navigate_ResponseIncludesOpenerAndCanonicalUrl()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.NavigateRequested += _ => Task.FromResult("browser");

        var req = new NodeInvokeRequest
        {
            Id = "c12b",
            Command = "canvas.navigate",
            // Mixed-case scheme/host should be canonicalized to lowercase before
            // the agent sees the response.
            Args = Parse("""{"url":"HTTPS://Example.COM/Path"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"opener\":\"browser\"", json);
        Assert.Contains("\"navigated\":true", json);
        // Scheme and host lowercased; path preserved.
        Assert.Contains("\"url\":\"https://example.com/Path\"", json);
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("unsupported_in_canvas")]
    public async Task Navigate_NotOpenedByHandler_ReturnsNotNavigated(string opener)
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.NavigateRequested += _ => Task.FromResult(opener);

        var req = new NodeInvokeRequest
        {
            Id = "c12b-denied",
            Command = "canvas.navigate",
            Args = Parse("""{"url":"http://127.0.0.1:9/"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        Assert.Contains($"\"opener\":\"{opener}\"", json);
        Assert.Contains("\"navigated\":false", json);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-settings:network")]
    [InlineData("/relative/path")]
    [InlineData("https://attacker@evil.example.com/")]
    public async Task Navigate_RejectsUnsafeUrls_WithoutInvokingHandler(string url)
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        bool handlerCalled = false;
        cap.NavigateRequested += _ =>
        {
            handlerCalled = true;
            return Task.FromResult("browser");
        };

        var req = new NodeInvokeRequest
        {
            Id = "c12c",
            Command = "canvas.navigate",
            Args = Parse($$"""{"url":{{System.Text.Json.JsonSerializer.Serialize(url)}}}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.False(handlerCalled);
        Assert.Contains("Invalid url", res.Error);
    }

    [Fact]
    public async Task Navigate_NoHandler_ReturnsError()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        // No NavigateRequested subscription — agent should be told honestly.

        var req = new NodeInvokeRequest
        {
            Id = "c12d",
            Command = "canvas.navigate",
            Args = Parse("""{"url":"https://example.com/"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("CANVAS_NOT_AVAILABLE", res.Error);
    }

    [Fact]
    public async Task Navigate_HandlerThrows_SurfacesAsError()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.NavigateRequested += _ => throw new InvalidOperationException("browser refused");

        var req = new NodeInvokeRequest
        {
            Id = "c12e",
            Command = "canvas.navigate",
            Args = Parse("""{"url":"https://example.com/"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Navigate failed", res.Error);
        Assert.DoesNotContain("browser refused", res.Error);
    }

    [Fact]
    public async Task Eval_ReturnsError_WhenHandlerThrows()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.EvalRequested += (script) => throw new InvalidOperationException("WebView2 not ready");

        var req = new NodeInvokeRequest
        {
            Id = "c13",
            Command = "canvas.eval",
            Args = Parse("""{"script":"document.title"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Eval failed", res.Error);
        Assert.DoesNotContain("WebView2 not ready", res.Error);
    }

    [Fact]
    public async Task Snapshot_CallsHandler_WithArgs()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        CanvasSnapshotArgs? receivedArgs = null;
        cap.SnapshotRequested += (args) =>
        {
            receivedArgs = args;
            return Task.FromResult("base64data");
        };

        var req = new NodeInvokeRequest
        {
            Id = "c14",
            Command = "canvas.snapshot",
            Args = Parse("""{"format":"jpeg","maxWidth":800,"quality":70}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal("jpeg", receivedArgs!.Format);
        Assert.Equal(800, receivedArgs.MaxWidth);
        Assert.Equal(70, receivedArgs.Quality);
    }

    [Fact]
    public async Task Snapshot_ReturnsError_WhenHandlerThrows()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.SnapshotRequested += (args) => throw new InvalidOperationException("Canvas not visible");

        var req = new NodeInvokeRequest { Id = "c15", Command = "canvas.snapshot", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Snapshot failed", res.Error);
        Assert.DoesNotContain("Canvas not visible", res.Error);
    }

    [Fact]
    public async Task A2UIPush_WithJsonlPath_ReadsFile()
    {
        var cap = new CanvasCapability(NullLogger.Instance,
            async (path, _, stop) => await File.ReadAllBytesAsync(path, stop));
        CanvasA2UIArgs? received = null;
        cap.A2UIPushRequested += (s, a) => received = a;

        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, """{"type":"text","value":"hello"}""");
            var req = new NodeInvokeRequest
            {
                Id = "c16",
                Command = "canvas.a2ui.push",
                Args = Parse($$$"""{"jsonlPath":"{{{tmpFile.Replace("\\", "\\\\")}}}"}""")
            };
            var res = await cap.ExecuteAsync(req);
            Assert.True(res.Ok);
            Assert.NotNull(received);
            Assert.Contains("hello", received!.Jsonl);
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task A2UIPush_WithMissingJsonlPath_ReturnsError()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        // Use a path within the temp directory so path validation passes
        var missingFile = Path.Combine(Path.GetTempPath(), $"nonexistent-{Guid.NewGuid():N}.jsonl");
        var req = new NodeInvokeRequest
        {
            Id = "c17",
            Command = "canvas.a2ui.push",
            Args = Parse($"{{\"jsonlPath\":\"{missingFile.Replace("\\", "\\\\")}\"}}") 
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Failed to read jsonlPath", res.Error);
    }
    
    [Fact]
    public async Task A2UIPush_WithJsonlPathOutsideTempDir_ReturnsError()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest
        {
            Id = "c18",
            Command = "canvas.a2ui.push",
            Args = Parse("""{"jsonlPath":"C:\\Windows\\System32\\config\\SAM"}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Failed to read jsonlPath", res.Error);
    }
    
    [Fact]
    public async Task A2UIPush_WithJsonlPathTraversal_ReturnsError()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        // Path traversal attempt to escape temp directory
        var traversalPath = Path.Combine(Path.GetTempPath(), "..", "..", "Windows", "System32", "config", "SAM");
        var req = new NodeInvokeRequest
        {
            Id = "c19",
            Command = "canvas.a2ui.push",
            Args = Parse($"{{\"jsonlPath\":\"{traversalPath.Replace("\\", "\\\\")}\"}}")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Failed to read jsonlPath", res.Error);
    }

    [Fact]
    public async Task A2UIDump_ReturnsError_WhenNoCanvasOpen()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c20", Command = "canvas.a2ui.dump", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("CANVAS_NOT_OPEN", res.Error);
    }

    [Fact]
    public async Task A2UIDump_CallsHandler_AndReturnsParsedPayload()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.A2UIDumpRequested += () => Task.FromResult("""{"surfaceId":"main","root":"r1","components":[],"dataModel":{}}""");

        var req = new NodeInvokeRequest { Id = "c21", Command = "canvas.a2ui.dump", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        // Payload is a parsed object (JsonElement), not a quoted string — verify by re-serializing.
        var json = JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"surfaceId\":\"main\"", json);
        Assert.Contains("\"root\":\"r1\"", json);
    }

    [Fact]
    public async Task A2UIDump_ReturnsError_WhenHandlerThrows()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.A2UIDumpRequested += () => throw new InvalidOperationException("dispatcher gone");

        var req = new NodeInvokeRequest { Id = "c22", Command = "canvas.a2ui.dump", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("CANVAS_DUMP_FAILED", res.Error);
        Assert.DoesNotContain("dispatcher gone", res.Error);
    }

    [Fact]
    public async Task Caps_ReturnsDefault_WhenNoHandler()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "c23", Command = "canvas.caps", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        var json = JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"renderer\":\"none\"", json);
        Assert.Contains("\"eval\":false", json);
        Assert.Contains("\"snapshot\":false", json);
    }

    [Fact]
    public async Task Caps_CallsHandler_AndReturnsParsedPayload()
    {
        var cap = new CanvasCapability(NullLogger.Instance);
        cap.CapsRequested += () => Task.FromResult("""{"renderer":"native","eval":false,"snapshot":true,"a2ui":{"version":"0.8","introspect":true}}""");

        var req = new NodeInvokeRequest { Id = "c24", Command = "canvas.caps", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        var json = JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"renderer\":\"native\"", json);
        Assert.Contains("\"introspect\":true", json);
    }
}

public class DeviceCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private class FakeDeviceStatusProvider : IDeviceStatusProvider
    {
        public bool ThrowOnBattery { get; set; }

        public object GetOsInfo() => new
        {
            version = "10.0.99999",
            architecture = "X64",
            machineName = "TEST-PC",
            uptimeSeconds = 3600L
        };

        public Task<object> GetCpuInfoAsync() => Task.FromResult<object>(new
        {
            name = "Test CPU",
            logicalProcessors = 8,
            usagePercent = (double?)42.0
        });

        public object GetMemoryInfo() => new
        {
            totalBytes = 16L * 1024 * 1024 * 1024,
            availableBytes = 8L * 1024 * 1024 * 1024,
            usagePercent = 50.0
        };

        public object GetDiskInfo() => new
        {
            drives = new[]
            {
                new
                {
                    name = "C:\\",
                    label = "OS",
                    totalBytes = 500L * 1024 * 1024 * 1024,
                    freeBytes = 250L * 1024 * 1024 * 1024,
                    usagePercent = 50.0,
                    format = "NTFS"
                }
            }
        };

        public object GetBatteryInfo() => ThrowOnBattery
            ? throw new Exception("No battery hardware")
            : new
            {
                present = true,
                chargePercent = (int?)85,
                isCharging = false,
                estimatedMinutesRemaining = (int?)120
            };

        public void Dispose() { }
    }

    private static DeviceCapability CreateCapability(FakeDeviceStatusProvider? provider = null)
    {
        return new DeviceCapability(NullLogger.Instance, provider ?? new FakeDeviceStatusProvider());
    }

    private static JsonElement GetPayload(NodeInvokeResponse res)
    {
        return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(res.Payload));
    }

    [Fact]
    public void CanHandle_DeviceStatus()
    {
        var cap = CreateCapability();
        Assert.True(cap.CanHandle("device.status"));
    }

    [Fact]
    public void CanHandle_UnknownCommand()
    {
        var cap = CreateCapability();
        Assert.False(cap.CanHandle("device.unknown"));
    }

    [Fact]
    public void Category_IsDevice()
    {
        var cap = CreateCapability();
        Assert.Equal("device", cap.Category);
    }

    [Fact]
    public async Task Status_ReturnsAllSections_WhenNoFilter()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest { Id = "t1", Command = "device.status", Args = Parse("""{}""") };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("collectedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("os").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("cpu").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("memory").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("disk").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("battery").ValueKind);
    }

    [Fact]
    public async Task Status_ReturnsOnlyRequested_WhenFiltered()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t2",
            Command = "device.status",
            Args = Parse("""{"sections":["os","disk"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("collectedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("os").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("disk").ValueKind);
        // cpu, memory should NOT be present
        Assert.False(payload.TryGetProperty("cpu", out _));
        Assert.False(payload.TryGetProperty("memory", out _));
        // battery always present for legacy compat (fallback stub when not requested)
        var battery = payload.GetProperty("battery");
        Assert.Equal("unknown", battery.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Status_RejectsUnknownSections()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t3",
            Command = "device.status",
            Args = Parse("""{"sections":["os","bogus"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.False(res.Ok);
        Assert.Contains("bogus", res.Error);
        Assert.Contains("Valid:", res.Error);
    }

    [Fact]
    public async Task Status_OsSection_HasExpectedFields()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t4",
            Command = "device.status",
            Args = Parse("""{"sections":["os"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var os = GetPayload(res).GetProperty("os");
        Assert.Equal("10.0.99999", os.GetProperty("version").GetString());
        Assert.Equal("X64", os.GetProperty("architecture").GetString());
        Assert.Equal("TEST-PC", os.GetProperty("machineName").GetString());
        Assert.Equal(3600, os.GetProperty("uptimeSeconds").GetInt64());
    }

    [Fact]
    public async Task Status_DiskSection_HasDrives()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t5",
            Command = "device.status",
            Args = Parse("""{"sections":["disk"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var disk = GetPayload(res).GetProperty("disk");
        var drives = disk.GetProperty("drives");
        Assert.Equal(JsonValueKind.Array, drives.ValueKind);
        Assert.True(drives.GetArrayLength() > 0);
        var firstDrive = drives[0];
        Assert.True(firstDrive.GetProperty("totalBytes").GetInt64() > 0);
        Assert.Equal("NTFS", firstDrive.GetProperty("format").GetString());
    }

    [Fact]
    public async Task Status_MemorySection_HasUsage()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t6",
            Command = "device.status",
            Args = Parse("""{"sections":["memory"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var mem = GetPayload(res).GetProperty("memory");
        Assert.True(mem.GetProperty("totalBytes").GetInt64() > 0);
        var usage = mem.GetProperty("usagePercent").GetDouble();
        Assert.InRange(usage, 0, 100);
    }

    [Fact]
    public async Task Status_BatterySection_GracefulOnFailure()
    {
        var provider = new FakeDeviceStatusProvider { ThrowOnBattery = true };
        var cap = CreateCapability(provider);
        var req = new NodeInvokeRequest
        {
            Id = "t7",
            Command = "device.status",
            Args = Parse("""{"sections":["battery"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        // Command should succeed - battery section has error + legacy fields
        Assert.True(res.Ok);
        var battery = GetPayload(res).GetProperty("battery");
        Assert.NotEqual(JsonValueKind.Undefined, battery.GetProperty("error").ValueKind);
        Assert.Equal("collection failed", battery.GetProperty("error").GetString());
        // Legacy fields must still be present for backward compat
        Assert.True(battery.TryGetProperty("level", out _), "battery.level missing on failure path");
        Assert.Equal("unknown", battery.GetProperty("state").GetString());
        Assert.True(battery.TryGetProperty("lowPowerModeEnabled", out _), "battery.lowPowerModeEnabled missing on failure path");
    }

    [Fact]
    public async Task Status_EmptySectionsArray_ReturnsAll()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "t8",
            Command = "device.status",
            Args = Parse("""{"sections":[]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("os").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("cpu").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("memory").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("disk").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("battery").ValueKind);
    }

    [Fact]
    public async Task Status_HasCollectedAtTimestamp()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest { Id = "t9", Command = "device.status", Args = Parse("""{}""") };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var collectedAt = GetPayload(res).GetProperty("collectedAt").GetString();
        Assert.NotNull(collectedAt);
        // Verify it's valid ISO 8601
        Assert.True(DateTimeOffset.TryParse(collectedAt, out var dto));
        // Should be recent (within last 10 seconds)
        Assert.InRange(dto, DateTimeOffset.UtcNow.AddSeconds(-10), DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task DeviceInfo_StillWorks()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest { Id = "di", Command = "device.info", Args = Parse("""{}""") };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("deviceName").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("systemName").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("appVersion").GetString()));
    }

    [Fact]
    public async Task DeviceUnknownCommand_ReturnsError()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest { Id = "d3", Command = "device.unknown", Args = Parse("""{}""") };

        var res = await cap.ExecuteAsync(req);

        Assert.False(res.Ok);
        Assert.Contains("Unknown command", res.Error);
    }

    [Fact]
    public async Task Status_Default_ContainsLegacyFields()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest { Id = "leg1", Command = "device.status", Args = Parse("""{}""") };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);

        // Legacy battery fields — must be present even when provider returns new shape
        var battery = payload.GetProperty("battery");
        Assert.NotEqual(JsonValueKind.Undefined, battery.ValueKind);
        // Old contract fields: level, state, lowPowerModeEnabled
        Assert.True(battery.TryGetProperty("level", out _), "battery.level missing");
        Assert.True(battery.TryGetProperty("state", out _), "battery.state missing");
        Assert.True(battery.TryGetProperty("lowPowerModeEnabled", out _), "battery.lowPowerModeEnabled missing");
        // New fields also present
        Assert.True(battery.TryGetProperty("present", out _), "battery.present missing");
        Assert.True(battery.TryGetProperty("chargePercent", out _), "battery.chargePercent missing");

        // Legacy thermal
        var thermal = payload.GetProperty("thermal");
        Assert.Equal("nominal", thermal.GetProperty("state").GetString());

        // Legacy storage
        var storage = payload.GetProperty("storage");
        Assert.NotEqual(JsonValueKind.Undefined, storage.ValueKind);

        // Legacy network
        var network = payload.GetProperty("network");
        Assert.NotEqual(JsonValueKind.Undefined, network.ValueKind);

        // Legacy top-level uptimeSeconds
        var uptime = payload.GetProperty("uptimeSeconds").GetDouble();
        Assert.True(uptime >= 0);
    }

    [Fact]
    public async Task Status_Filtered_StillContainsLegacyFields()
    {
        var cap = CreateCapability();
        var req = new NodeInvokeRequest
        {
            Id = "leg2",
            Command = "device.status",
            Args = Parse("""{"sections":["os","disk"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var payload = GetPayload(res);

        // Requested sections present
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("os").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("disk").ValueKind);

        // Legacy fields always present regardless of sections filter
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("battery").ValueKind);
        Assert.Equal("nominal", payload.GetProperty("thermal").GetProperty("state").GetString());
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("storage").ValueKind);
        Assert.NotEqual(JsonValueKind.Undefined, payload.GetProperty("network").ValueKind);
        Assert.True(payload.GetProperty("uptimeSeconds").GetDouble() >= 0);
    }

    [Fact]
    public async Task Status_LazyDiskProvider_DoesNotCrashCommand()
    {
        // A provider whose GetDiskInfo returns a lazy enumerable that throws
        // during enumeration. SafeCollect catches synchronous throws; the lazy
        // throw happens during serialization. This test verifies the command
        // still completes (Success wraps the result; serialization is the
        // caller's concern). The real DeviceStatusProvider materializes with
        // .ToArray() to prevent this scenario.
        var provider = new LazyThrowingDiskProvider();
        var cap = new DeviceCapability(NullLogger.Instance, provider);
        var req = new NodeInvokeRequest
        {
            Id = "lazy1",
            Command = "device.status",
            Args = Parse("""{"sections":["disk"]}""")
        };

        var res = await cap.ExecuteAsync(req);

        // Command itself succeeds — the lazy enumerable hasn't been iterated yet.
        // This confirms SafeCollect doesn't mask the issue; materialization in
        // the provider (.ToArray()) is what actually prevents serialization failures.
        Assert.True(res.Ok);
    }

    [Fact]
    public async Task Status_ProviderDisposal_GetCpuInfoStillSafe()
    {
        var provider = new FakeDeviceStatusProvider();
        var cap = new DeviceCapability(NullLogger.Instance, provider);

        // Dispose the provider before calling
        provider.Dispose();

        // GetCpuInfoAsync should still return data (fake doesn't depend on timer)
        var req = new NodeInvokeRequest { Id = "disp1", Command = "device.status", Args = Parse("""{"sections":["cpu"]}""") };
        var res = await cap.ExecuteAsync(req);

        Assert.True(res.Ok);
        var cpu = GetPayload(res).GetProperty("cpu");
        Assert.Equal(8, cpu.GetProperty("logicalProcessors").GetInt32());
    }

    private class LazyThrowingDiskProvider : IDeviceStatusProvider
    {
        public object GetOsInfo() => new { version = "10.0", architecture = "X64", machineName = "TEST", uptimeSeconds = 0L };
        public Task<object> GetCpuInfoAsync() => Task.FromResult<object>(new { name = "CPU", logicalProcessors = 1, usagePercent = (double?)null });
        public object GetMemoryInfo() => new { totalBytes = 0L, availableBytes = 0L, usagePercent = 0.0 };
        public object GetDiskInfo()
        {
            // Returns a lazy enumerable that throws during enumeration/serialization,
            // not at construction time — simulates a drive that becomes unavailable
            // after the provider method returns but before JSON serialization.
            IEnumerable<object> LazyDrives()
            {
                throw new IOException("Simulated lazy disk enumeration failure");
            }
            return new { drives = LazyDrives() };
        }
        public object GetBatteryInfo() => new { present = false, chargePercent = (int?)null, isCharging = false, estimatedMinutesRemaining = (int?)null };
        public void Dispose() { }
    }
}

public class ScreenCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_ScreenCommands()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("screen.snapshot"));
        Assert.True(cap.CanHandle("screen.record"));
        Assert.False(cap.CanHandle("screen.capture"));
        Assert.False(cap.CanHandle("screen.list"));
        Assert.False(cap.CanHandle("screen.record.start"));
        Assert.False(cap.CanHandle("screen.record.stop"));
        Assert.Equal("screen", cap.Category);
    }

    [Fact]
    public async Task Capture_ReturnsError_WhenNoHandler()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "s1", Command = "screen.snapshot", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Capture_CallsHandler_WithArgs()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenCaptureArgs? receivedArgs = null;
        cap.CaptureRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new ScreenCaptureResult { Format = "png", Width = 1920, Height = 1080, Base64 = "abc" });
        };

        var req = new NodeInvokeRequest
        {
            Id = "s2",
            Command = "screen.snapshot",
            Args = Parse("""{"format":"jpeg","maxWidth":800,"quality":50,"screenIndex":1}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal("jpeg", receivedArgs!.Format);
        Assert.Equal(800, receivedArgs.MaxWidth);
        Assert.Equal(50, receivedArgs.Quality);
        Assert.Equal(1, receivedArgs.MonitorIndex);
    }

    [Fact]
    public async Task Capture_ReturnsError_WhenHandlerThrows()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        cap.CaptureRequested += (args, _) => throw new InvalidOperationException("Display access denied");

        var req = new NodeInvokeRequest { Id = "s5", Command = "screen.snapshot", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Capture failed", res.Error);
    }

    [Fact]
    public async Task Capture_ResponseIncludesDataUri()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        cap.CaptureRequested += (args, _) => Task.FromResult(new ScreenCaptureResult
        {
            Format = "png",
            Width = 1920,
            Height = 1080,
            Base64 = "abc123"
        });

        var req = new NodeInvokeRequest { Id = "s7", Command = "screen.snapshot", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("image", out var imageEl));
        Assert.StartsWith("data:image/png;base64,", imageEl.GetString());
        Assert.Contains("abc123", imageEl.GetString());
    }

    [Fact]
    public async Task Capture_ClampsExtremeValues_ToSafeBounds()
    {
        // CR-007: oversized/negative caller values must be clamped before any
        // downstream allocation (back-buffer sizes, image encoder buffers).
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenCaptureArgs? received = null;
        cap.CaptureRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new ScreenCaptureResult { Format = "png", Width = 0, Height = 0, Base64 = "" });
        };

        var req = new NodeInvokeRequest
        {
            Id = "clamp",
            Command = "screen.snapshot",
            Args = Parse("""{"maxWidth":99999,"quality":500,"screenIndex":-3}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.True(received!.MaxWidth <= 7680, $"maxWidth not clamped: {received.MaxWidth}");
        Assert.InRange(received.Quality, 1, 100);
        Assert.True(received.MonitorIndex >= 0, $"screenIndex not clamped: {received.MonitorIndex}");
    }

    [Fact]
    public async Task Capture_UsesMonitorAlias_ForScreenIndex()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenCaptureArgs? receivedArgs = null;
        cap.CaptureRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new ScreenCaptureResult { Format = "png", Width = 1920, Height = 1080, Base64 = "" });
        };

        // "monitor" is an alias for "screenIndex"
        var req = new NodeInvokeRequest
        {
            Id = "s8",
            Command = "screen.snapshot",
            Args = Parse("""{"monitor":2}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal(2, receivedArgs!.MonitorIndex);
    }

    [Fact]
    public async Task Capture_RejectsUnsupportedFormat()
    {
        // Reject before the capture handler runs so a caller-supplied format
        // cannot reach the data URI MIME type.
        var cap = new ScreenCapability(NullLogger.Instance);
        var handlerCalled = false;
        cap.CaptureRequested += (_, _) =>
        {
            handlerCalled = true;
            return Task.FromResult(new ScreenCaptureResult { Format = "png", Base64 = "x" });
        };

        var req = new NodeInvokeRequest
        {
            Id = "sfmt1",
            Command = "screen.snapshot",
            Args = Parse("""{"format":"svg+xml"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.False(handlerCalled);
        Assert.Contains("Unsupported screen snapshot format", res.Error);
    }

    [Fact]
    public async Task Capture_NormalizesJpgToJpeg()
    {
        // Normalize the alias before invoking the capture handler.
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenCaptureArgs? received = null;
        cap.CaptureRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new ScreenCaptureResult { Format = args.Format, Width = 10, Height = 10, Base64 = "data" });
        };

        var req = new NodeInvokeRequest
        {
            Id = "sfmt2",
            Command = "screen.snapshot",
            Args = Parse("""{"format":"jpg"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal("jpeg", received!.Format);

        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("jpeg", root.GetProperty("format").GetString());
        Assert.StartsWith("data:image/jpeg;base64,", root.GetProperty("image").GetString());
    }

    [Fact]
    public async Task Capture_DataUri_IgnoresHandlerEchoedFormat()
    {
        // The response MIME type comes from the validated request format.
        var cap = new ScreenCapability(NullLogger.Instance);
        cap.CaptureRequested += (_, _) => Task.FromResult(new ScreenCaptureResult
        {
            Format = "svg+xml\";base64,evil",
            Width = 1,
            Height = 1,
            Base64 = "abc123"
        });

        var req = new NodeInvokeRequest
        {
            Id = "sfmt3",
            Command = "screen.snapshot",
            Args = Parse("""{"format":"png"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("png", root.GetProperty("format").GetString());
        Assert.Equal("data:image/png;base64,abc123", root.GetProperty("image").GetString());
    }

    [Fact]
    public void TryNormalizeSnapshotFormat_AllowsKnownFormats_RejectsOthers()
    {
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat("png", out var png));
        Assert.Equal("png", png);
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat("PNG", out var pngUpper));
        Assert.Equal("png", pngUpper);
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat("jpeg", out var jpeg));
        Assert.Equal("jpeg", jpeg);
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat("  JPG  ", out var jpg));
        Assert.Equal("jpeg", jpg);
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat(null, out var def));
        Assert.Equal("png", def);
        Assert.True(ScreenCapability.TryNormalizeSnapshotFormat("", out var empty));
        Assert.Equal("png", empty);

        Assert.False(ScreenCapability.TryNormalizeSnapshotFormat("webp", out _));
        Assert.False(ScreenCapability.TryNormalizeSnapshotFormat("gif", out _));
        Assert.False(ScreenCapability.TryNormalizeSnapshotFormat("png;base64,x", out _));
    }

    [Fact]
    public async Task Record_ReturnsError_WhenNoHandler()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "s9", Command = "screen.record", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Record_CallsHandler_WithMacCompatibleArgs()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenRecordArgs? receivedArgs = null;
        cap.RecordRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new ScreenRecordResult
            {
                Format = "mp4",
                Base64 = "video",
                DurationMs = args.DurationMs,
                Fps = args.Fps,
                ScreenIndex = args.ScreenIndex,
                HasAudio = false
            });
        };

        var req = new NodeInvokeRequest
        {
            Id = "s10",
            Command = "screen.record",
            Args = Parse("""{"durationMs":1500,"fps":7.5,"screenIndex":1,"format":"mp4","includeAudio":true}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal(1500, receivedArgs!.DurationMs);
        Assert.Equal(7.5, receivedArgs.Fps);
        Assert.Equal(1, receivedArgs.ScreenIndex);
        Assert.Equal("mp4", receivedArgs.Format);
        Assert.True(receivedArgs.IncludeAudio);
    }

    [Fact]
    public async Task Record_RejectsUnsupportedFormat()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        var handlerCalled = false;
        cap.RecordRequested += (args, _) =>
        {
            handlerCalled = true;
            return Task.FromResult(new ScreenRecordResult());
        };

        var req = new NodeInvokeRequest
        {
            Id = "s11",
            Command = "screen.record",
            Args = Parse("""{"format":"webm"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.False(handlerCalled);
        Assert.Contains("Only mp4", res.Error);
    }

    [Fact]
    public async Task Record_ReturnsMacCompatiblePayload()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        cap.RecordRequested += (args, _) => Task.FromResult(new ScreenRecordResult
        {
            Format = "mp4",
            Base64 = "abc123",
            DurationMs = 2000,
            Fps = 10,
            ScreenIndex = 2,
            Width = 1920,
            Height = 1080,
            HasAudio = false
        });

        var req = new NodeInvokeRequest
        {
            Id = "s12",
            Command = "screen.record",
            Args = Parse("""{"durationMs":2000,"fps":10,"screenIndex":2}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);

        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("mp4", root.GetProperty("format").GetString());
        Assert.Equal("abc123", root.GetProperty("base64").GetString());
        Assert.Equal(2000, root.GetProperty("durationMs").GetInt32());
        Assert.Equal(10, root.GetProperty("fps").GetDouble());
        Assert.Equal(2, root.GetProperty("screenIndex").GetInt32());
        Assert.False(root.GetProperty("hasAudio").GetBoolean());
        Assert.False(root.TryGetProperty("filePath", out _));
        Assert.False(root.TryGetProperty("width", out _));
        Assert.False(root.TryGetProperty("height", out _));
    }

    [Fact]
    public async Task Record_UsesDefaultFps_WhenFpsMissing()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenRecordArgs? received = null;
        cap.RecordRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new ScreenRecordResult { Format = "mp4", Fps = args.Fps });
        };

        var req = new NodeInvokeRequest
        {
            Id = "s13",
            Command = "screen.record",
            Args = Parse("""{"durationMs":5000}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal(10.0, received!.Fps);
    }

    [Fact]
    public async Task Record_UsesDefaultFps_WhenFpsIsNonNumeric()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        ScreenRecordArgs? received = null;
        cap.RecordRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new ScreenRecordResult { Format = "mp4", Fps = args.Fps });
        };

        var req = new NodeInvokeRequest
        {
            Id = "s14",
            Command = "screen.record",
            Args = Parse("""{"fps":"fast"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal(10.0, received!.Fps);
    }

    [Fact]
    public async Task Record_ReturnsError_WhenHandlerThrows()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        cap.RecordRequested += (_, _) => throw new InvalidOperationException("Capture permission denied");

        var req = new NodeInvokeRequest { Id = "s15", Command = "screen.record", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Recording failed", res.Error);
    }

    [Fact]
    public async Task Record_PropagatesCancellationToken_AndReturnsCancelled()
    {
        var cap = new ScreenCapability(NullLogger.Instance);
        var tokenObserved = false;
        cap.RecordRequested += async (_, cancellationToken) =>
        {
            tokenObserved = cancellationToken.CanBeCanceled;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ScreenRecordResult();
        };
        using var cts = new CancellationTokenSource();
        var request = new NodeInvokeRequest
        {
            Id = "screen-cancel",
            Command = "screen.record",
            Args = Parse("""{"durationMs":10000}""")
        };

        var responseTask = cap.ExecuteAsync(request, cts.Token);
        cts.Cancel();
        var response = await responseTask;

        Assert.True(tokenObserved);
        Assert.False(response.Ok);
        Assert.Equal("cancelled", response.Error);
    }
}

public class CameraCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_CameraCommands()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("camera.list"));
        Assert.True(cap.CanHandle("camera.snap"));
        Assert.True(cap.CanHandle("camera.clip"));
        Assert.False(cap.CanHandle("camera.unknown"));
        Assert.Equal("camera", cap.Category);
    }

    [Fact]
    public async Task List_ReturnsError_WhenNoHandler()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "cam1", Command = "camera.list", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.NotNull(res.Error);
        Assert.Contains("not available", res.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task List_ReturnsCameras_WhenHandler()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        cap.ListRequested += _ => Task.FromResult(new[]
        {
            new CameraInfo { DeviceId = "cam-1", Name = "Front", IsDefault = true },
            new CameraInfo { DeviceId = "cam-2", Name = "Back", IsDefault = false }
        });

        var req = new NodeInvokeRequest { Id = "cam2", Command = "camera.list", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(res.Payload);
        
        // Verify payload contains expected camera entries
        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("cameras", out var camerasEl));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, camerasEl.ValueKind);
        Assert.Equal(2, camerasEl.GetArrayLength());
        Assert.Equal("cam-1", camerasEl[0].GetProperty("DeviceId").GetString());
        Assert.Equal("Front", camerasEl[0].GetProperty("Name").GetString());
        Assert.True(camerasEl[0].GetProperty("IsDefault").GetBoolean());
        Assert.Equal("cam-2", camerasEl[1].GetProperty("DeviceId").GetString());
        Assert.False(camerasEl[1].GetProperty("IsDefault").GetBoolean());
    }

    [Fact]
    public async Task Snap_ReturnsError_WhenNoHandler()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "cam3", Command = "camera.snap", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.NotNull(res.Error);
        Assert.Contains("not available", res.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Snap_CallsHandler_WithArgs()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        CameraSnapArgs? receivedArgs = null;
        cap.SnapRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new CameraSnapResult { Format = "jpeg", Width = 640, Height = 480, Base64 = "img" });
        };

        var req = new NodeInvokeRequest
        {
            Id = "cam4",
            Command = "camera.snap",
            Args = Parse("""{"deviceId":"cam-1","format":"png","maxWidth":320,"quality":50}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal("cam-1", receivedArgs!.DeviceId);
        Assert.Equal("png", receivedArgs.Format);
        Assert.Equal(320, receivedArgs.MaxWidth);
        Assert.Equal(50, receivedArgs.Quality);
    }

    [Fact]
    public async Task Snap_UsesDefaults_WhenArgsMissing()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        CameraSnapArgs? receivedArgs = null;
        cap.SnapRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new CameraSnapResult { Format = "jpeg", Width = 640, Height = 480, Base64 = "img" });
        };

        var req = new NodeInvokeRequest { Id = "cam5", Command = "camera.snap", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Null(receivedArgs!.DeviceId);
        Assert.Equal("jpeg", receivedArgs.Format);
        Assert.Equal(1280, receivedArgs.MaxWidth);
        Assert.Equal(80, receivedArgs.Quality);
    }

    [Fact]
    public async Task Snap_ReturnsError_WhenHandlerThrows()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        cap.SnapRequested += (args, _) => throw new InvalidOperationException("Camera access blocked");

        var req = new NodeInvokeRequest { Id = "cam6", Command = "camera.snap", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Snap failed", res.Error);
    }

    [Fact]
    public void CameraClipArgs_DefaultValues()
    {
        var args = new CameraClipArgs();
        Assert.Equal(3000, args.DurationMs);
        Assert.True(args.IncludeAudio);
        Assert.Equal("mp4", args.Format);
        Assert.Null(args.DeviceId);
    }

    [Fact]
    public async Task Clip_ClampsDuration_ToMax60000()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        CameraClipArgs? receivedArgs = null;
        cap.ClipRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new CameraClipResult { Format = "mp4", Base64 = "vid", DurationMs = args.DurationMs, HasAudio = true });
        };

        var req = new NodeInvokeRequest
        {
            Id = "clip1",
            Command = "camera.clip",
            Args = Parse("""{"durationMs":120000}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal(60000, receivedArgs!.DurationMs);
    }

    [Fact]
    public async Task Clip_RoutesToHandler_WithArgs()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        CameraClipArgs? receivedArgs = null;
        cap.ClipRequested += (args, _) =>
        {
            receivedArgs = args;
            return Task.FromResult(new CameraClipResult { Format = "mp4", Base64 = "vid", DurationMs = args.DurationMs, HasAudio = args.IncludeAudio });
        };

        var req = new NodeInvokeRequest
        {
            Id = "clip2",
            Command = "camera.clip",
            Args = Parse("""{"deviceId":"cam-1","durationMs":5000,"includeAudio":false,"format":"mp4"}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal("cam-1", receivedArgs!.DeviceId);
        Assert.Equal(5000, receivedArgs.DurationMs);
        Assert.False(receivedArgs.IncludeAudio);
        Assert.Equal("mp4", receivedArgs.Format);
    }

    [Fact]
    public async Task Clip_ReturnsError_WhenNoHandler()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "clip3", Command = "camera.clip", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.NotNull(res.Error);
        Assert.Contains("not available", res.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Clip_ClampsZeroAndNegativeDuration_ToMinimum()
    {
        // CR-007: durationMs <= 0 used to slip through the original
        // `Math.Min(value, 60000)` cap and ask the recorder to capture for
        // zero / negative seconds, which produced a degenerate file.
        var cap = new CameraCapability(NullLogger.Instance);
        CameraClipArgs? received = null;
        cap.ClipRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new CameraClipResult { Format = "mp4", Base64 = "", DurationMs = args.DurationMs, HasAudio = false });
        };

        var req = new NodeInvokeRequest
        {
            Id = "clip-clamp",
            Command = "camera.clip",
            Args = Parse("""{"durationMs":-500}""")
        };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.True(received!.DurationMs >= 100, $"duration not floor-clamped: {received.DurationMs}");
        Assert.True(received.DurationMs <= 60000);
    }

    [Fact]
    public async Task Clip_PropagatesCancellationToken_AndReturnsCancelled()
    {
        var cap = new CameraCapability(NullLogger.Instance);
        var tokenObserved = false;
        cap.ClipRequested += async (_, cancellationToken) =>
        {
            tokenObserved = cancellationToken.CanBeCanceled;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new CameraClipResult();
        };
        using var cts = new CancellationTokenSource();
        var request = new NodeInvokeRequest
        {
            Id = "camera-cancel",
            Command = "camera.clip",
            Args = Parse("""{"durationMs":10000}""")
        };

        var responseTask = cap.ExecuteAsync(request, cts.Token);
        cts.Cancel();
        var response = await responseTask;

        Assert.True(tokenObserved);
        Assert.False(response.Ok);
        Assert.Equal("cancelled", response.Error);
    }
}

public class TtsCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_TtsSpeak()
    {
        var cap = new TtsCapability(NullLogger.Instance);

        Assert.True(cap.CanHandle("tts.speak"));
        Assert.False(cap.CanHandle("tts.stop"));
        Assert.Equal("tts", cap.Category);
    }

    [Theory]
    [InlineData("elevenlabs", "windows", "elevenlabs")]
    [InlineData(" ELEVENLABS ", "windows", "elevenlabs")]
    [InlineData(" MiniMax ", "windows", "minimax")]
    [InlineData(null, "elevenlabs", "elevenlabs")]
    [InlineData("   ", "elevenlabs", "elevenlabs")]
    [InlineData(null, "", "kokoro")]
    [InlineData(null, "   ", "kokoro")]
    public void ResolveProvider_NormalizesRequestedAndConfiguredValues(
        string? requestedProvider,
        string? configuredProvider,
        string expected)
    {
        Assert.Equal(expected, TtsCapability.ResolveProvider(requestedProvider, configuredProvider));
    }

    [Fact]
    public async Task Speak_ReturnsError_WhenTextMissing()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        var handlerCalled = false;
        cap.SpeakRequested += (_, _) =>
        {
            handlerCalled = true;
            return Task.FromResult(new TtsSpeakResult());
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-missing",
            Command = "tts.speak",
            Args = Parse("""{"text":"   "}""")
        });

        Assert.False(res.Ok);
        Assert.False(handlerCalled);
        Assert.Contains("text", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Speak_ReturnsError_WhenNoHandler()
    {
        var cap = new TtsCapability(NullLogger.Instance);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-unavailable",
            Command = "tts.speak",
            Args = Parse("""{"text":"hello"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Speak_ReturnsError_WhenTextTooLong()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        var handlerCalled = false;
        cap.SpeakRequested += (_, _) =>
        {
            handlerCalled = true;
            return Task.FromResult(new TtsSpeakResult());
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-too-long",
            Command = "tts.speak",
            Args = Parse(JsonSerializer.Serialize(new
            {
                text = new string('x', TtsCapability.MaxTextLength + 1)
            }))
        });

        Assert.False(res.Ok);
        Assert.False(handlerCalled);
        Assert.Contains(TtsCapability.MaxTextLength.ToString(), res.Error);
    }

    [Fact]
    public async Task Speak_RaisesEvent_WithArgs()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        TtsSpeakArgs? received = null;
        cap.SpeakRequested += (args, _) =>
        {
            received = args;
            return Task.FromResult(new TtsSpeakResult
            {
                Provider = TtsCapability.ElevenLabsProvider,
                ContentType = "audio/mpeg",
                DurationMs = 123
            });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-args",
            Command = "tts.speak",
            Args = Parse("""{"text":" hello world ","provider":"elevenlabs","voiceId":"voice-1","model":"model-1","interrupt":true}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal("hello world", received!.Text);
        Assert.Equal("elevenlabs", received.Provider);
        Assert.Equal("voice-1", received.VoiceId);
        Assert.Equal("model-1", received.Model);
        Assert.True(received.Interrupt);

        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("spoken").GetBoolean());
        Assert.Equal("elevenlabs", root.GetProperty("provider").GetString());
        Assert.Equal("audio/mpeg", root.GetProperty("contentType").GetString());
        Assert.Equal(123, root.GetProperty("durationMs").GetInt32());
    }

    [Fact]
    public async Task Speak_ReturnsError_WhenHandlerThrows()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        cap.SpeakRequested += (_, _) => throw new InvalidOperationException("Audio device unavailable");

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-fail",
            Command = "tts.speak",
            Args = Parse("""{"text":"hello"}""")
        });

        Assert.False(res.Ok);
        // Privacy: response surfaces a fixed sanitized error; the underlying
        // exception text (which can include device names, ElevenLabs key
        // fragments from 401 messages, etc.) stays in the local log only.
        Assert.Equal("Speak failed", res.Error);
    }

    [Fact]
    public async Task Speak_HandlerException_DoesNotLeakExceptionMessageIntoError()
    {
        // Privacy regression: a 401 from ElevenLabs containing a key prefix
        // must not bleed into the response error path (and from there into
        // recent activity / support bundles).
        var cap = new TtsCapability(NullLogger.Instance);
        const string sensitive = "ElevenLabs 401: invalid key sk-secret-prefix-do-not-leak";
        cap.SpeakRequested += (_, _) => throw new InvalidOperationException(sensitive);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-priv",
            Command = "tts.speak",
            Args = Parse("""{"text":"hello"}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(sensitive, res.Error);
        Assert.DoesNotContain("sk-secret-prefix-do-not-leak", res.Error);
    }

    [Fact]
    public async Task UnknownCommand_ReturnsError()
    {
        var cap = new TtsCapability(NullLogger.Instance);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-unknown",
            Command = "tts.stop",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("Unknown command", res.Error);
    }

    [Fact]
    public void Commands_IncludeSpeakAndStatus()
    {
        var cap = new TtsCapability(NullLogger.Instance);

        Assert.Contains(TtsCapability.SpeakCommand, cap.Commands);
        Assert.Contains(TtsCapability.StatusCommand, cap.Commands);
        Assert.True(cap.CanHandle("tts.status"));
    }

    [Theory]
    // Preferred provider is ready → no fallback.
    [InlineData("piper", "piper", "piper,windows", false, "piper", "piper", false)]
    [InlineData("elevenlabs", "piper", "elevenlabs,windows", false, "elevenlabs", "elevenlabs", false)]
    [InlineData("minimax", "piper", "minimax,windows", false, "minimax", "minimax", false)]
    // Configured/default preferred provider not ready, Windows available → fall back to Windows.
    [InlineData(null, "piper", "windows", true, "piper", "windows", true)]
    [InlineData(null, "kokoro", "windows", true, "kokoro", "windows", true)]
    [InlineData(null, "elevenlabs", "windows", true, "elevenlabs", "windows", true)]
    [InlineData(null, "minimax", "windows", true, "minimax", "windows", true)]
    // Explicit provider requests stay strict and do not silently reroute.
    [InlineData("piper", "windows", "windows", false, "piper", "piper", false)]
    [InlineData("kokoro", "windows", "windows", false, "kokoro", "kokoro", false)]
    [InlineData("elevenlabs", "windows", "windows", false, "elevenlabs", "elevenlabs", false)]
    [InlineData("minimax", "windows", "windows", false, "minimax", "minimax", false)]
    [InlineData("unknown-provider", "windows", "windows", false, "unknown-provider", "unknown-provider", false)]
    // Preferred IS Windows but somehow not ready → no self-fallback.
    [InlineData("windows", "windows", "piper", false, "windows", "windows", false)]
    // Nothing ready → preferred returned unchanged so the dispatch error is meaningful.
    [InlineData(null, "elevenlabs", "", true, "elevenlabs", "elevenlabs", false)]
    public void ResolveEffectiveProvider_FallsBackToWindows(
        string? requested,
        string? configured,
        string readyCsv,
        bool allowFallback,
        string expectedRequested,
        string expectedEffective,
        bool expectedFellBack)
    {
        var ready = readyCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var resolution = TtsCapability.ResolveEffectiveProvider(requested, configured, ready, allowFallback);

        Assert.Equal(expectedRequested, resolution.RequestedProvider);
        Assert.Equal(expectedEffective, resolution.EffectiveProvider);
        Assert.Equal(expectedFellBack, resolution.FellBack);
    }

    [Fact]
    public async Task Speak_Projection_IncludesRequestedProviderAndFellBack()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        cap.SpeakRequested += (_, _) => Task.FromResult(new TtsSpeakResult
        {
            Provider = TtsCapability.WindowsProvider,
            RequestedProvider = TtsCapability.ElevenLabsProvider,
            FellBack = true,
            ContentType = "audio/wav",
            DurationMs = 50
        });

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-fallback",
            Command = "tts.speak",
            Args = Parse("""{"text":"hello","provider":"elevenlabs"}""")
        });

        Assert.True(res.Ok);
        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("windows", root.GetProperty("provider").GetString());
        Assert.Equal("elevenlabs", root.GetProperty("requestedProvider").GetString());
        Assert.True(root.GetProperty("fellBack").GetBoolean());
    }

    [Fact]
    public async Task Status_ReturnsError_WhenNoHandler()
    {
        var cap = new TtsCapability(NullLogger.Instance);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-status-unavailable",
            Command = "tts.status",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_ProjectsProviderReadiness()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        cap.StatusRequested += _ => Task.FromResult(new TtsStatusResult
        {
            ConfiguredProvider = TtsCapability.PiperProvider,
            EffectiveProvider = TtsCapability.WindowsProvider,
            WillFallBack = true,
            Providers =
            [
                new TtsProviderStatus { Provider = TtsCapability.PiperProvider, Readiness = TtsCapability.ReadinessVoiceNotDownloaded, IsReady = false },
                new TtsProviderStatus { Provider = TtsCapability.WindowsProvider, Readiness = TtsCapability.ReadinessReady, IsReady = true },
                new TtsProviderStatus { Provider = TtsCapability.ElevenLabsProvider, Readiness = TtsCapability.ReadinessNeedsApiKey, IsReady = false },
                new TtsProviderStatus { Provider = TtsCapability.MiniMaxProvider, Readiness = TtsCapability.ReadinessNeedsVoice, IsReady = false }
            ]
        });

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-status",
            Command = "tts.status",
            Args = Parse("""{}""")
        });

        Assert.True(res.Ok);
        var json = JsonSerializer.Serialize(res.Payload);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("piper", root.GetProperty("configuredProvider").GetString());
        Assert.Equal("windows", root.GetProperty("effectiveProvider").GetString());
        Assert.True(root.GetProperty("willFallBack").GetBoolean());
        var providers = root.GetProperty("providers");
        Assert.Equal(4, providers.GetArrayLength());
        Assert.Equal("voice-not-downloaded", providers[0].GetProperty("readiness").GetString());
        Assert.False(providers[0].GetProperty("isReady").GetBoolean());
        Assert.True(providers[1].GetProperty("isReady").GetBoolean());
    }

    [Fact]
    public async Task Status_ReturnsSanitizedError_WhenHandlerThrows()
    {
        var cap = new TtsCapability(NullLogger.Instance);
        cap.StatusRequested += _ => throw new InvalidOperationException("voice id secret-voice-xyz on device Mic-42");

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "tts-status-fail",
            Command = "tts.status",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.Equal("Status failed", res.Error);
        Assert.DoesNotContain("secret-voice-xyz", res.Error);
        Assert.DoesNotContain("Mic-42", res.Error);
    }
}

public class LocationCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void LocationGetArgs_HasCorrectDefaults()
    {
        var args = new LocationGetArgs();
        Assert.Equal("default", args.Accuracy);
        Assert.Equal(30000, args.MaxAgeMs);
        Assert.Equal(10000, args.TimeoutMs);
    }

    [Fact]
    public void CanHandle_LocationCommands()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("location.get"));
        Assert.False(cap.CanHandle("location.watch"));
        Assert.Equal("location", cap.Category);
    }

    [Fact]
    public async Task Get_ReturnsError_WhenNoHandler()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "loc1", Command = "location.get", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.NotNull(res.Error);
        Assert.Contains("not available", res.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Get_ReturnsLocation_WhenHandler()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        cap.GetRequested += (args, cancellationToken) => Task.FromResult(new LocationResult
        {
            Latitude = 47.6062,
            Longitude = -122.3321,
            AccuracyMeters = 15.5,
            TimestampMs = 1700000000000
        });

        var req = new NodeInvokeRequest { Id = "loc2", Command = "location.get", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(res.Payload);

        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(47.6062, root.GetProperty("latitude").GetDouble(), 4);
        Assert.Equal(-122.3321, root.GetProperty("longitude").GetDouble(), 4);
        Assert.Equal(15.5, root.GetProperty("accuracy").GetDouble(), 1);
        Assert.Equal(1700000000000, root.GetProperty("timestamp").GetInt64());
    }

    [Fact]
    public async Task Get_PassesArgs_ToHandler()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        LocationGetArgs? receivedArgs = null;
        cap.GetRequested += (args, cancellationToken) =>
        {
            receivedArgs = args;
            return Task.FromResult(new LocationResult
            {
                Latitude = 0, Longitude = 0, AccuracyMeters = 0, TimestampMs = 0
            });
        };

        var req = new NodeInvokeRequest
        {
            Id = "loc3",
            Command = "location.get",
            Args = Parse("""{"accuracy":"precise","maxAge":5000,"locationTimeout":3000}""")
        };

        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.NotNull(receivedArgs);
        Assert.Equal("precise", receivedArgs!.Accuracy);
        Assert.Equal(5000, receivedArgs.MaxAgeMs);
        Assert.Equal(3000, receivedArgs.TimeoutMs);
    }

    [Fact]
    public async Task Get_UsesDefaults_WhenArgsMissing()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        LocationGetArgs? receivedArgs = null;
        cap.GetRequested += (args, cancellationToken) =>
        {
            receivedArgs = args;
            return Task.FromResult(new LocationResult
            {
                Latitude = 0, Longitude = 0, AccuracyMeters = 0, TimestampMs = 0
            });
        };

        var req = new NodeInvokeRequest { Id = "loc4", Command = "location.get", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.True(res.Ok);
        Assert.Equal("default", receivedArgs!.Accuracy);
        Assert.Equal(30000, receivedArgs.MaxAgeMs);
        Assert.Equal(10000, receivedArgs.TimeoutMs);
    }

    [Fact]
    public async Task Get_ReturnsPermissionError_WhenUnauthorized()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        cap.GetRequested += (args, cancellationToken) => throw new UnauthorizedAccessException("No permission");

        var req = new NodeInvokeRequest { Id = "loc5", Command = "location.get", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("LOCATION_PERMISSION_REQUIRED", res.Error);
    }

    [Fact]
    public async Task Get_ReturnsError_WhenHandlerThrows()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        cap.GetRequested += (args, cancellationToken) => throw new InvalidOperationException("GPS unavailable");

        var req = new NodeInvokeRequest { Id = "loc6", Command = "location.get", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Equal("Location failed", res.Error);
    }

    [Fact]
    public async Task Get_ReturnsCancelled_AndPassesCancellationToHandler()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        using var cancellation = new CancellationTokenSource();
        CancellationToken receivedToken = default;
        cap.GetRequested += async (args, cancellationToken) =>
        {
            receivedToken = cancellationToken;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new LocationResult();
        };

        var req = new NodeInvokeRequest { Id = "loc-cancel", Command = "location.get", Args = Parse("""{}""") };
        var execution = cap.ExecuteAsync(req, cancellation.Token);
        cancellation.Cancel();

        var res = await execution;
        Assert.False(res.Ok);
        Assert.Equal("cancelled", res.Error);
        Assert.Equal(cancellation.Token, receivedToken);
    }

    [Fact]
    public void LocationResult_Serialization()
    {
        var result = new LocationResult
        {
            Latitude = 48.8566,
            Longitude = 2.3522,
            AccuracyMeters = 10.0,
            TimestampMs = 1700000000000
        };

        var json = System.Text.Json.JsonSerializer.Serialize(result);
        var deserialized = System.Text.Json.JsonSerializer.Deserialize<LocationResult>(json);

        Assert.NotNull(deserialized);
        Assert.Equal(result.Latitude, deserialized!.Latitude);
        Assert.Equal(result.Longitude, deserialized.Longitude);
        Assert.Equal(result.AccuracyMeters, deserialized.AccuracyMeters);
        Assert.Equal(result.TimestampMs, deserialized.TimestampMs);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsError_ForUnknownCommand()
    {
        var cap = new LocationCapability(NullLogger.Instance);
        var req = new NodeInvokeRequest { Id = "loc7", Command = "location.watch", Args = Parse("""{}""") };
        var res = await cap.ExecuteAsync(req);
        Assert.False(res.Ok);
        Assert.Contains("Unknown command", res.Error);
    }
}

public class SttCapabilityTests
{
    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void CanHandle_SttTranscribe()
    {
        var cap = new SttCapability(NullLogger.Instance);
        Assert.True(cap.CanHandle("stt.transcribe"));
        Assert.True(cap.CanHandle("stt.listen"));
        Assert.True(cap.CanHandle("stt.status"));
        Assert.False(cap.CanHandle("stt.stream"));
        Assert.False(cap.CanHandle("tts.speak"));
        Assert.Equal("stt", cap.Category);
        Assert.Contains(SttCapability.TranscribeCommand, cap.Commands);
        Assert.Contains(SttCapability.ListenCommand, cap.Commands);
        Assert.Contains(SttCapability.StatusCommand, cap.Commands);
    }

    [Fact]
    public void ResolveLanguage_PrefersRequested()
    {
        Assert.Equal("ja-JP", SttCapability.ResolveLanguage("ja-JP", "en-GB"));
        Assert.Equal("en-GB", SttCapability.ResolveLanguage(null, "en-GB"));
        Assert.Equal("en-GB", SttCapability.ResolveLanguage("   ", "en-GB"));
        Assert.Equal(SttCapability.DefaultLanguage, SttCapability.ResolveLanguage(null, null));
    }

    [Fact]
    public void ResolveLanguage_RejectsNonsense()
    {
        Assert.Null(SttCapability.ResolveLanguage("not a tag", null));
        Assert.Null(SttCapability.ResolveLanguage("english", null));
        Assert.Null(SttCapability.ResolveLanguage("en_US", null));
    }

    [Fact]
    public async Task Transcribe_ReturnsError_WhenMaxDurationMissing()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.TranscribeRequested += (_, _) => throw new InvalidOperationException("should not be called");

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt1",
            Command = "stt.transcribe",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("Missing required maxDurationMs", res.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5000)]
    public async Task Transcribe_ReturnsError_WhenMaxDurationNotPositive(int maxMs)
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt2",
            Command = "stt.transcribe",
            Args = Parse($$"""{"maxDurationMs":{{maxMs}}}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("Missing required maxDurationMs", res.Error);
    }

    [Fact]
    public async Task Transcribe_ReturnsError_WhenMaxDurationExceedsBound()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt3",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":60000}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("exceeds 30000", res.Error);
    }

    [Fact]
    public async Task Transcribe_ReturnsError_WhenLanguageInvalid()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt4",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":5000,"language":"english please"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("Invalid language tag", res.Error);
    }

    [Fact]
    public async Task Transcribe_InvalidLanguageError_DoesNotEchoCallerInput()
    {
        // Privacy regression: caller-supplied language must not be echoed back
        // in the error string, since failed-invoke errors land in recent
        // activity / support bundles.
        var cap = new SttCapability(NullLogger.Instance);
        const string secretish = "ZZ-secret-tag-do-not-leak";
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt-priv-lang",
            Command = "stt.transcribe",
            Args = Parse($$"""{"maxDurationMs":5000,"language":"{{secretish}}"}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(secretish, res.Error);
    }

    [Fact]
    public async Task Transcribe_HandlerException_DoesNotLeakExceptionMessageIntoError()
    {
        // Privacy regression: raw handler exception text could surface mic /
        // audio-stack details. Response error must be a fixed sanitized
        // string; full detail stays in logs.
        var cap = new SttCapability(NullLogger.Instance);
        const string sensitive = "secret-mic-device-path-or-stack-trace";
        cap.TranscribeRequested += (_, _) => throw new InvalidOperationException(sensitive);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt-priv-ex",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":5000}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(sensitive, res.Error);
    }

    [Fact]
    public async Task Transcribe_ReturnsError_WhenHandlerNotWired()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt5",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":5000}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error);
    }

    [Fact]
    public async Task Transcribe_PassesArgsToHandler_AndReturnsPayload()
    {
        var cap = new SttCapability(NullLogger.Instance);
        SttTranscribeArgs? received = null;
        cap.TranscribeRequested += (a, _) =>
        {
            received = a;
            return Task.FromResult(new SttTranscribeResult
            {
                Transcribed = true,
                Text = "hello",
                DurationMs = 4200,
                Language = a.Language ?? SttCapability.DefaultLanguage
            });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt6",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":5000,"language":"en-GB"}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal(5000, received!.MaxDurationMs);
        Assert.Equal("en-GB", received.Language);

        var payload = JsonSerializer.SerializeToElement(res.Payload);
        Assert.True(payload.GetProperty("transcribed").GetBoolean());
        Assert.Equal("hello", payload.GetProperty("text").GetString());
        Assert.Equal(4200, payload.GetProperty("durationMs").GetInt32());
        Assert.Equal("en-GB", payload.GetProperty("language").GetString());
    }

    [Fact]
    public async Task Transcribe_DropsLanguage_WhenOmitted_LettingTrayUseSetting()
    {
        var cap = new SttCapability(NullLogger.Instance);
        SttTranscribeArgs? received = null;
        cap.TranscribeRequested += (a, _) =>
        {
            received = a;
            return Task.FromResult(new SttTranscribeResult { Transcribed = true, Text = "hi", DurationMs = 100, Language = "en-US" });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt7",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":1000}""")
        });

        Assert.True(res.Ok);
        Assert.Null(received!.Language);
    }

    [Fact]
    public async Task Transcribe_ReportsHandlerException()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.TranscribeRequested += (_, _) => throw new InvalidOperationException("Microphone unavailable.");

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt8",
            Command = "stt.transcribe",
            Args = Parse("""{"maxDurationMs":2000}""")
        });

        Assert.False(res.Ok);
        // Privacy: response surfaces a fixed sanitized error; raw exception
        // text stays in the local log only. See
        // Transcribe_HandlerException_DoesNotLeakExceptionMessageIntoError.
        Assert.Equal("Transcribe failed", res.Error);
    }

    [Fact]
    public async Task Transcribe_ReturnsCanceled_WhenTokenFires()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.TranscribeRequested += async (_, ct) =>
        {
            // slopwatch-ignore: SW004 Test deliberately blocks until cancellation to exercise cancellation behavior deterministically.
            await Task.Delay(Timeout.Infinite, ct);
            return new SttTranscribeResult();
        };

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var res = await cap.ExecuteAsync(
            new NodeInvokeRequest { Id = "stt9", Command = "stt.transcribe", Args = Parse("""{"maxDurationMs":5000}""") },
            cts.Token);

        Assert.False(res.Ok);
        Assert.Contains("canceled", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsError_ForUnknownCommand()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "stt10",
            Command = "stt.stream",
            Args = Parse("""{}""")
        });
        Assert.False(res.Ok);
        Assert.Contains("Unknown command", res.Error);
    }

    // ============================================================
    // stt.listen (VAD-driven capture)
    // ============================================================

    [Fact]
    public async Task Listen_ClampsTimeoutMs_BelowMin()
    {
        var cap = new SttCapability(NullLogger.Instance);
        SttListenArgs? received = null;
        cap.ListenRequested += (a, _) =>
        {
            received = a;
            return Task.FromResult(new SttListenResult { Text = "x", Language = "auto", DurationMs = 100 });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-min",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":50}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal(SttCapability.MinListenTimeoutMs, received!.TimeoutMs);
    }

    [Fact]
    public async Task Listen_ClampsTimeoutMs_AboveMax()
    {
        var cap = new SttCapability(NullLogger.Instance);
        SttListenArgs? received = null;
        cap.ListenRequested += (a, _) =>
        {
            received = a;
            return Task.FromResult(new SttListenResult { Text = "x", Language = "auto", DurationMs = 100 });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-max",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":1000000}""")
        });

        Assert.True(res.Ok);
        Assert.NotNull(received);
        Assert.Equal(SttCapability.MaxListenTimeoutMs, received!.TimeoutMs);
    }

    [Fact]
    public async Task Listen_DefaultsLanguageToAuto()
    {
        var cap = new SttCapability(NullLogger.Instance);
        SttListenArgs? received = null;
        cap.ListenRequested += (a, _) =>
        {
            received = a;
            return Task.FromResult(new SttListenResult { Text = "ok", Language = a.Language, DurationMs = 100 });
        };

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-auto",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":5000}""")
        });

        Assert.True(res.Ok);
        Assert.Equal(SttCapability.AutoLanguage, received!.Language);
    }

    [Fact]
    public async Task Listen_ReturnsError_WhenLanguageInvalid()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-bad-lang",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":5000,"language":"english please"}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("Invalid language tag", res.Error);
    }

    [Fact]
    public async Task Listen_InvalidLanguageError_DoesNotEchoCallerInput()
    {
        var cap = new SttCapability(NullLogger.Instance);
        const string secretish = "ZZ-secret-tag-do-not-leak";
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-priv-lang",
            Command = "stt.listen",
            Args = Parse($$"""{"timeoutMs":5000,"language":"{{secretish}}"}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(secretish, res.Error);
    }

    [Fact]
    public async Task Listen_ReturnsError_WhenHandlerNotWired()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-no-handler",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":5000}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error);
    }

    [Fact]
    public async Task Listen_HandlerException_DoesNotLeakExceptionMessageIntoError()
    {
        var cap = new SttCapability(NullLogger.Instance);
        const string sensitive = "secret-mic-device-path-or-stack-trace";
        cap.ListenRequested += (_, _) => throw new InvalidOperationException(sensitive);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-priv-ex",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":5000}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(sensitive, res.Error);
        Assert.Equal("Listen failed", res.Error);
    }

    [Fact]
    public async Task Listen_PassesSegmentsAndEngineMetadata()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.ListenRequested += (_, _) => Task.FromResult(new SttListenResult
        {
            Text = "hello world",
            Language = "en-US",
            DurationMs = 1500,
            Segments = new[]
            {
                new SttSegment { Text = "hello", StartMs = 0, EndMs = 500 },
                new SttSegment { Text = "world", StartMs = 600, EndMs = 1500 },
            },
            EngineEffective = SttCapability.EngineWhisper
        });

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "listen-payload",
            Command = "stt.listen",
            Args = Parse("""{"timeoutMs":5000,"language":"en-US"}""")
        });

        Assert.True(res.Ok);
        // Round-trip through serialization to make sure the response object
        // exposes the new fields.
        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"text\":\"hello world\"", json);
        Assert.Contains("\"engineEffective\":\"whisper\"", json);
        Assert.Contains("\"segments\":", json);
    }

    [Fact]
    public async Task Listen_ReturnsCanceled_WhenTokenFires()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.ListenRequested += async (_, ct) =>
        {
            // slopwatch-ignore: SW004 Test deliberately blocks until cancellation to exercise cancellation behavior deterministically.
            await Task.Delay(Timeout.Infinite, ct);
            return new SttListenResult();
        };

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        var res = await cap.ExecuteAsync(
            new NodeInvokeRequest { Id = "listen-cancel", Command = "stt.listen", Args = Parse("""{"timeoutMs":5000}""") },
            cts.Token);

        Assert.False(res.Ok);
        Assert.Contains("canceled", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================
    // stt.status
    // ============================================================

    [Fact]
    public async Task Status_ReturnsError_WhenHandlerNotWired()
    {
        var cap = new SttCapability(NullLogger.Instance);
        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "status-no-handler",
            Command = "stt.status",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.Contains("not available", res.Error);
    }

    [Fact]
    public async Task Status_HandlerException_DoesNotLeakExceptionMessageIntoError()
    {
        var cap = new SttCapability(NullLogger.Instance);
        const string sensitive = "secret-engine-stack-trace";
        cap.StatusRequested += _ => throw new InvalidOperationException(sensitive);

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "status-priv-ex",
            Command = "stt.status",
            Args = Parse("""{}""")
        });

        Assert.False(res.Ok);
        Assert.DoesNotContain(sensitive, res.Error);
        Assert.Equal("Status failed", res.Error);
    }

    [Fact]
    public async Task Status_ReturnsEngineReadiness()
    {
        var cap = new SttCapability(NullLogger.Instance);
        cap.StatusRequested += _ => Task.FromResult(new SttStatusResult
        {
            Engine = SttCapability.EngineWhisper,
            Readiness = "model-downloading",
            ModelDownloadProgress = 0.42,
            IsListenWithVadSupported = false,
            IsBoundedTranscribeSupported = false,
        });

        var res = await cap.ExecuteAsync(new NodeInvokeRequest
        {
            Id = "status-ok",
            Command = "stt.status",
            Args = Parse("""{}""")
        });

        Assert.True(res.Ok);
        var json = System.Text.Json.JsonSerializer.Serialize(res.Payload);
        Assert.Contains("\"engine\":\"whisper\"", json);
        Assert.Contains("\"readiness\":\"model-downloading\"", json);
        Assert.Contains("\"modelDownloadProgress\":0.42", json);
        // No PII fields ever surface in stt.status — even when synthesizing
        // a result, callers can only see flat readiness strings + a single
        // engine identifier.
        Assert.DoesNotContain("language", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("path", json, StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================
    // BCP-47 + "auto" sentinel
    // ============================================================

    [Theory]
    [InlineData("en-US", "en-US")]
    [InlineData("en-GB", "en-GB")]
    [InlineData("ja-JP", "ja-JP")]
    [InlineData("zh-Hans-CN", "zh-Hans-CN")]
    [InlineData(" en-US ", "en-US")] // leading/trailing whitespace trimmed
    [InlineData("auto", "auto")]
    [InlineData("AUTO", "auto")] // case-insensitive sentinel, normalized to lowercase
    [InlineData("Auto", "auto")]
    public void NormalizeLanguageTag_AcceptsValid(string input, string expected)
    {
        Assert.Equal(expected, SttCapability.NormalizeLanguageTag(input));
    }

    [Theory]
    [InlineData("english")]
    [InlineData("en_US")] // underscore not allowed
    [InlineData("not a tag")]
    [InlineData("en US")] // space not allowed
    [InlineData("automatic")] // not the sentinel
    public void NormalizeLanguageTag_RejectsInvalid(string input)
    {
        Assert.Null(SttCapability.NormalizeLanguageTag(input));
    }
}
