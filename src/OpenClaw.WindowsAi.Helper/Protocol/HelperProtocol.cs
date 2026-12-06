// Wire contract for the Windows AI helper's JSONL stdin/stdout protocol, version 1.
//
// Usage:
//   var parsed = HelperProtocol.Parse(line, limits);
//   if (parsed.Error is { } error) await write(HelperProtocol.Result(parsed.Id, parsed.Op, error.Outcome, d => d["detail"] = error.Detail));
//
// Every stdout line is one compact JSON object. The first line is a hello; every request
// receives exactly one result carrying the request's id. Text fields never include exception
// messages, because SDK errors may contain rejected content.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenClaw.WindowsAi.Helper.Protocol;

internal static class HelperOutcome
{
    public const string Ok = "ok";
    public const string InvalidRequest = "invalid_request";
    public const string UnsupportedVersion = "unsupported_version";
    public const string UnknownOp = "unknown_op";
    public const string Busy = "busy";
    public const string GenerationDisabled = "generation_disabled";
    public const string UnsupportedArchitecture = "unsupported_architecture";
    public const string FrameworkMissing = "framework_missing";
    public const string ModelLoadFailed = "model_load_failed";
    public const string RestartRequired = "restart_required";
    public const string BlockedByPolicy = "blocked_by_policy";
    public const string PromptBlocked = "prompt_blocked";
    public const string ResponseBlocked = "response_blocked";
    public const string ContextExceeded = "context_exceeded";
    public const string Failed = "failed";
    public const string Timeout = "timeout";
    public const string ShuttingDown = "shutting_down";
}

internal sealed record ParsedRequest(
    string? Id,
    string? Op,
    GenerationRequest? Generation,
    TimeSpan? Deadline,
    (string Outcome, string Detail)? Error);

internal static class HelperProtocol
{
    public const int Version = 1;
    public const string HelperName = "openclaw-windows-ai-helper";
    public const string SdkPackage = "AionInstructPreview.Text.Framework";
    public const string SdkVersion = "1.1.1";
    public const string OpStatus = "status";
    public const string OpGenerate = "generate";
    public const int MaxIdChars = 128;
    public const string GateExecutionProviderAcquisitionUngated = "execution_provider_acquisition_ungated";
    public const string GateOperatorAllowed = "operator_allowed_execution_provider_acquisition";

