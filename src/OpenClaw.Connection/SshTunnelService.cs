using OpenClaw.Shared;
using System;
using System.Diagnostics;
using System.Net;

namespace OpenClaw.Connection;

/// <summary>
/// Manages an SSH local port-forward process for gateway access.
/// </summary>
public sealed class SshTunnelService : ISshTunnelManager
{
    private readonly IOpenClawLogger _logger;
    private readonly object _operationLock = new();
    private readonly object _stateLock = new();
    private Process? _process;
    private bool _processStarted;
    private SshTunnelConfig? _currentConfig;
    private SshTunnelOwner _currentOwner;
    private string? _lastSpec;
    private long _lifecycleGeneration;

    /// <summary>Raised when the SSH tunnel exits unexpectedly (not during shutdown).</summary>
    public event EventHandler<SshTunnelExit>? TunnelExited;

    public SshTunnelService(IOpenClawLogger logger)
    {
        _logger = logger;
    }

    // Test seams: a fake ssh executable, a listener snapshot hook and a hook before Stop kills ssh.
    // Production uses the defaults.
    internal string SshExecutable { get; init; } = "ssh";
    internal Func<WindowsTcpListenerSnapshotResult> CaptureListeners { get; init; } = WindowsTcpListenerSnapshot.Capture;
    internal Action? BeforeStopKill { get; init; }
    internal Action<Process> KillForStop { get; init; } = process => process.Kill(entireProcessTree: true);
    internal int StopExitWaitMs { get; init; } = DefaultStopExitWaitMs;
    internal Action<Process>? AfterRetiredForwardReleased { get; init; }

    private const int DefaultStopExitWaitMs = 3000;

    // Forwards of ssh processes that Stop has claimed but that have not exited yet, keyed by process.
    // They can still accept connections, so IsLocalPortForwarded keeps reporting each one until that
    // process exits. Abandoned entries outlived the stop wait; their exit handler removes and disposes them.
    private readonly Dictionary<Process, RetiringForward> _retiring = new();

    private sealed class RetiringForward(SshTunnelConfig config)
    {
        public SshTunnelConfig Config { get; } = config;
        public bool Abandoned { get; set; }
    }

    /// <summary>
    /// True when an ssh process this service launched may hold <paramref name="port"/> as its forward
    /// or browser-proxy port: from launch (before it is published as running) until it has exited,
    /// including while Stop is killing it. A process that does not exit within the stop wait keeps
    /// the port reported (fail closed).
    /// </summary>
    public bool IsLocalPortForwarded(int port)
    {
        lock (_stateLock)
        {
            if (HoldsPort(_process is not null ? _currentConfig : null, port))
                return true;
            foreach (var retiring in _retiring.Values)
            {
                if (HoldsPort(retiring.Config, port))
                    return true;
            }
            return false;
        }
    }

