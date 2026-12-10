using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Shared.Mcp;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace OpenClaw.Shared;

public sealed record DeviceTokenClearTransaction(
    string IdentityPath,
    string BackupJson,
    bool ClearedFileExisted,
    string? ClearedContentHash);

public sealed record DeviceTokenClearResult(
    bool Success,
    bool TokensCleared,
    DeviceTokenClearTransaction? Transaction = null,
    string? Error = null);

public enum DeviceTokenRestoreOutcome
{
    Restored,
    Superseded,
    Failed,
}

public sealed record DeviceTokenRestoreResult(
    DeviceTokenRestoreOutcome Outcome,
    string? Error = null);

public sealed record DeviceIdentityReplacementTransaction(
    string IdentityPath,
    string? OriginalJson,
    string AppliedContentHash);

/// <summary>
/// Manages device identity (keypair) for node authentication using Ed25519
/// </summary>
public class DeviceIdentity
{
    private static readonly ConcurrentDictionary<string, object> s_identityFileLocks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string _keyPath;
    private readonly IOpenClawLogger _logger;
    private readonly IDeviceIdentityFileSystem _fileSystem;
    private byte[]? _privateKey;
    private byte[]? _publicKey;
    private string? _deviceId;
    private string? _deviceToken;
    private string[]? _deviceTokenScopes;
    private string? _nodeDeviceToken;
    private string[]? _nodeDeviceTokenScopes;
    
    public string DeviceId => _deviceId ?? throw new InvalidOperationException("Device not initialized");
    public string PublicKeyBase64Url => _publicKey != null ? Base64UrlEncode(_publicKey) : throw new InvalidOperationException("Device not initialized");
    public string? DeviceToken => _deviceToken;
    public IReadOnlyList<string>? DeviceTokenScopes => _deviceTokenScopes;
    public string? NodeDeviceToken => _nodeDeviceToken;
    public IReadOnlyList<string>? NodeDeviceTokenScopes => _nodeDeviceTokenScopes;

    public static string? TryReadStoredDeviceToken(string dataPath, IOpenClawLogger? logger = null) =>
        ResolveStoredToken(dataPath, ReadStoredDeviceToken(dataPath, logger));

    public static DeviceTokenReadResult ReadStoredDeviceToken(string dataPath, IOpenClawLogger? logger = null) =>
        ReadStoredDeviceTokenForRole(dataPath, "operator", logger);

    public static string? TryReadStoredDeviceTokenForRole(string dataPath, string role, IOpenClawLogger? logger = null) =>
        ResolveStoredToken(dataPath, ReadStoredDeviceTokenForRole(dataPath, role, logger));

    public static DeviceTokenReadResult ReadStoredDeviceTokenForRole(
        string dataPath,
        string role,
        IOpenClawLogger? logger = null) =>
        ReadStoredDeviceTokenForRole(dataPath, role, logger, DeviceIdentityFileSystem.Instance);

