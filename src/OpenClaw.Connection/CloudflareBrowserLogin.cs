// Acquires an Access session using Cloudflare's browser-login helper.
// Call SignInAsync only after an explicit user action; reconnect never opens a browser.

using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using OpenClaw.Shared;

namespace OpenClaw.Connection;

/// <summary>Owns one bounded browser login, its private helper cache and identity verification.</summary>
public sealed class CloudflareBrowserLogin
{
    private static readonly TimeSpan LoginTimeout = ReadTimeout("OPENCLAW_CLOUDFLARE_LOGIN_TIMEOUT_SECONDS", 300);
    private static readonly TimeSpan IdentityTimeout = ReadTimeout("OPENCLAW_CLOUDFLARE_IDENTITY_TIMEOUT_SECONDS", 15);
    private static readonly TimeSpan CleanupTimeout = ReadTimeout("OPENCLAW_CLOUDFLARE_CLEANUP_TIMEOUT_SECONDS", 10);
    private readonly IOpenClawLogger _logger;

    public CloudflareBrowserLogin(IOpenClawLogger? logger = null) => _logger = logger ?? NullLogger.Instance;

    /// <summary>Opens Cloudflare login through cloudflared, then verifies and returns an origin-bound session.</summary>
    public async Task<CloudflareAccessSession> SignInAsync(string gatewayUrl, CancellationToken cancellationToken)
    {
        var origin = CloudflareAccessSession.GetGatewayOrigin(gatewayUrl);
        var helper = FindHelper();
        var home = Path.Combine(Path.GetTempPath(), "OpenClaw-Cloudflare-" + Guid.NewGuid().ToString("N"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(LoginTimeout);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = IdentityTimeout };
        CloudflareAccessApplication application;
        using (var discoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            discoveryDeadline.CancelAfter(IdentityTimeout);
            application = await CloudflareAccessTokenVerifier.DiscoverAsync(client, origin, discoveryDeadline.Token).ConfigureAwait(false);
        }
        CreatePrivateDirectory(home);
        try
        {
            var start = new ProcessStartInfo(helper)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = home,
            };
            foreach (var argument in new[] { "access", "login", "--app=" + origin.AbsoluteUri, "--no-verbose", "--auto-close" })
                start.ArgumentList.Add(argument);
            start.Environment["HOME"] = home;
            start.Environment["USERPROFILE"] = home;
            start.Environment["TEMP"] = home;
            start.Environment["TMP"] = home;
            start.Environment["HOMEDRIVE"] = Path.GetPathRoot(home);
            start.Environment["HOMEPATH"] = home[Path.GetPathRoot(home)!.Length..].Insert(0, "\\");
            using var process = new Process { StartInfo = start };
            if (!process.Start())
                throw new InvalidOperationException("Cloudflare browser sign-in could not start.");
            var token = await WaitForHelperAsync(process, deadline.Token).ConfigureAwait(false);
            return await VerifySessionAsync(client, application, token, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(home, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warn($"Cloudflare sign-in private cache cleanup failed ({ex.GetType().Name}). Cache retained at {home}.");
            }
        }
    }

    internal async Task<string> WaitForHelperAsync(Process process, CancellationToken cancellationToken)
    {
        var output = CloudflareAccessTokenVerifier.ReadBoundedAsync(process.StandardOutput, cancellationToken);
        var errors = DrainAsync(process.StandardError, cancellationToken);
        var completion = Task.WhenAll(process.WaitForExitAsync(CancellationToken.None), output, errors);
        try
        {
            // Pipe reads can outlive cancellation or inherit a browser's handles.
            await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Cloudflare browser sign-in failed. Check your Access policy and cloudflared version.");
            return (await output.ConfigureAwait(false)).Trim();
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(); // The browser is not owned by this operation.
                await process.WaitForExitAsync().WaitAsync(CleanupTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                _logger.Warn($"Cloudflare sign-in helper cleanup failed ({ex.GetType().Name}).");
            }
            try { process.StandardOutput.Dispose(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.Warn($"Cloudflare sign-in output cleanup failed ({ex.GetType().Name}).");
            }
            try { process.StandardError.Dispose(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.Warn($"Cloudflare sign-in error-pipe cleanup failed ({ex.GetType().Name}).");
            }
            _ = completion.ContinueWith(
                static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static async Task<CloudflareAccessSession> VerifySessionAsync(
        HttpClient client, CloudflareAccessApplication application, string token, CancellationToken cancellationToken)
    {
        var (session, subject) = CloudflareAccessTokenVerifier.VerifySession(application, token, DateTimeOffset.UtcNow);
        using var identityDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        identityDeadline.CancelAfter(IdentityTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(application.Origin, "/cdn-cgi/access/get-identity"));
        request.Headers.Add("Cookie", "CF_Authorization=" + session.GetRequestToken(application.Origin.AbsoluteUri, DateTimeOffset.UtcNow));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, identityDeadline.Token)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException("Cloudflare did not confirm the browser identity.");
        var json = await CloudflareAccessTokenVerifier.ReadResponseAsync(response.Content, identityDeadline.Token).ConfigureAwait(false);
        using var identity = JsonDocument.Parse(json);
        if (!identity.RootElement.TryGetProperty("user_uuid", out var uuid) ||
            uuid.ValueKind != JsonValueKind.String ||
            !string.Equals(uuid.GetString(), subject, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cloudflare returned a different browser identity.");
        }
        return session;
    }

    private static void CreatePrivateDirectory(string home)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Cloudflare browser sign-in requires Windows.");
        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The current Windows identity could not be established.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(home).Create(security);
    }

    private static string FindHelper()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "cloudflared.exe");
        if (File.Exists(bundled))
            return bundled;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory.Trim('"')))
                continue;
            var candidate = Path.Combine(directory.Trim('"'), "cloudflared.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("Cloudflare browser sign-in requires cloudflared. Install the current Cloudflare client, then try again.");
    }

    private static async Task DrainAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0) { }
    }

    private static TimeSpan ReadTimeout(string name, int defaultSeconds) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(defaultSeconds);
}