    public static ParsedRequest Parse(string line, HelperLimits limits)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return Fail(null, null, HelperOutcome.InvalidRequest, "malformed_json");
        }

        string? id = null;
        string? op = null;
        try
        {
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Fail(null, null, HelperOutcome.InvalidRequest, "request_not_object");

                if (root.TryGetProperty("id", out var idElement))
                {
                    if (idElement.ValueKind != JsonValueKind.String)
                        return Fail(null, null, HelperOutcome.InvalidRequest, "invalid_id");
                    id = idElement.GetString();
                }
                if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars)
                    return Fail(null, null, HelperOutcome.InvalidRequest, "invalid_id");

                if (!root.TryGetProperty("v", out var version)
                    || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var v)
                    || v != Version)
                {
                    return Fail(id, null, HelperOutcome.UnsupportedVersion, "expected_v1");
                }

                op = root.TryGetProperty("op", out var opElement) && opElement.ValueKind == JsonValueKind.String
                    ? opElement.GetString()
                    : null;
                return op switch
                {
                    OpStatus => new ParsedRequest(id, op, null, null, null),
                    OpGenerate => ParseGenerate(root, id, limits),
                    _ => Fail(id, null, HelperOutcome.UnknownOp, "unknown_op"),
                };
            }
        }
        catch (InvalidOperationException)
        {
            // JsonDocument accepts lone surrogate escapes, but decoding those strings fails.
            return Fail(id, op, HelperOutcome.InvalidRequest, "invalid_utf16");
        }
    }

    public static JsonObject Hello(Guid bootId, bool generationEnabled, HelperLimits limits) => new()
    {
        ["v"] = Version,
        ["type"] = "hello",
        ["protocol"] = Version,
        ["helper"] = HelperName,
        ["bootId"] = bootId.ToString("D"),
        ["sdk"] = new JsonObject { ["package"] = SdkPackage, ["version"] = SdkVersion },
        ["generationEnabled"] = generationEnabled,
        ["limits"] = new JsonObject
        {
            ["defaultDeadlineMs"] = (long)limits.DefaultDeadline.TotalMilliseconds,
            ["maxDeadlineMs"] = (long)limits.MaxDeadline.TotalMilliseconds,
            ["maxRequestChars"] = limits.MaxRequestChars,
            ["maxPromptUtf8Bytes"] = limits.MaxPromptUtf8Bytes,
        },
    };

    public static JsonObject Result(string? id, string? op, string outcome)
    {
        var result = new JsonObject
        {
            ["v"] = Version,
            ["type"] = "result",
            ["id"] = id,
            ["outcome"] = outcome,
        };
        if (op is not null)
            result["op"] = op;
        return result;
    }

    public static JsonObject Status(string id, EngineStatus status, bool generationEnabled, bool busy)
    {
        var result = Result(id, OpStatus, HelperOutcome.Ok);
        result["architecture"] = new JsonObject
        {
            ["process"] = status.ProcessArchitecture,
            ["supported"] = status.ArchitectureSupported,
        };
        result["framework"] = new JsonObject
        {
            ["windowsAppRuntime"] = Presence(status.WindowsAppRuntime),
            ["aionInstructPreview"] = Presence(status.AionFramework),
        };
        result["generation"] = new JsonObject
        {
            ["enabled"] = generationEnabled,
            ["gate"] = generationEnabled ? GateOperatorAllowed : GateExecutionProviderAcquisitionUngated,
        };
        result["model"] = status.ModelState;
        result["busy"] = busy;
        // The SDK exposes no readiness query; only a completed CreateAsync proves the model loads.
        result["npuReadiness"] = "unknown";
        return result;
    }

    public static JsonObject Generation(string id, EngineGenerationResult engineResult)
    {
        var result = Result(id, OpGenerate, engineResult.Outcome);
        if (engineResult.Outcome == HelperOutcome.Ok)
            result["text"] = engineResult.Text ?? string.Empty;
        AddFailure(result, engineResult.HResult, engineResult.Detail);
        return result;
    }

    public static void AddFailure(JsonObject result, int? hresult, string? detail)
    {
        if (hresult is { } hr)
            result["hresult"] = FormatHResult(hr);
        if (detail is not null)
            result["detail"] = detail;
    }

    public static string FormatHResult(int hresult) =>
        "0x" + hresult.ToString("X8", CultureInfo.InvariantCulture);

    private static JsonObject Presence(PackagePresence presence)
    {
        var node = new JsonObject { ["state"] = presence.State };
        AddFailure(node, presence.HResult, presence.Detail);
        return node;
    }

    private static ParsedRequest ParseGenerate(JsonElement root, string id, HelperLimits limits)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("v" or "id" or "op" or "prompt" or "system"
                or "temperature" or "topP" or "topK" or "deadlineMs"))
            {
                return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "unsupported_field");
            }
        }

        if (!root.TryGetProperty("prompt", out var promptElement)
            || promptElement.ValueKind != JsonValueKind.String
            || promptElement.GetString() is not { Length: > 0 } prompt)
        {
            return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "prompt_required");
        }
        if (Encoding.UTF8.GetByteCount(prompt) > limits.MaxPromptUtf8Bytes)
            return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "prompt_too_large");

        string? system = null;
        if (root.TryGetProperty("system", out var systemElement) && systemElement.ValueKind != JsonValueKind.Null)
        {
            if (systemElement.ValueKind != JsonValueKind.String)
                return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "invalid_system");
            system = systemElement.GetString();
            if (Encoding.UTF8.GetByteCount(system!) > limits.MaxPromptUtf8Bytes)
                return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "system_too_large");
        }

        if (!TryReadNonNegativeFloat(root, "temperature", out var temperature))
            return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "invalid_temperature");
        if (!TryReadNonNegativeFloat(root, "topP", out var topP) || topP > 1)
            return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "invalid_top_p");

        uint? topK = null;
        if (root.TryGetProperty("topK", out var topKElement) && topKElement.ValueKind != JsonValueKind.Null)
        {
            if (topKElement.ValueKind != JsonValueKind.Number || !topKElement.TryGetUInt32(out var k) || k == 0)
                return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "invalid_top_k");
            topK = k;
        }

        var deadline = limits.DefaultDeadline;
        if (root.TryGetProperty("deadlineMs", out var deadlineElement) && deadlineElement.ValueKind != JsonValueKind.Null)
        {
            if (deadlineElement.ValueKind != JsonValueKind.Number
                || !deadlineElement.TryGetInt64(out var ms)
                || ms <= 0
                || ms > limits.MaxDeadline.TotalMilliseconds)
            {
                return Fail(id, OpGenerate, HelperOutcome.InvalidRequest, "deadline_out_of_range");
            }
            deadline = TimeSpan.FromMilliseconds(ms);
        }

        return new ParsedRequest(
            id,
            OpGenerate,
            new GenerationRequest(prompt, system, temperature, topP, topK),
            deadline,
            null);
    }

    private static bool TryReadNonNegativeFloat(JsonElement root, string name, out float? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number))
            return false;
        var single = (float)number;
        if (!float.IsFinite(single) || single < 0)
            return false;
        value = single;
        return true;
    }

    private static ParsedRequest Fail(string? id, string? op, string outcome, string detail) =>
        new(id, op, null, null, (outcome, detail));
}
