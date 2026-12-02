using System.Runtime.CompilerServices;

namespace OpenClaw.Connection.Tests;

/// <summary>
/// Successful shared-token calls leave the operator Connecting because the fixture
/// handshake never finishes. The product budget is 15 seconds. Leave it at zero
/// unless a call needs to observe a later rejection.
/// </summary>
internal static class SharedTokenHandshakeTimeoutIsolation
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        var name = GatewayConnectionManager.SharedTokenHandshakeTimeoutEnvironmentVariable;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            Environment.SetEnvironmentVariable(name, "0");
    }
}