    private static bool HoldsPort(SshTunnelConfig? forward, int port) =>
        forward is not null &&
        (forward.LocalPort == port || forward.IncludeBrowserProxyForward && forward.LocalPort + 2 == port);

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return IsRunningLocked();
            }
        }
    }

    public bool IsActive => IsRunning;
    public long OwnershipGeneration
    {
        get
        {
            lock (_stateLock)
            {
                return _lifecycleGeneration;
            }
        }
    }
    public SshTunnelConfig? ActiveConfig
    {
        get
        {
            lock (_stateLock)
            {
                return IsRunningLocked() ? _currentConfig : null;
            }
        }
    }
    public string? LocalTunnelUrl => IsActive ? $"ws://localhost:{CurrentLocalPort}" : null;
    public string? CurrentUser { get; private set; }
    public string? CurrentHost { get; private set; }
    public int CurrentRemotePort { get; private set; }
    public int CurrentLocalPort { get; private set; }
    public int CurrentBrowserProxyRemotePort { get; private set; }
    public int CurrentBrowserProxyLocalPort { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public TunnelStatus Status { get; private set; } = TunnelStatus.NotConfigured;

    public SshTunnelSnapshot CreateSnapshot()
    {
        lock (_stateLock)
        {
            return new SshTunnelSnapshot(
                IsRunningLocked(),
                CurrentUser,
                CurrentHost,
                CurrentRemotePort,
                CurrentLocalPort,
                CurrentBrowserProxyRemotePort,
                CurrentBrowserProxyLocalPort,
                StartedAtUtc,
                LastError,
                Status);
        }
    }

    public bool TryMarkRestarting(SshTunnelExit tunnelExit)
    {
        lock (_stateLock)
        {
            if (tunnelExit.Generation != _lifecycleGeneration ||
                !Equals(_currentConfig, tunnelExit.Tunnel) ||
                IsRunningLocked() ||
                Status != TunnelStatus.Failed)
            {
                return false;
            }

            MarkRestartingLocked(tunnelExit.ExitCode);
            return true;
        }
    }

    public void MarkRestarting(int exitCode)
    {
        lock (_stateLock)
        {
            MarkRestartingLocked(exitCode);
        }
    }

    public bool IsRestartPending(SshTunnelExit tunnelExit)
    {
        lock (_stateLock)
        {
            return tunnelExit.Generation == _lifecycleGeneration &&
                   Equals(_currentConfig, tunnelExit.Tunnel) &&
                   tunnelExit.Owner == _currentOwner &&
                   !IsRunningLocked() &&
                   Status == TunnelStatus.Restarting;
        }
    }

    public bool TryMarkRecoveryFailed(SshTunnelExit tunnelExit, string reason)
    {
        lock (_stateLock)
        {
            if (!IsRestartPendingLocked(tunnelExit))
                return false;

            Status = TunnelStatus.Failed;
            LastError = reason;
            return true;
        }
    }

    public bool TryRestart(SshTunnelExit tunnelExit)
    {
        // A Dashboard-started tunnel is not revived: after a profile switch it would be the old profile's.
        if (tunnelExit.Owner == SshTunnelOwner.Dashboard)
            return false;
        lock (_operationLock)
        {
            lock (_stateLock)
            {
                if (!IsRestartPendingLocked(tunnelExit))
                    return false;
            }

            EnsureStartedCore(tunnelExit.Tunnel, tunnelExit.Owner);
            return true;
        }
    }

    public void EnsureStarted(string user, string host, int remotePort, int localPort)
        => EnsureStarted(user, host, remotePort, localPort, includeBrowserProxyForward: false);

    public void EnsureStarted(string user, string host, int remotePort, int localPort, bool includeBrowserProxyForward)
        => EnsureStarted(user, host, remotePort, localPort, includeBrowserProxyForward, sshPort: 22);

    public void EnsureStarted(string user, string host, int remotePort, int localPort, bool includeBrowserProxyForward, int sshPort)
        => EnsureStartedCore(
            new SshTunnelConfig(user, host, remotePort, localPort, includeBrowserProxyForward, sshPort),
            SshTunnelOwner.Settings);

    /// <summary>Starts (or reuses) a profile tunnel for the Dashboard. It is not auto-restarted on exit.</summary>
    public void EnsureStartedForDashboard(SshTunnelConfig tunnel) =>
        EnsureStartedCore(tunnel, SshTunnelOwner.Dashboard);

    private void EnsureStartedCore(
        SshTunnelConfig tunnel,
        SshTunnelOwner owner,
        Action<SshTunnelConfig>? beforeStart = null)
    {
        lock (_operationLock)
        {
            var user = tunnel.User.Trim();
            var host = tunnel.Host.Trim();
            tunnel = tunnel with { User = user, Host = host };

            var spec = BuildSpec(
                user,
                host,
                tunnel.RemotePort,
                tunnel.LocalPort,
                tunnel.IncludeBrowserProxyForward,
                tunnel.SshPort);

            lock (_stateLock)
            {
                if (IsRunningLocked() && string.Equals(_lastSpec, spec, StringComparison.Ordinal))
                {
                    _currentOwner = ResolveOwnerForReuse(_currentOwner, owner);
                    Status = TunnelStatus.Up;
                    return;
                }
            }

            StopLocked();
            beforeStart?.Invoke(tunnel);
            lock (_stateLock)
            {
                Status = TunnelStatus.Starting;
            }
            StartProcess(tunnel, owner, spec);
        }
    }

    public void Stop()
    {
        lock (_operationLock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        Process? process;
        SshTunnelConfig? stopping;
        lock (_stateLock)
        {
            // Claim and clear the current process before stopping it. Exit callbacks can
            // then only observe stale ownership and cannot overwrite a replacement.
            _lifecycleGeneration++;
            process = _process;
            stopping = process is not null ? _currentConfig : null;
            if (process is not null && stopping is not null)
                _retiring[process] = new RetiringForward(stopping);
            _process = null;
            _processStarted = false;
            _currentConfig = null;
            _currentOwner = SshTunnelOwner.Unspecified;
            _lastSpec = null;
            CurrentBrowserProxyLocalPort = 0;
            CurrentBrowserProxyRemotePort = 0;
            StartedAtUtc = null;
            if (Status != TunnelStatus.NotConfigured)
                Status = TunnelStatus.Stopped;
        }

        if (process == null)
            return;

        _logger.Info("Stopping SSH tunnel process");
        var exited = false;
        try
        {
            BeforeStopKill?.Invoke();
            if (!process.HasExited)
            {
                KillForStop(process);
                process.WaitForExit(StopExitWaitMs);
            }
            exited = process.HasExited;
        }
        catch (Exception ex)
        {
            _logger.Warn($"SSH tunnel stop failed: {ex.Message}");
        }
        finally
        {
            var dispose = true;
            lock (_stateLock)
            {
                if (exited)
                {
                    _retiring.Remove(process);
                }
                else if (_retiring.TryGetValue(process, out var retiring))
                {
                    // Still alive: keep reporting its ports and let its exit handler release them.
                    retiring.Abandoned = true;
                    dispose = false;
                    _logger.Warn("SSH tunnel process did not exit after stop; its forward ports stay reserved until it exits");
                }
            }
            if (dispose)
                DisposeProcess(process);
        }
    }

    private void DisposeProcess(Process process)
    {
        try { process.Dispose(); }
        catch (Exception disposeEx) { _logger.Debug($"SshTunnelService.Stop: process dispose failed: {disposeEx.Message}"); }
    }

    public void ResetNotConfigured()
    {
        lock (_operationLock)
        {
            StopLocked();
            lock (_stateLock)
            {
                LastError = null;
                Status = TunnelStatus.NotConfigured;
            }
        }
    }

    private void StartProcess(SshTunnelConfig tunnel, SshTunnelOwner owner, string spec)
    {
        var user = tunnel.User;
        var host = tunnel.Host;
        var remotePort = tunnel.RemotePort;
        var localPort = tunnel.LocalPort;
        var includeBrowserProxyForward = tunnel.IncludeBrowserProxyForward;
        var sshPort = tunnel.SshPort;
        var psi = new ProcessStartInfo
        {
            FileName = SshExecutable,
            Arguments = SshTunnelCommandLine.BuildArguments(
                user,
                host,
                remotePort,
                localPort,
                includeBrowserProxyForward,
                sshPort),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var process = new Process
        {
            StartInfo = psi,
        };
        long generation = 0;

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _logger.Info($"[SSH] {e.Data}");
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _logger.Warn($"[SSH] {e.Data}");
            }
        };

        process.Exited += (_, _) =>
        {
            var disposeRetired = false;
            lock (_stateLock)
            {
                if (_retiring.TryGetValue(process, out var retiring))
                {
                    _retiring.Remove(process);
                    disposeRetired = retiring.Abandoned;
                }
            }
            if (disposeRetired)
            {
                try { AfterRetiredForwardReleased?.Invoke(process); }
                finally { DisposeProcess(process); }
                return;
            }

            SshTunnelExit? tunnelExit = null;
            lock (_stateLock)
            {
                if (generation == _lifecycleGeneration &&
                    ReferenceEquals(_process, process))
                {
                    int exitCode;
                    try
                    {
                        exitCode = process.ExitCode;
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug($"Ignoring SSH tunnel exit after process disposal: {ex.Message}");
                        return;
                    }

                    LastError = $"SSH tunnel exited unexpectedly with code {exitCode}.";
                    StartedAtUtc = null;
                    Status = TunnelStatus.Failed;
                    _process = null;
                    _processStarted = false;
                    _lastSpec = null;
                    CurrentBrowserProxyLocalPort = 0;
                    CurrentBrowserProxyRemotePort = 0;
                    tunnelExit = new SshTunnelExit(exitCode, tunnel, generation, _currentOwner);
                }
            }

            if (tunnelExit == null)
            {
                _logger.Debug("Ignoring stale SSH tunnel exit");
                return;
            }

            _logger.Warn($"SSH tunnel exited unexpectedly (code {tunnelExit.ExitCode})");
            try { process.Dispose(); }
            catch (Exception disposeEx) { _logger.Debug($"SshTunnelService: process dispose after unexpected exit failed: {disposeEx.Message}"); }
            TunnelExited?.Invoke(this, tunnelExit);
        };

        lock (_stateLock)
        {
            generation = ++_lifecycleGeneration;
            _process = process;
            _processStarted = false;
            _currentConfig = tunnel;
            _currentOwner = owner;
            _lastSpec = spec;
        }

        var processStarted = false;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start ssh process");
            }
            processStarted = true;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            lock (_stateLock)
            {
                if (generation != _lifecycleGeneration ||
                    !ReferenceEquals(_process, process))
                {
                    return;
                }

                _processStarted = true;
                CurrentUser = user;
                CurrentHost = host;
                CurrentRemotePort = remotePort;
                CurrentLocalPort = localPort;
                CurrentBrowserProxyRemotePort = includeBrowserProxyForward ? remotePort + 2 : 0;
                CurrentBrowserProxyLocalPort = includeBrowserProxyForward ? localPort + 2 : 0;
                StartedAtUtc = DateTime.UtcNow;
                LastError = null;
                Status = TunnelStatus.Up;
            }

            // Enable exit delivery only after the process is fully published. If it already
            // exited, Process raises the event now and the callback atomically claims it.
            process.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                if (generation == _lifecycleGeneration &&
                    ReferenceEquals(_process, process))
                {
                    LastError = ex.Message;
                    Status = TunnelStatus.Failed;
                    _process = null;
                    _processStarted = false;
                    _currentConfig = null;
                    _currentOwner = SshTunnelOwner.Unspecified;
                    _lastSpec = null;
                }
            }
            if (processStarted)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception killEx)
                {
                    _logger.Debug($"SshTunnelService: process cleanup after start failure failed: {killEx.Message}");
                }
            }
            process.Dispose();
            throw new InvalidOperationException("Unable to start SSH tunnel process. Ensure OpenSSH client is installed and available in PATH.", ex);
        }

        lock (_stateLock)
        {
            if (generation != _lifecycleGeneration ||
                !ReferenceEquals(_process, process))
            {
                return;
            }
        }

        _logger.Info($"SSH tunnel started: 127.0.0.1:{localPort} -> 127.0.0.1:{remotePort} via {user}@{host}:{sshPort}");
        if (includeBrowserProxyForward)
        {
            _logger.Info($"SSH tunnel browser proxy forward started: 127.0.0.1:{localPort + 2} -> 127.0.0.1:{remotePort + 2} via {user}@{host}:{sshPort}");
        }
    }

    private bool IsRunningLocked() => _processStarted && _process is { HasExited: false };

    private bool IsRestartPendingLocked(SshTunnelExit tunnelExit) =>
        tunnelExit.Generation == _lifecycleGeneration &&
        Equals(_currentConfig, tunnelExit.Tunnel) &&
        tunnelExit.Owner == _currentOwner &&
        !IsRunningLocked() &&
        Status == TunnelStatus.Restarting;

    internal static SshTunnelOwner ResolveOwnerForReuse(
        SshTunnelOwner currentOwner,
        SshTunnelOwner requestedOwner) =>
        currentOwner == SshTunnelOwner.GatewayConnectionManager
            ? currentOwner
            : requestedOwner;

    private void MarkRestartingLocked(int exitCode)
    {
        Status = TunnelStatus.Restarting;
        LastError = $"SSH tunnel exited unexpectedly with code {exitCode}; restart is scheduled.";
    }

    private static string BuildSpec(string user, string host, int remotePort, int localPort, bool includeBrowserProxyForward, int sshPort)
        => $"{user}@{host}:{sshPort}:{localPort}:{remotePort}:browserProxy={includeBrowserProxyForward}";

    public void Dispose()
    {
        Stop();
    }

    public Task<bool> IsOwnedListenerReadyAsync(
        SshTunnelConfig config,
        int destinationPort,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var isConfiguredForward =
            destinationPort == config.LocalPort ||
            (config.IncludeBrowserProxyForward && destinationPort == config.LocalPort + 2);
        if (!isConfiguredForward)
            return Task.FromResult(false);

        var normalizedConfig = config with
        {
            User = config.User.Trim(),
            Host = config.Host.Trim(),
        };

        Process process;
        long generation;
        int processId;
        DateTime processStartTimeUtc;
        lock (_stateLock)
        {
            if (!IsRunningLocked() ||
                _process is null ||
                !Equals(_currentConfig, normalizedConfig) ||
                _currentOwner != SshTunnelOwner.GatewayConnectionManager)
            {
                return Task.FromResult(false);
            }

            process = _process;
            generation = _lifecycleGeneration;
            processId = process.Id;
            try
            {
                processStartTimeUtc = process.StartTime.ToUniversalTime();
            }
            catch (Exception ex)
            {
                _logger.Debug($"SSH listener ownership process inspection failed: {ex.Message}");
                return Task.FromResult(false);
            }
        }

        try
        {
            if (!ValidateListenerOwnership(
                    WindowsTcpListenerSnapshot.Capture(),
                    destinationPort,
                     processId,
                     processStartTimeUtc))
            {
                return Task.FromResult(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"SSH listener ownership verification failed: {ex.Message}");
            return Task.FromResult(false);
        }

        lock (_stateLock)
        {
            return Task.FromResult(
                generation == _lifecycleGeneration &&
                ReferenceEquals(_process, process) &&
                IsRunningLocked() &&
                Equals(_currentConfig, normalizedConfig) &&
                _currentOwner == SshTunnelOwner.GatewayConnectionManager);
        }
    }

    public async Task<string> StartAsync(SshTunnelConfig config, CancellationToken ct) =>
        (await StartOwnedAsync(config, ct).ConfigureAwait(false)).Url;

    /// <summary>
    /// Waits until the currently running ssh process forwards <paramref name="config"/>'s
    /// destination and owns 127.0.0.1:LocalPort, the only endpoint it binds. The browser-proxy
    /// flag is ignored because only the main forward is checked. Returns the tunnel's ownership
    /// generation, or null, without stopping the tunnel, when no matching tunnel runs, another
    /// process holds the endpoint, or ownership is not established in time.
    /// </summary>
    public async Task<long?> WaitForCurrentForwardReadyAsync(SshTunnelConfig config, CancellationToken ct)
    {
        if (!TryCaptureCurrentForward(config, out var process, out var generation, out var processStartTimeUtc))
            return null;

        try
        {
            await WaitForOwnedLocalListenerAsync(
                config.LocalPort,
                process,
                generation,
                process.Id,
                processStartTimeUtc,
                ct,
                exactIPv4Loopback: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            _logger.Warn($"SSH forward on local port {config.LocalPort} is not owned by the tunnel: {ex.Message}");
            return null;
        }

        // The snapshot proves ownership at capture time; confirm the same ssh is still current.
        if (IsStillCurrent(process, generation))
            return generation;
        _logger.Warn($"SSH tunnel changed after its local port {config.LocalPort} ownership check.");
        return null;
    }

    /// <summary>
    /// Synchronously confirms that the tunnel generation returned by
    /// <see cref="WaitForCurrentForwardReadyAsync"/> is still current for <paramref name="config"/>
    /// and still owns 127.0.0.1:LocalPort. Callers use it immediately before handing the forward
    /// a credential, after any await that followed the wait.
    /// </summary>
    public bool IsCurrentForwardOwned(SshTunnelConfig config, long ownershipGeneration)
    {
        if (!TryCaptureCurrentForward(config, out var process, out var generation, out var processStartTimeUtc) ||
            generation != ownershipGeneration)
        {
            return false;
        }

        try
        {
            if (!ValidateListenerOwnership(
                    CaptureListeners(), config.LocalPort, process.Id, processStartTimeUtc, exactIPv4Loopback: true))
                return false;
        }
        catch (InvalidOperationException ex)
        {
            _logger.Warn($"SSH forward on local port {config.LocalPort} is not owned by the tunnel: {ex.Message}");
            return false;
        }

        return IsStillCurrent(process, generation);
    }

    private bool TryCaptureCurrentForward(
        SshTunnelConfig config, out Process process, out long generation, out DateTime processStartTimeUtc)
    {
        process = null!;
        generation = 0;
        processStartTimeUtc = default;
        var normalizedConfig = config with
        {
            User = config.User.Trim(),
            Host = config.Host.Trim(),
            IncludeBrowserProxyForward = false,
        };
        lock (_stateLock)
        {
            if (!IsRunningLocked() ||
                _process is null ||
                _currentConfig is not { } current ||
                !Equals(current with { IncludeBrowserProxyForward = false }, normalizedConfig))
            {
                return false;
            }

            try
            {
                processStartTimeUtc = _process.StartTime.ToUniversalTime();
            }
            catch (Exception ex)
            {
                _logger.Debug($"SSH forward ownership process inspection failed: {ex.Message}");
                return false;
            }
            process = _process;
            generation = _lifecycleGeneration;
            return true;
        }
    }

    private bool IsStillCurrent(Process process, long generation)
    {
        lock (_stateLock)
        {
            return generation == _lifecycleGeneration &&
                ReferenceEquals(_process, process) &&
                IsRunningLocked();
        }
    }

    public async Task<SshTunnelStartResult> StartOwnedAsync(
        SshTunnelConfig config,
        CancellationToken ct)
    {
        Process? process = null;
        long generation = 0;
        try
        {
            EnsureStartedCore(
                config,
                SshTunnelOwner.GatewayConnectionManager,
                tunnel =>
                {
                    EnsurePortIsUnoccupied(WindowsTcpListenerSnapshot.Capture(), tunnel.LocalPort);
                    if (tunnel.IncludeBrowserProxyForward)
                        EnsurePortIsUnoccupied(WindowsTcpListenerSnapshot.Capture(), tunnel.LocalPort + 2);
                });

            var normalizedConfig = config with
            {
                User = config.User.Trim(),
                Host = config.Host.Trim(),
            };
            DateTime processStartTimeUtc;
            lock (_stateLock)
            {
                if (!IsRunningLocked() ||
                    _process is null ||
                    !Equals(_currentConfig, normalizedConfig) ||
                    _currentOwner != SshTunnelOwner.GatewayConnectionManager)
                {
                    throw new InvalidOperationException("SSH tunnel changed before listener ownership could be verified.");
                }

                process = _process;
                generation = _lifecycleGeneration;
                processStartTimeUtc = process.StartTime.ToUniversalTime();
            }

            var processId = process.Id;
            await WaitForOwnedLocalListenerAsync(
                config.LocalPort,
                process,
                generation,
                processId,
                processStartTimeUtc,
                ct).ConfigureAwait(false);
            if (config.IncludeBrowserProxyForward)
            {
                await WaitForOwnedLocalListenerAsync(
                    config.LocalPort + 2,
                    process,
                    generation,
                    processId,
                    processStartTimeUtc,
                    ct).ConfigureAwait(false);
            }
            return new SshTunnelStartResult(
                $"ws://localhost:{config.LocalPort}",
                normalizedConfig,
                generation);
        }
        catch
        {
            if (process is not null)
                StopIfCurrent(process, generation);
            throw;
        }
    }

    public Task StopAsync()
    {
        Stop();
        return Task.CompletedTask;
    }

    public Task<bool> StopIfOwnedAsync(
        SshTunnelConfig config,
        long ownershipGeneration,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (!Monitor.TryEnter(_operationLock, millisecondsTimeout: 50))
            ct.ThrowIfCancellationRequested();
        try
        {
            ct.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                var normalizedConfig = config with
                {
                    User = config.User.Trim(),
                    Host = config.Host.Trim(),
                };
                if (_lifecycleGeneration != ownershipGeneration ||
                    !Equals(_currentConfig, normalizedConfig) ||
                    _currentOwner != SshTunnelOwner.GatewayConnectionManager)
                {
                    return Task.FromResult(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            StopLocked();
            return Task.FromResult(true);
        }
        finally
        {
            Monitor.Exit(_operationLock);
        }
    }

    /// <summary>
    /// Bounds the wait for the current ssh process to own its local forward port, both when the
    /// tunnel starts and before a Dashboard URL is opened. Overridable in milliseconds.
    /// </summary>
    internal const string ForwardReadyTimeoutEnvironmentVariable = "OPENCLAW_SSH_FORWARD_READY_TIMEOUT_MS";
    private const int DefaultForwardReadyTimeoutMs = 20_000;

    internal static TimeSpan ForwardReadyTimeout =>
        ResolveForwardReadyTimeout(Environment.GetEnvironmentVariable(ForwardReadyTimeoutEnvironmentVariable));

    internal static TimeSpan ResolveForwardReadyTimeout(string? raw) => TimeSpan.FromMilliseconds(
        int.TryParse(raw, out var ms) && ms > 0 ? ms : DefaultForwardReadyTimeoutMs);

    private async Task WaitForOwnedLocalListenerAsync(
        int localPort,
        Process process,
        long generation,
        int processId,
        DateTime processStartTimeUtc,
        CancellationToken cancellationToken,
        bool exactIPv4Loopback = false)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(ForwardReadyTimeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                if (generation != _lifecycleGeneration ||
                    !ReferenceEquals(_process, process) ||
                    !IsRunningLocked())
                {
                    throw new InvalidOperationException(
                        LastError ?? "SSH tunnel changed before its local listener became ready.");
                }
            }

            if (ValidateListenerOwnership(
                CaptureListeners(),
                localPort,
                processId,
                processStartTimeUtc,
                exactIPv4Loopback))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"SSH tunnel did not establish ownership of local listener port {localPort}.");
    }

    private void StopIfCurrent(Process process, long generation)
    {
        lock (_operationLock)
        {
            lock (_stateLock)
            {
                if (generation != _lifecycleGeneration ||
                    !ReferenceEquals(_process, process))
                {
                    return;
                }
            }

            StopLocked();
        }
    }

    internal static void EnsurePortIsUnoccupied(
        WindowsTcpListenerSnapshotResult snapshot,
        int localPort)
    {
        EnsureCompleteListenerSnapshot(snapshot);
        if (snapshot.Listeners.Any(listener =>
            listener.Port == localPort && CanServeLoopback(listener.Address)))
            throw new InvalidOperationException($"Local port {localPort} is already owned by another process.");
    }

    /// <summary>
    /// Returns true when the launched ssh process owns the port's loopback listeners, false when
    /// none exists yet, and throws for a wildcard or foreign listener. With
    /// <paramref name="exactIPv4Loopback"/>, only 127.0.0.1 is checked: that is the endpoint ssh
    /// binds and a Dashboard opens, so a listener on another loopback address cannot receive it.
    /// </summary>
    internal static bool ValidateListenerOwnership(
        WindowsTcpListenerSnapshotResult snapshot,
        int localPort,
        int processId,
        DateTime processStartTimeUtc,
        bool exactIPv4Loopback = false)
    {
        EnsureCompleteListenerSnapshot(snapshot);
        var onPort = snapshot.Listeners
            .Where(listener => listener.Port == localPort)
            .ToArray();
        if (onPort.Any(listener => IsWildcard(listener.Address)))
        {
            throw new InvalidOperationException(
                $"Local port {localPort} is listening on a wildcard address.");
        }

        var listeners = onPort
            .Where(listener => exactIPv4Loopback
                ? listener.Address.Equals(IPAddress.Loopback)
                : IPAddress.IsLoopback(listener.Address))
            .ToArray();
        if (listeners.Length == 0)
            return false;

        if (listeners.Any(listener =>
            listener.ProcessId != processId ||
            listener.ProcessStartTimeUtc != processStartTimeUtc))
        {
            throw new InvalidOperationException(
                $"Local port {localPort} is not owned exclusively by the launched SSH process.");
        }

        return true;
    }

    private static bool CanServeLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address) ||
        IsWildcard(address);

    private static bool IsWildcard(IPAddress address) =>
        address.Equals(IPAddress.Any) ||
        address.Equals(IPAddress.IPv6Any);

    private static void EnsureCompleteListenerSnapshot(WindowsTcpListenerSnapshotResult snapshot)
    {
        if (!snapshot.Ipv4Complete || !snapshot.Ipv6Complete)
            throw new InvalidOperationException("TCP listener ownership could not be verified.");
    }
}

public sealed record SshTunnelExit(
    int ExitCode,
    SshTunnelConfig Tunnel,
    long Generation,
    SshTunnelOwner Owner = SshTunnelOwner.Unspecified);

public enum SshTunnelOwner
{
    Unspecified = 0,
    Settings,
    GatewayConnectionManager,
    /// <summary>Started on demand by Open Dashboard for the active profile; never auto-restarted.</summary>
    Dashboard
}