    internal static DeviceTokenReadResult ReadStoredDeviceTokenForRole(
        string dataPath,
        string role,
        IOpenClawLogger? logger,
        IDeviceIdentityFileSystem fileSystem)
    {
        var tokenRole = ParseDeviceTokenRole(role);
        var keyPath = Path.Combine(dataPath, "device-key-ed25519.json");

        try
        {
            if (!fileSystem.IdentityFileExists(keyPath))
                return DeviceTokenReadResult.Missing("Identity file is missing.");

            var json = fileSystem.ReadAllText(keyPath);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Identity file root is not a JSON object.");

            var data = document.RootElement.Deserialize<DeviceKeyData>()
                ?? throw new InvalidDataException("Identity JSON did not contain an object.");
            _ = ValidateAndReconstruct(data);

            var token = tokenRole == DeviceTokenRole.Node
                ? data.NodeDeviceToken
                : data.DeviceToken;

            return string.IsNullOrWhiteSpace(token)
                ? DeviceTokenReadResult.Missing($"No stored {role} device token.")
                : DeviceTokenReadResult.Resolved(token);
        }
        catch (IOException ex)
        {
            logger?.Warn($"Failed to read stored device token: {ex.Message}");
            return DeviceTokenReadResult.Unreadable(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger?.Warn($"Failed to read stored device token: {ex.Message}");
            return DeviceTokenReadResult.Unreadable(ex.Message);
        }
        catch (JsonException ex)
        {
            logger?.Warn($"Failed to read stored device token: {ex.Message}");
            return DeviceTokenReadResult.Corrupt(ex.Message);
        }
        catch (Exception ex) when (
            ex is FormatException
                or ArgumentException
                or InvalidDataException
                or InvalidOperationException
                or CryptographicException)
        {
            logger?.Warn($"Failed to read stored device token: {ex.Message}");
            return DeviceTokenReadResult.Corrupt(ex.Message);
        }
    }

    public static bool HasStoredDeviceToken(string dataPath, IOpenClawLogger? logger = null) =>
        !string.IsNullOrWhiteSpace(TryReadStoredDeviceToken(dataPath, logger));

    public static bool HasStoredDeviceTokenForRole(string dataPath, string role, IOpenClawLogger? logger = null) =>
        !string.IsNullOrWhiteSpace(TryReadStoredDeviceTokenForRole(dataPath, role, logger));

    private static string? ResolveStoredToken(string dataPath, DeviceTokenReadResult result)
    {
        if (result.Status == DeviceTokenReadStatus.Resolved)
            return result.Token;
        if (result.Status == DeviceTokenReadStatus.Missing)
            return null;

        var keyPath = Path.Combine(dataPath, "device-key-ed25519.json");
        Exception cause = result.Status == DeviceTokenReadStatus.Unreadable
            ? new IOException(result.Detail ?? "Identity file could not be read.")
            : new InvalidDataException(result.Detail ?? "Identity file is invalid.");
        throw new DeviceIdentityLoadException(keyPath, cause);
    }

    /// <summary>
    /// Sets the operator <c>DeviceToken</c> field to <c>null</c> in
    /// <c>device-key-ed25519.json</c> without deleting the file.
    /// Preserves all other fields (Ed25519 keypair, algorithm, timestamps,
    /// NodeDeviceToken).
    /// </summary>
    /// <returns>
    /// <c>true</c> if the token was cleared; <c>false</c> if the file was
    /// absent or the <c>DeviceToken</c> field was already null/empty
    /// (idempotent skip).
    /// </returns>
    public static bool TryClearDeviceToken(string dataPath, IOpenClawLogger? logger = null) =>
        TryClearDeviceTokenForRole(dataPath, "operator", logger);

    /// <summary>
    /// Atomically clears <em>all</em> device-token fields (DeviceToken,
    /// DeviceTokenScopes, NodeDeviceToken, NodeDeviceTokenScopes) from
    /// <c>device-key-ed25519.json</c> while preserving the Ed25519 keypair,
    /// deviceId, algorithm, and all other properties. Uses raw JSON filtering
    /// so unknown/extra fields are preserved, and writes atomically via
    /// temp-file + rename.
    /// </summary>
    /// <returns>
    /// <c>true</c> if at least one token field was present and cleared;
    /// <c>false</c> if the file was absent or already had no tokens.
    /// </returns>
    public static bool TryClearAllDeviceTokens(string dataPath, IOpenClawLogger? logger = null)
    {
        var result = BeginClearAllDeviceTokens(dataPath, logger);
        return result.Success && result.TokensCleared;
    }

    public static DeviceTokenClearResult BeginClearAllDeviceTokens(
        string dataPath,
        IOpenClawLogger? logger = null)
    {
        var keyPath = Path.Combine(dataPath, "device-key-ed25519.json");
        try
        {
            return WithIdentityFileLock(keyPath, () =>
            {
                if (!File.Exists(keyPath))
                    return new DeviceTokenClearResult(Success: true, TokensCleared: false);

                try
                {
                    var json = File.ReadAllText(keyPath);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        const string error = "device-key-ed25519.json root is not a JSON object.";
                        logger?.Warn($"Failed to clear all device tokens: {error}");
                        return new DeviceTokenClearResult(false, false, Error: error);
                    }

                    var data = root.Deserialize<DeviceKeyData>();
                    if (data == null)
                    {
                        const string error = "device-key-ed25519.json did not contain an object.";
                        logger?.Warn($"Failed to clear all device tokens: {error}");
                        return new DeviceTokenClearResult(false, false, Error: error);
                    }
                    _ = ValidateAndReconstruct(data);

                    bool hadTokens = false;
                    using var ms = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(
                        ms,
                        new JsonWriterOptions { Indented = true }))
                    {
                        writer.WriteStartObject();
                        foreach (var prop in root.EnumerateObject())
                        {
                            if (prop.Name is "DeviceToken" or "DeviceTokenScopes" or
                                "NodeDeviceToken" or "NodeDeviceTokenScopes")
                            {
                                hadTokens = true;
                                continue;
                            }
                            prop.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }

                    if (!hadTokens)
                        return new DeviceTokenClearResult(Success: true, TokensCleared: false);

                    var content = Encoding.UTF8.GetString(ms.ToArray());
                    AtomicWriteKeyFileRawCore(keyPath, content);
                    var transaction = new DeviceTokenClearTransaction(
                        keyPath,
                        json,
                        ClearedFileExisted: true,
                        ClearedContentHash: ComputeContentHash(content));
                    logger?.Info("All device tokens cleared from device-key-ed25519.json (keypair preserved).");
                    return new DeviceTokenClearResult(true, true, transaction);
                }
                catch (Exception ex) when (IsIdentityLoadFailure(ex))
                {
                    logger?.Warn($"Failed to clear all device tokens: {ex.Message}");
                    return new DeviceTokenClearResult(false, false, Error: ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            logger?.Warn($"Failed to acquire device identity lock for token clear: {ex.Message}");
            return new DeviceTokenClearResult(false, false, Error: ex.Message);
        }
    }

    public static bool TryRestoreClearedDeviceTokens(
        DeviceTokenClearTransaction transaction,
        IOpenClawLogger? logger = null) =>
        RestoreClearedDeviceTokens(transaction, logger).Outcome ==
            DeviceTokenRestoreOutcome.Restored;

    /// <summary>Atomically promotes a validated identity snapshot without changing an existing key.</summary>
    public static DeviceIdentityReplacementTransaction ReplaceValidatedIdentity(
        string dataPath, string? expectedOriginalJson, string replacementJson)
    {
        var path = Path.Combine(dataPath, "device-key-ed25519.json");
        return WithIdentityFileLock(path, () =>
        {
            var original = File.Exists(path) ? File.ReadAllText(path) : null;
            if (!string.Equals(original, expectedOriginalJson, StringComparison.Ordinal))
                throw new InvalidOperationException("Stored gateway credentials changed during the connection check. Go back and reopen the connection editor to reload them.");
            var replacement = ValidateAndReconstruct(
                JsonSerializer.Deserialize<DeviceKeyData>(replacementJson)
                ?? throw new InvalidDataException("The validated identity is empty."));
            if (original is not null)
            {
                var previous = ValidateAndReconstruct(
                    JsonSerializer.Deserialize<DeviceKeyData>(original)
                    ?? throw new InvalidDataException("The saved identity is empty."));
                if (previous.DeviceId != replacement.DeviceId)
                    throw new InvalidOperationException("A same-gateway transaction cannot replace its device key.");
            }
            var transaction = new DeviceIdentityReplacementTransaction(path, original, ComputeContentHash(replacementJson));
            AtomicWriteKeyFileRawCore(path, replacementJson);
            return transaction;
        });
    }

    /// <summary>Removes only an unchanged newly created identity. Caller must hold registry admission while invoking this.</summary>
    public static bool RemoveCreatedIdentity(DeviceIdentityReplacementTransaction creation)
    {
        if (creation.OriginalJson is not null)
            throw new ArgumentException("Cleanup requires a newly created identity.", nameof(creation));
        return WithIdentityFileLock(creation.IdentityPath, () =>
        {
            var key = Path.GetFullPath(creation.IdentityPath);
            var directory = Path.GetDirectoryName(key)!;
            if (!Directory.Exists(directory)) return true;
            var parent = Path.GetDirectoryName(directory);
            if (Path.GetFileName(key) != "device-key-ed25519.json" ||
                parent is not null && File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
                !File.Exists(key) || File.GetAttributes(key).HasFlag(FileAttributes.ReparsePoint) ||
                Directory.EnumerateFileSystemEntries(directory).Any(path => path != key))
                return false;
            if (ComputeContentHash(File.ReadAllText(key)) != creation.AppliedContentHash) return false;
            File.Delete(key);
            Directory.Delete(directory, recursive: false);
            return true;
        });
    }

    public static DeviceTokenRestoreResult RestoreValidatedIdentity(DeviceIdentityReplacementTransaction transaction)
    {
        try
        {
            return WithIdentityFileLock(transaction.IdentityPath, () =>
            {
                if (!File.Exists(transaction.IdentityPath) ||
                    ComputeContentHash(File.ReadAllText(transaction.IdentityPath)) != transaction.AppliedContentHash)
                    return new DeviceTokenRestoreResult(DeviceTokenRestoreOutcome.Superseded);
                if (transaction.OriginalJson is null)
                    File.Delete(transaction.IdentityPath);
                else
                    AtomicWriteKeyFileRawCore(transaction.IdentityPath, transaction.OriginalJson);
                return new DeviceTokenRestoreResult(DeviceTokenRestoreOutcome.Restored);
            });
        }
        catch (Exception ex)
        {
            return new DeviceTokenRestoreResult(DeviceTokenRestoreOutcome.Failed, ex.Message);
        }
    }

    public static DeviceTokenRestoreResult RestoreClearedDeviceTokens(
        DeviceTokenClearTransaction transaction,
        IOpenClawLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        try
        {
            return WithIdentityFileLock(transaction.IdentityPath, () =>
            {
                try
                {
                    var exists = File.Exists(transaction.IdentityPath);
                    var unchanged = !transaction.ClearedFileExisted && !exists;
                    if (transaction.ClearedFileExisted && exists)
                    {
                        unchanged = string.Equals(
                            ComputeContentHash(File.ReadAllText(transaction.IdentityPath)),
                            transaction.ClearedContentHash,
                            StringComparison.Ordinal);
                    }

                    if (!unchanged)
                        return new DeviceTokenRestoreResult(
                            DeviceTokenRestoreOutcome.Superseded);

                    AtomicWriteKeyFileRawCore(transaction.IdentityPath, transaction.BackupJson);
                    logger?.Info("Device tokens restored after failed direct connection.");
                    return new DeviceTokenRestoreResult(DeviceTokenRestoreOutcome.Restored);
                }
                catch (Exception ex)
                {
                    logger?.Warn($"Failed to restore cleared device tokens: {ex.Message}");
                    return new DeviceTokenRestoreResult(
                        DeviceTokenRestoreOutcome.Failed,
                        ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            logger?.Warn($"Failed to acquire device identity lock for token restore: {ex.Message}");
            return new DeviceTokenRestoreResult(
                DeviceTokenRestoreOutcome.Failed,
                ex.Message);
        }
    }

    /// <summary>
    /// Sets the role-specific device token field to <c>null</c> in
    /// <c>device-key-ed25519.json</c> without deleting the file. Preserves the
    /// Ed25519 keypair and unrelated role tokens.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the token was cleared; <c>false</c> if the file was
    /// absent or the role token was already null/empty.
    /// </returns>
    public static bool TryClearDeviceTokenForRole(string dataPath, string role, IOpenClawLogger? logger = null) =>
        ClearDeviceTokenForRoleCore(dataPath, role, expectedToken: null, logger);

    /// <summary>
    /// Clears the role-specific device token only while it still exactly equals
    /// <paramref name="expectedToken"/>. The comparison happens under the identity
    /// file lock, so a credential another connection refreshed in the meantime is
    /// never discarded. Use this to retire a token a gateway has just rejected; the
    /// keypair, device id, and unrelated role tokens are preserved.
    /// </summary>
    /// <returns>
    /// <c>true</c> only when the matching token was cleared; <c>false</c> if the file
    /// was absent, the token was already empty, or it no longer matched.
    /// </returns>
    public static bool TryClearDeviceTokenForRoleIfMatches(
        string dataPath, string role, string expectedToken, IOpenClawLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedToken);
        return ClearDeviceTokenForRoleCore(dataPath, role, expectedToken, logger);
    }

    private static bool ClearDeviceTokenForRoleCore(
        string dataPath, string role, string? expectedToken, IOpenClawLogger? logger)
    {
        var tokenRole = ParseDeviceTokenRole(role);
        var keyPath = Path.Combine(dataPath, "device-key-ed25519.json");
        try
        {
            return WithIdentityFileLock(keyPath, () =>
            {
                if (!File.Exists(keyPath))
                    return false;

                try
                {
                    var json = File.ReadAllText(keyPath);
                    var data = JsonSerializer.Deserialize<DeviceKeyData>(json);
                    if (data == null)
                        return false;

                    var token = tokenRole == DeviceTokenRole.Node
                        ? data.NodeDeviceToken
                        : data.DeviceToken;
                    if (string.IsNullOrEmpty(token))
                        return false;

                    // Re-read and compare inside the lock: a concurrent handshake may
                    // already have replaced the rejected credential with a valid one.
                    if (expectedToken is not null &&
                        !string.Equals(token, expectedToken, StringComparison.Ordinal))
                    {
                        logger?.Info(
                            "Stored device token no longer matches the rejected credential; leaving it in place.");
                        return false;
                    }

                    if (tokenRole == DeviceTokenRole.Node)
                    {
                        data.NodeDeviceToken = null;
                        data.NodeDeviceTokenScopes = null;
                    }
                    else
                    {
                        data.DeviceToken = null;
                        data.DeviceTokenScopes = null;
                    }

                    AtomicWriteKeyFile(keyPath, data);
                    logger?.Info($"{(tokenRole == DeviceTokenRole.Node ? "NodeDeviceToken" : "DeviceToken")} cleared from device-key-ed25519.json (file preserved).");
                    return true;
                }
                catch (IOException ex)
                {
                    logger?.Warn($"Failed to clear device token: {ex.Message}");
                    return false;
                }
                catch (UnauthorizedAccessException ex)
                {
                    logger?.Warn($"Failed to clear device token: {ex.Message}");
                    return false;
                }
                catch (JsonException ex)
                {
                    logger?.Warn($"Failed to clear device token: {ex.Message}");
                    return false;
                }
            });
        }
        catch (Exception ex)
        {
            logger?.Warn($"Failed to acquire device identity lock for role token clear: {ex.Message}");
            return false;
        }
    }
    
    public DeviceIdentity(string dataPath, IOpenClawLogger? logger = null)
        : this(dataPath, logger, DeviceIdentityFileSystem.Instance)
    {
    }

    internal DeviceIdentity(
        string dataPath,
        IOpenClawLogger? logger,
        IDeviceIdentityFileSystem fileSystem)
    {
        _keyPath = Path.Combine(dataPath, "device-key-ed25519.json");
        _logger = logger ?? NullLogger.Instance;
        _fileSystem = fileSystem;
    }
    
    /// <summary>
    /// Initialize the device identity. Existing files load fail-closed; a new
    /// identity is published only when the path is conclusively absent.
    /// </summary>
    public void Initialize()
    {
        bool identityExists;
        try
        {
            identityExists = _fileSystem.IdentityFileExists(_keyPath);
        }
        catch (Exception ex) when (IsIdentityLoadFailure(ex))
        {
            throw CreateLoadException(ex);
        }

        if (identityExists)
        {
            LoadExisting();
            return;
        }

        GenerateNewOrLoadWinner();
    }

    /// <summary>Validates and loads an existing identity without creating or rewriting it.</summary>
    public void LoadExisting()
    {
        try
        {
            var json = _fileSystem.ReadAllText(_keyPath);
            var data = JsonSerializer.Deserialize<DeviceKeyData>(json)
                ?? throw new InvalidDataException("Identity JSON did not contain an object.");

            var material = ValidateAndReconstruct(data);
            ApplyIdentity(data, material.PrivateKey, material.PublicKey, material.DeviceId);

            _logger.Info($"Loaded Ed25519 device identity: {_deviceId![..16]}...");
        }
        catch (DeviceIdentityLoadException)
        {
            throw;
        }
        catch (Exception ex) when (IsIdentityLoadFailure(ex))
        {
            throw CreateLoadException(ex);
        }
    }

    /// <summary>
    /// Loads an existing identity while holding the identity writer mutex, without waiting for a writer.
    /// Returns false when another operation owns the mutex.
    /// </summary>
    public bool TryLoadExistingUnderWriterLock()
    {
        using var mutex = new Mutex(initiallyOwned: false, GetIdentityMutexName(_keyPath));
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.Zero); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                return false;

            LoadExisting();
            return true;
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }

    private static IdentityMaterial ValidateAndReconstruct(DeviceKeyData data)
    {
        if (string.IsNullOrWhiteSpace(data.PrivateKeyBase64))
            throw new InvalidDataException("Identity private key is missing.");

        var privateKey = Convert.FromBase64String(data.PrivateKeyBase64);
        if (privateKey.Length != Ed25519.SecretKeySize)
        {
            throw new InvalidDataException(
                $"Identity private key must be {Ed25519.SecretKeySize} bytes.");
        }

        var publicKey = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(privateKey, 0, publicKey, 0);

        if (!string.IsNullOrWhiteSpace(data.PublicKeyBase64))
        {
            var storedPublicKey = Convert.FromBase64String(data.PublicKeyBase64);
            if (!CryptographicOperations.FixedTimeEquals(publicKey, storedPublicKey))
                throw new InvalidDataException("Identity public key does not match the private key.");
        }

        var deviceId = ComputeDeviceId(publicKey);
        if (string.IsNullOrWhiteSpace(data.DeviceId))
            throw new InvalidDataException("Identity device ID is missing.");
        if (!string.Equals(data.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Identity device ID does not match the keypair.");
        if (!string.IsNullOrWhiteSpace(data.Algorithm) &&
            !string.Equals(data.Algorithm, "Ed25519", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Identity algorithm is not Ed25519.");
        }

        return new IdentityMaterial(privateKey, publicKey, deviceId);
    }

    private void GenerateNewOrLoadWinner()
    {
        try
        {
            GenerateNewOrLoadWinnerCore();
        }
        catch (DeviceIdentityLoadException)
        {
            throw;
        }
        catch (Exception ex) when (IsIdentityLoadFailure(ex))
        {
            throw CreateLoadException(ex);
        }
    }

    private void GenerateNewOrLoadWinnerCore()
    {
        _logger.Info("Generating new Ed25519 device keypair...");

        var privateKey = new byte[Ed25519.SecretKeySize];
        RandomNumberGenerator.Fill(privateKey);
        var publicKey = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(privateKey, 0, publicKey, 0);
        var deviceId = ComputeDeviceId(publicKey);

        var data = new DeviceKeyData
        {
            PrivateKeyBase64 = Convert.ToBase64String(privateKey),
            PublicKeyBase64 = Convert.ToBase64String(publicKey),
            DeviceId = deviceId,
            Algorithm = "Ed25519",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        var dir = Path.GetDirectoryName(_keyPath);
        if (!string.IsNullOrEmpty(dir) && !_fileSystem.DirectoryExists(dir))
        {
            _fileSystem.CreateDirectory(dir);
        }
        if (!string.IsNullOrEmpty(dir))
            McpAuthToken.TryRestrictDataDirectoryAcl(dir);

        if (!TryCreateKeyFile(data))
        {
            _logger.Info("Another process created the Ed25519 device identity; loading the persisted identity.");
            LoadCreateWinner();
            return;
        }

        ApplyIdentity(data, privateKey, publicKey, deviceId);
        _logger.Info($"Generated new Ed25519 device identity: {deviceId}");
    }

    private void LoadCreateWinner()
    {
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                LoadExisting();
                return;
            }
            catch (DeviceIdentityLoadException ex) when (
                attempt < maxAttempts &&
                IsTransientSharingFailure(ex.InnerException))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(attempt * 10));
            }
        }
    }

    private bool TryCreateKeyFile(DeviceKeyData data)
    {
        var json = JsonSerializer.Serialize(data, JsonSerializerOptionsCache.WriteIndented);
        var dir = Path.GetDirectoryName(_keyPath);
        var tempDir = string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
        var tempPath = Path.Combine(
            tempDir,
            $".{Path.GetFileName(_keyPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            _fileSystem.WriteAllText(tempPath, json);
            McpAuthToken.TryRestrictSensitiveFileAcl(tempPath);

            try
            {
                _fileSystem.MoveFileNoOverwrite(tempPath, _keyPath);
            }
            catch (IOException ex) when (IsAlreadyExists(ex))
            {
                return false;
            }

            McpAuthToken.TryRestrictSensitiveFileAcl(_keyPath);
            return true;
        }
        finally
        {
            try
            {
                if (_fileSystem.FileExists(tempPath))
                    _fileSystem.DeleteFile(tempPath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"DeviceIdentity.TryCreateKeyFile: temp cleanup failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void ApplyIdentity(
        DeviceKeyData data,
        byte[] privateKey,
        byte[] publicKey,
        string deviceId)
    {
        _privateKey = privateKey;
        _publicKey = publicKey;
        _deviceId = deviceId;
        _deviceToken = data.DeviceToken;
        _deviceTokenScopes = NormalizeScopes(data.DeviceTokenScopes);
        _nodeDeviceToken = data.NodeDeviceToken;
        _nodeDeviceTokenScopes = NormalizeScopes(data.NodeDeviceTokenScopes);
    }

    private DeviceIdentityLoadException CreateLoadException(Exception ex)
    {
        _logger.Error(
            $"Failed to load device key. Identity path left unchanged: {DescribeException(ex)}");
        return new DeviceIdentityLoadException(_keyPath, ex);
    }

    private static bool IsIdentityLoadFailure(Exception ex) =>
        ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or FormatException
            or ArgumentException
            or InvalidDataException
            or InvalidOperationException
            or CryptographicException;

    private static bool IsAlreadyExists(IOException ex)
    {
        var nativeError = ex.HResult & 0xFFFF;
        return nativeError is 17 or 80 or 183;
    }

    private static bool IsTransientSharingFailure(Exception? ex)
    {
        if (ex is not IOException ioException)
            return false;

        var nativeError = ioException.HResult & 0xFFFF;
        return nativeError is 32 or 33;
    }

    private static string ComputeDeviceId(byte[] publicKey)
    {
        var hashBytes = SHA256.HashData(publicKey);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }
    
    /// <summary>
    /// Sign a payload for device authentication.
    /// </summary>
    [Obsolete("Use SignConnectPayloadV3 instead. This method hardcodes v2 format with node-specific values.")]
    public string SignPayload(string nonce, long signedAtMs, string clientId, string authToken)
    {
        if (_privateKey == null || _deviceId == null)
            throw new InvalidOperationException("Device not initialized");
        
        // Build the payload to sign
        var payload = BuildDebugPayload(nonce, signedAtMs, clientId, authToken);
        
        // Sign with Ed25519
        var dataBytes = Encoding.UTF8.GetBytes(payload);
        var signature = SignEd25519(dataBytes);
        
        // Return base64url encoded signature
        return Base64UrlEncode(signature);
    }

    /// <summary>
    /// Sign a v3 connect payload for operator/client connections.
    /// Format: v3|{deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{tokenOrEmpty}|{nonce}|{platform}|{deviceFamily}
    /// </summary>
    public string SignConnectPayloadV3(
        string nonce,
        long signedAtMs,
        string clientId,
        string clientMode,
        string role,
        IEnumerable<string> scopes,
        string authToken,
        string platform,
        string deviceFamily)
    {
        if (_privateKey == null)
            throw new InvalidOperationException("Device not initialized");

        var payload = BuildConnectPayloadV3(
            nonce,
            signedAtMs,
            clientId,
            clientMode,
            role,
            scopes,
            authToken,
            platform,
            deviceFamily);

        var dataBytes = Encoding.UTF8.GetBytes(payload);
        var signature = SignEd25519(dataBytes);
        return Base64UrlEncode(signature);
    }

    /// <summary>
    /// Build the v3 connect payload string for signing/debugging.
    /// Format: v3|{deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{tokenOrEmpty}|{nonce}|{platform}|{deviceFamily}
    /// </summary>
    public string BuildConnectPayloadV3(
        string nonce,
        long signedAtMs,
        string clientId,
        string clientMode,
        string role,
        IEnumerable<string> scopes,
        string authToken,
        string platform,
        string deviceFamily)
    {
        if (_deviceId == null)
            throw new InvalidOperationException("Device not initialized");

        var scopesCsv = string.Join(",", scopes ?? Array.Empty<string>());
        var safeToken = authToken ?? string.Empty;
        var safeNonce = nonce ?? string.Empty;

        return $"v3|{_deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{safeToken}|{safeNonce}|{NormalizeAuthMetadata(platform)}|{NormalizeAuthMetadata(deviceFamily)}";
    }

    private static string NormalizeAuthMetadata(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        var builder = new StringBuilder(trimmed.Length);
        foreach (var character in trimmed)
        {
            builder.Append(character is >= 'A' and <= 'Z'
                ? (char)(character + 32)
                : character);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Sign a v2 connect payload for compatibility mode.
    /// Format: v2|{deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{tokenOrEmpty}|{nonce}
    /// </summary>
    public string SignConnectPayloadV2(
        string nonce,
        long signedAtMs,
        string clientId,
        string clientMode,
        string role,
        IEnumerable<string> scopes,
        string authToken)
    {
        if (_privateKey == null)
            throw new InvalidOperationException("Device not initialized");

        var payload = BuildConnectPayloadV2(
            nonce,
            signedAtMs,
            clientId,
            clientMode,
            role,
            scopes,
            authToken);

        var dataBytes = Encoding.UTF8.GetBytes(payload);
        var signature = SignEd25519(dataBytes);
        return Base64UrlEncode(signature);
    }

    /// <summary>
    /// Build the v2 connect payload string for signing/debugging.
    /// Format: v2|{deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{tokenOrEmpty}|{nonce}
    /// </summary>
    public string BuildConnectPayloadV2(
        string nonce,
        long signedAtMs,
        string clientId,
        string clientMode,
        string role,
        IEnumerable<string> scopes,
        string authToken)
    {
        if (_deviceId == null)
            throw new InvalidOperationException("Device not initialized");

        var scopesCsv = string.Join(",", scopes ?? Array.Empty<string>());
        var safeToken = authToken ?? string.Empty;
        var safeNonce = nonce ?? string.Empty;

        return $"v2|{_deviceId}|{clientId}|{clientMode}|{role}|{scopesCsv}|{signedAtMs}|{safeToken}|{safeNonce}";
    }
    
    /// <summary>
    /// Build the legacy v2 payload string for node connections.
    /// </summary>
    [Obsolete("Use BuildConnectPayloadV3 instead. This method hardcodes v2 format with node-specific values.")]
    public string BuildDebugPayload(string nonce, long signedAtMs, string clientId, string authToken)
    {
        if (_deviceId == null)
            throw new InvalidOperationException("Device not initialized");
            
        // - clientId must match client.id in connect request
        // - clientMode = "node"
        // - role = "node" 
        // - scopes = empty
        // - token = the auth.token being used in the connect request
        return $"v2|{_deviceId}|{clientId}|node|node||{signedAtMs}|{authToken}|{nonce}";
    }
    
    /// <summary>
    /// Store the device token received after pairing approval
    /// </summary>
    public void StoreDeviceToken(string token)
    {
        StoreDeviceTokenCore(token, null);
    }

    public void StoreDeviceTokenWithScopes(string token, IEnumerable<string>? scopes)
    {
        StoreDeviceTokenCore(token, NormalizeScopes(scopes));
    }

    public void StoreDeviceTokenForRole(string role, string token, IEnumerable<string>? scopes = null)
    {
        var tokenRole = ParseDeviceTokenRole(role);
        if (tokenRole == DeviceTokenRole.Node)
        {
            StoreNodeDeviceTokenCore(token, NormalizeScopes(scopes));
            return;
        }

        StoreDeviceTokenCore(token, NormalizeScopes(scopes));
    }

    private static DeviceTokenRole ParseDeviceTokenRole(string role) => role switch
    {
        "operator" => DeviceTokenRole.Operator,
        "node" => DeviceTokenRole.Node,
        _ => throw new ArgumentOutOfRangeException(nameof(role), "Device token role must be 'operator' or 'node'.")
    };

    private void StoreDeviceTokenCore(string token, string[]? scopes)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Device token cannot be empty.", nameof(token));

        try
        {
            WithIdentityFileLock(_keyPath, () =>
            {
                try
                {
                    var data = ReadCurrentIdentityForTokenUpdate();
                    data.DeviceToken = token;
                    data.DeviceTokenScopes = scopes;
                    AtomicWriteKeyFile(_keyPath, data);
                    _deviceToken = token;
                    _deviceTokenScopes = scopes;
                    _logger.Info("Device token stored");
                    return 0;
                }
                catch (DeviceIdentityLoadException) { throw; }
                catch (Exception ex) when (IsIdentityLoadFailure(ex)) { throw CreateLoadException(ex); }
            });
        }
        catch (DeviceIdentityLoadException) { throw; }
        catch (Exception ex) when (IsIdentityLoadFailure(ex)) { throw CreateLoadException(ex); }
    }

    private void StoreNodeDeviceTokenCore(string token, string[]? scopes)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Device token cannot be empty.", nameof(token));

        try
        {
            WithIdentityFileLock(_keyPath, () =>
            {
                try
                {
                    var data = ReadCurrentIdentityForTokenUpdate();
                    data.NodeDeviceToken = token;
                    data.NodeDeviceTokenScopes = scopes;
                    AtomicWriteKeyFile(_keyPath, data);
                    _nodeDeviceToken = token;
                    _nodeDeviceTokenScopes = scopes;
                    _logger.Info("Node device token stored");
                    return 0;
                }
                catch (DeviceIdentityLoadException) { throw; }
                catch (Exception ex) when (IsIdentityLoadFailure(ex)) { throw CreateLoadException(ex); }
            });
        }
        catch (DeviceIdentityLoadException) { throw; }
        catch (Exception ex) when (IsIdentityLoadFailure(ex)) { throw CreateLoadException(ex); }
    }

    private DeviceKeyData ReadCurrentIdentityForTokenUpdate()
    {
        if (_deviceId == null)
            throw new InvalidOperationException("Device not initialized");
        if (!File.Exists(_keyPath))
            throw new FileNotFoundException("Device identity file is missing.", _keyPath);

        var json = File.ReadAllText(_keyPath);
        var data = JsonSerializer.Deserialize<DeviceKeyData>(json)
            ?? throw new InvalidDataException("Identity file was empty or invalid.");
        var material = ValidateAndReconstruct(data);
        if (!string.Equals(material.DeviceId, _deviceId, StringComparison.Ordinal))
            throw new InvalidDataException("Identity file changed while updating its device token.");

        return data;
    }

    /// <summary>
    /// Atomic write of device-key JSON: serialize to a sibling temp file
    /// (<c>.&lt;name&gt;.&lt;guid&gt;.tmp</c>), lock its ACL, then
    /// <see cref="File.Move(string,string,bool)"/> with overwrite=true. The
    /// rename is atomic on NTFS — a process-kill or power-loss mid-write
    /// either leaves the existing key file intact or replaces it wholesale,
    /// never a torn/zero-byte file that the next LoadOrCreate would silently
    /// rotate the identity over.
    /// Same shape as <see cref="OpenClaw.Shared.Mcp.McpAuthToken"/>.
    /// </summary>
    private static void AtomicWriteKeyFile(string path, DeviceKeyData data)
    {
        var json = JsonSerializer.Serialize(data, JsonSerializerOptionsCache.WriteIndented);
        AtomicWriteKeyFileRaw(path, json);
    }

    /// <summary>
    /// Atomically writes pre-serialized JSON content to a device-key file path
    /// using temp-file + rename. Use this when restoring a backup or writing
    /// content that is already serialized.
    /// </summary>
    public static void AtomicWriteKeyFileRaw(string path, string jsonContent)
    {
        WithIdentityFileLock(path, () =>
        {
            AtomicWriteKeyFileRawCore(path, jsonContent);
            return 0;
        });
    }

    private static void AtomicWriteKeyFileRawCore(string path, string jsonContent)
    {
        var dir = Path.GetDirectoryName(path);
        var tempDir = string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
        var tempPath = Path.Combine(tempDir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, jsonContent);
            McpAuthToken.TryRestrictSensitiveFileAcl(tempPath);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"DeviceIdentity.AtomicWriteKeyFile: write failed for '{path}': {ex.GetType().Name}: {ex.Message}");
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (Exception delEx) { System.Diagnostics.Trace.WriteLine($"DeviceIdentity.AtomicWriteKeyFile: temp cleanup failed: {delEx.GetType().Name}: {delEx.Message}"); }
            throw;
        }
        McpAuthToken.TryRestrictSensitiveFileAcl(path);
    }

    private static T WithIdentityFileLock<T>(string path, Func<T> action)
    {
        var normalizedPath = Path.GetFullPath(path);
        var localLock = s_identityFileLocks.GetOrAdd(normalizedPath, static _ => new object());
        lock (localLock)
        {
            using var mutex = new Mutex(initiallyOwned: false, GetIdentityMutexName(normalizedPath));
            var acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(15)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                    throw new IOException("Timed out waiting for the device identity writer lock.");
                return action();
            }
            finally
            {
                if (acquired)
                    mutex.ReleaseMutex();
            }
        }
    }

    private static string GetIdentityMutexName(string path)
    {
        var normalizedPath = Path.GetFullPath(path);
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath.ToUpperInvariant())));
        return OperatingSystem.IsWindows()
            ? $@"Local\OpenClaw.DeviceIdentity.{hash}"
            : $"OpenClaw.DeviceIdentity.{hash}";
    }

    private static string ComputeContentHash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string[]? NormalizeScopes(IEnumerable<string>? scopes)
    {
        if (scopes == null)
            return null;

        var normalized = scopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Select(scope => scope.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return normalized.Length == 0 ? null : normalized;
    }

    private static string DescribeException(Exception ex)
    {
        var message = $"{ex.GetType().Name}: {ex.Message}";
        return ex.InnerException == null
            ? message
            : $"{message} (inner {ex.InnerException.GetType().Name}: {ex.InnerException.Message})";
    }

    private byte[] SignEd25519(byte[] data)
    {
        if (_privateKey == null)
            throw new InvalidOperationException("Device not initialized");

        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(_privateKey, 0, data, 0, data.Length, signature, 0);
        return signature;
    }
    
    private static string Base64UrlEncode(byte[] data)
    {
        return Convert.ToBase64String(data)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
    
    private enum DeviceTokenRole
    {
        Operator,
        Node
    }

    private sealed record IdentityMaterial(
        byte[] PrivateKey,
        byte[] PublicKey,
        string DeviceId);

    private class DeviceKeyData
    {
        public string? PrivateKeyBase64 { get; set; }
        public string? PublicKeyBase64 { get; set; }
        public string? DeviceId { get; set; }
        public string? DeviceToken { get; set; }
        public string[]? DeviceTokenScopes { get; set; }
        public string? NodeDeviceToken { get; set; }
        public string[]? NodeDeviceTokenScopes { get; set; }
        public string? Algorithm { get; set; }
        public long CreatedAt { get; set; }
    }
}
