namespace OpenClaw.Shared;

/// <summary>
/// Indicates that the Gateway transport confirmed a request was not written.
/// </summary>
public sealed class GatewayRequestNotSentException : InvalidOperationException
{
    public GatewayRequestNotSentException(string message)
        : base(message)
    {
    }
}

/// <summary>Why a request that may have reached the Gateway has no observed outcome.</summary>
public enum GatewayRequestOutcomeUnknownReason
{
    DeadlineExpired,
    Cancelled,
    ConnectionLost,
}

/// <summary>
/// The request frame may have been written, but no reply was observed. The Gateway may have
/// accepted or completed the work, so callers must reconcile through an authoritative read
/// instead of resending.
/// </summary>
public sealed class GatewayRequestOutcomeUnknownException : Exception
{
    public GatewayRequestOutcomeUnknownException(
        string method,
        GatewayRequestOutcomeUnknownReason reason,
        Exception? innerException = null)
        : base($"The outcome of {method} is unknown ({reason}).", innerException)
    {
        Method = method;
        Reason = reason;
    }

    public string Method { get; }

    public GatewayRequestOutcomeUnknownReason Reason { get; }
}

public sealed class GatewayConnectionLostException : OperationCanceledException
{
    public GatewayConnectionLostException(
        int? closeStatusCode,
        string? closeStatusDescription)
        : base(BuildMessage(closeStatusCode))
    {
        CloseStatusCode = closeStatusCode;
        CloseStatusDescription = closeStatusDescription;
    }

    public int? CloseStatusCode { get; }

    public string? CloseStatusDescription { get; }

    private static string BuildMessage(int? closeStatusCode) =>
        closeStatusCode is null
            ? "Gateway connection lost while waiting for wizard response"
            : $"Gateway connection lost while waiting for wizard response (WebSocket close {closeStatusCode})";
}
