// Read the active Gateway's existing identity for Diagnostics, without creating or changing it.
using OpenClaw.Shared;

namespace OpenClawTray.Pages;

/// <summary>
/// Fields the Diagnostics page may copy from the active gateway identity.
/// The private key is read to validate the keypair, but only public values are returned.
/// </summary>
internal static class DiagnosticsDeviceIdentity
{
    public readonly record struct CopyFields(string DeviceId, string PublicKey);

    public static bool TryReadCopyFields(string identityDirectory, out CopyFields fields)
    {
        var identity = new DeviceIdentity(identityDirectory);
        if (!identity.TryLoadExistingUnderWriterLock())
        {
            fields = default;
            return false;
        }
        var publicKey = identity.PublicKeyBase64Url.Replace('-', '+').Replace('_', '/');
        fields = new(identity.DeviceId, publicKey.PadRight((publicKey.Length + 3) / 4 * 4, '='));
        return true;
    }

    public static string Shorten(string deviceId) =>
        deviceId.Length > 24
            ? string.Concat(deviceId.AsSpan(0, 16), "…", deviceId.AsSpan(deviceId.Length - 6))
            : deviceId;
}
