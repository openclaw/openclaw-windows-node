using System.Text.Json;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.ExecApprovals;
#if !OPENCLAW_TRAY_TESTS
using OpenClawTray.Helpers;
#endif

namespace OpenClawTray.Chat;

internal sealed record ChatApprovalIdentity(string RequestId, string? AlternateId);
internal sealed record ChatEventMapping(ChatEvent? Event, ChatApprovalIdentity? Approval = null);
internal sealed record ChatTerminalApprovalMapping(
    string Phase,
    string ApprovalId,
    string ApprovalSlug,
    string Decision);

internal sealed record ChatFlattenedToolEvents(
    ChatToolStartEvent Start,
    ChatToolOutputEvent Output);

internal static class ChatEventMapper
{
    internal static ChatEventMapping Map(AgentEventInfo evt, Func<string, string>? getString = null)
    {
        var stream = evt.Stream?.ToLowerInvariant();
        if (string.IsNullOrEmpty(stream))
            return new(null);

        // Live assistant text is rendered from chat frames only. Older Gateways also
        // send it as agent assistant deltas; rendering both duplicates the reply.
        return stream switch
        {
            "reasoning" => new(MapReasoning(evt)),
            "thinking" => new(MapThinking(evt)),
            "lifecycle" => new(MapLifecycle(evt, getString)),
            "tool" => new(MapTool(evt)),
            "item" => new(MapItem(evt)),
            "command_output" => new(MapCommandOutput(evt)),
            "patch" => new(MapPatch(evt)),
            "job" => new(MapJob(evt)),
            "approval" => MapApproval(evt),
            "compaction" => new(MapCompaction(evt)),
            "run_status" => new(MapRunStatus(evt)),
            "fallback" => new(MapFallback(evt, getString)),
            "notice" => new(MapNotice(evt, getString)),
            "codex_app_server.guardian" => new(MapGuardianNotice(evt, getString)),
            "usage" => new(MapUsage(evt)),
            _ => new(null),
        };
    }

    internal static bool IsLifecycleStart(AgentEventInfo evt) =>
        string.Equals(evt.Stream, "lifecycle", StringComparison.OrdinalIgnoreCase) &&
        evt.Data.ValueKind == JsonValueKind.Object &&
        evt.Data.TryGetProperty("phase", out var phase) &&
        string.Equals(phase.GetString(), "start", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Character count of a gateway <c>thinking</c> archive delta (<c>{ text, delta }</c>). The
    /// timeline ignores this stream, but it is the only live signal while a model reasons.
    /// Persistence receipts on the same stream carry no <c>delta</c> and return null.
    /// </summary>
    internal static int? ThinkingDeltaLength(AgentEventInfo evt) =>
        string.Equals(evt.Stream, "thinking", StringComparison.OrdinalIgnoreCase) &&
        evt.Data.ValueKind == JsonValueKind.Object &&
        evt.Data.TryGetProperty("delta", out var delta) &&
        delta.ValueKind == JsonValueKind.String
            ? delta.GetString()?.Length ?? 0
            : null;

    /// <summary>
    /// Run-cumulative output tokens from a gateway <c>usage</c> event, emitted once per completed
    /// model call as <c>{ outputTokens, usageReport? }</c>.
    /// </summary>
    internal static long? RunOutputTokens(AgentEventInfo evt) =>
        string.Equals(evt.Stream, "usage", StringComparison.OrdinalIgnoreCase) &&
        evt.Data.ValueKind == JsonValueKind.Object &&
        evt.Data.TryGetProperty("outputTokens", out var tokens) &&
        tokens.ValueKind == JsonValueKind.Number &&
        tokens.TryGetInt64(out var value)
            ? value
            : null;

    internal static bool IsTerminalRunEvent(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return false;
        if (string.Equals(evt.Stream, "lifecycle", StringComparison.OrdinalIgnoreCase) &&
            evt.Data.TryGetProperty("phase", out var phase))
        {
            var value = phase.GetString();
            return string.Equals(value, "end", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "error", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(evt.Stream, "job", StringComparison.OrdinalIgnoreCase) &&
            evt.Data.TryGetProperty("state", out var state))
        {
            var value = state.GetString();
            return string.Equals(value, "done", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "error", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    internal static ChatResponseOutputKind? ClassifyInboundOutput(
        AgentEventInfo evt,
        ChatEvent mapped)
    {
        if (string.Equals(evt.Stream, "lifecycle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(evt.Stream, "job", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return mapped switch
        {
            ChatMessageEvent or ChatMessageDeltaEvent => ChatResponseOutputKind.Assistant,
            ChatPreambleEvent { Complete: true, Text.Length: > 0 } => ChatResponseOutputKind.Assistant,
            ChatThinkingEvent or ChatReasoningEvent or ChatReasoningDeltaEvent or ChatReasoningStreamEvent or ChatReasoningReceiptEvent or
                ChatIntentEvent => ChatResponseOutputKind.Reasoning,
            ChatToolStartEvent or ChatToolPresentationEvent or
                ChatToolOutputEvent or ChatToolErrorEvent or
                ChatPermissionRequestEvent => ChatResponseOutputKind.Tool,
            ChatStatusEvent or ChatErrorEvent or ChatReasoningEndEvent or
                ChatTurnEndEvent or ChatUserMessageEvent => null,
            _ => null,
        };
    }

    internal static bool IsTerminalApprovalPhase(string phase)
    {
        if (string.IsNullOrEmpty(phase))
            return false;

        return string.Equals(phase, "resolved", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "denied", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "aborted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "canceled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "cancelled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "expired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "timeout", StringComparison.OrdinalIgnoreCase)
            || string.Equals(phase, "error", StringComparison.OrdinalIgnoreCase);
    }

    internal static ChatTerminalApprovalMapping? MapTerminalApproval(
        AgentEventInfo evt)
    {
        if (!string.Equals(evt.Stream, "approval", StringComparison.OrdinalIgnoreCase) ||
            evt.Data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        var phase = StringProperty(evt.Data, "phase");
        return IsTerminalApprovalPhase(phase)
            ? new ChatTerminalApprovalMapping(
                phase,
                StringProperty(evt.Data, "approvalId"),
                StringProperty(evt.Data, "approvalSlug"),
                StringProperty(evt.Data, "decision"))
            : null;
    }

    internal static ChatPermissionDecision MapTerminalApprovalDecision(
        string phase,
        string? decision = null)
    {
        if (string.Equals(phase, "resolved", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(
                    decision,
                    ChatPermissionActionKeys.AllowAlways,
                    StringComparison.OrdinalIgnoreCase))
            {
                return ChatPermissionDecision.AllowedAlways;
            }
            if (string.Equals(
                    decision,
                    ChatPermissionActionKeys.Deny,
                    StringComparison.OrdinalIgnoreCase))
            {
                return ChatPermissionDecision.Denied;
            }
            return ChatPermissionDecision.Allowed;
        }

        return string.Equals(phase, "denied", StringComparison.OrdinalIgnoreCase)
            ? ChatPermissionDecision.Denied
            : ChatPermissionDecision.Expired;
    }

    internal static ChatFlattenedToolEvents MapFlattenedToolOutput(
        string text,
        string? runId)
    {
        var kind = NativeToolProjector.ClassifyFlattenedToolOutput(text);
        var label = NativeToolProjector.ExtractFlattenedToolSummary(text);
        return new(
            new ChatToolStartEvent(
                label,
                kind,
                IdentityStrength:
                    NativeToolProjector.ClassifyHistoryIdentityStrength(kind),
                RunId: runId),
            new ChatToolOutputEvent(text, RunId: runId));
    }

    private static ChatEvent? MapReasoning(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        if (evt.Data.TryGetProperty("delta", out var deltaProperty) &&
            deltaProperty.ValueKind == JsonValueKind.String &&
            deltaProperty.GetString() is { Length: > 0 } delta)
        {
            return new ChatReasoningDeltaEvent(delta, AssistantPresentation(evt));
        }

        var content = evt.Data.TryGetProperty("content", out var contentProperty) &&
                      contentProperty.ValueKind == JsonValueKind.String
            ? contentProperty.GetString()
            : evt.Data.TryGetProperty("text", out var textProperty) &&
              textProperty.ValueKind == JsonValueKind.String
                ? textProperty.GetString()
                : null;
        return string.IsNullOrEmpty(content) ? null : new ChatReasoningEvent(content, AssistantPresentation(evt), IsStreaming: true);
    }

    private static ChatEvent? MapThinking(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(evt.RunId))
            return null;
        var itemId = NativeToolProjector.GetStringProperty(evt.Data, "itemId").Trim();
        if (itemId.Length == 0)
            return null;
        if (NativeToolProjector.GetStringProperty(evt.Data, "phase") == "persisted")
        {
            var messageId = NativeToolProjector.GetStringProperty(evt.Data, "messageId").Trim();
            var messageRunId = NativeToolProjector.GetStringProperty(evt.Data, "messageRunId").Trim();
            return messageId.Length > 0 && messageRunId.Length > 0
                ? new ChatReasoningReceiptEvent(evt.RunId, itemId, messageRunId, messageId) : null;
        }
        return evt.Data.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
            ? new ChatReasoningStreamEvent(evt.RunId, itemId, text.GetString()!.Trim(), evt.Ts) : null;
    }

    private static ChatMessagePresentation AssistantPresentation(AgentEventInfo evt)
    {
        var source = evt.Data;
        foreach (var key in new[] { "message", "partial", "item" })
            if (evt.Data.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.Object)
            {
                source = child;
                break;
            }
        var facts = OpenClawGatewayClient.ReadChatPresentation(
            source, JsonSerializer.SerializeToElement(new { runId = evt.RunId }));
        return facts with
        {
            RunId = facts.RunId ?? evt.RunId,
            Phase = OpenClawGatewayClient.ReadAssistantEventPhase(evt.Data),
        };
    }

    internal static IEnumerable<ChatEvent> MapContentTool(ChatToolContentInfo tool, string? runId, string? sessionId = null)
    {
        if (tool.Kind == ChatToolContentKind.Call)
        {
            var args = ChatHistoryReplayProjection.ProjectToolArgs(tool.Args);
            yield return new ChatToolStartEvent(
                ChatHistoryReplayProjection.ToolLabel(tool.ToolName, args),
                tool.ToolName, args, tool.CallId, RunId: runId, HandoffInput: tool.HandoffInput,
                InputDetails: NativeToolProjector.ProjectInputDetails(tool.Args, tool.ToolName),
                ParentCallId: tool.ParentCallId, ActivityFacts: tool.ActivityFacts);
        }
        else
        {
            var output = NativeToolProjector.TruncateToolOutput(tool.Text ?? "");
            yield return tool.IsError
                ? new ChatToolErrorEvent(output, tool.CallId, RunId: runId,
                    ResultReference: NativeToolProjector.ProjectResultReference(tool, sessionId), ActivityFacts: tool.ActivityFacts)
                : new ChatToolOutputEvent(output, tool.CallId, RunId: runId,
                    HandoffReceipt: tool.HandoffReceipt,
                    ResultReference: NativeToolProjector.ProjectResultReference(tool, sessionId),
                    DiffFacts: tool.ResultDiffFacts, ActivityFacts: tool.ActivityFacts);
        }
    }

    private static ChatEvent? MapLifecycle(AgentEventInfo evt, Func<string, string>? getString)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object ||
            !evt.Data.TryGetProperty("phase", out var phaseProperty))
        {
            return null;
        }

        return phaseProperty.GetString()?.ToLowerInvariant() switch
        {
            "start" => new ChatThinkingEvent("", evt.RunId),
            "waiting-approval" => new ChatProgressEvent("Waiting for approval"),
            "approval-resolved" => new ChatProgressEvent("Working"),
            "fallback" or "fallback_cleared" => MapFallback(evt, getString),
            "end" => new ChatTurnEndEvent(),
            "error" => new ChatErrorEvent(ResolveErrorText(evt)),
            _ => null,
        };
    }

    private static ChatEvent? MapTool(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;

        var phase = NativeToolProjector.GetStringProperty(evt.Data, "phase");
        var identity = NativeToolProjector.ExtractToolIdentity(evt.Data);
        var toolArgs = NativeToolProjector.ExtractSafeToolDisplayArgs(evt.Data);
        var label = NativeToolProjector.ExtractToolLabel(evt.Data, toolArgs);
        var toolCallId = NativeToolProjector.ExtractToolCorrelationId(evt.Data);

        return phase.ToLowerInvariant() switch
        {
            "input_delta" when !string.IsNullOrEmpty(toolCallId) => new ChatToolStartEvent(
                label, identity.Name, ToolArgs: toolArgs, ToolCallId: toolCallId,
                IdentityStrength: identity.Strength, RunId: evt.RunId,
                Feedback: new(evt.Seq, PreparingInput: true, Diff: ReadLiveDiff(evt.Data))),
            "review" when !string.IsNullOrEmpty(toolCallId) && ReadToolReview(evt.Data) is { } review =>
                new ChatToolStartEvent(label, identity.Name, ToolCallId: toolCallId,
                    IdentityStrength: identity.Strength, RunId: evt.RunId,
                    Feedback: new(evt.Seq, Review: review)),
            "update" => new ChatToolProgressEvent(
                NativeToolProjector.ExtractToolResultText(evt.Data, string.Empty, "partialResult"),
                toolCallId, evt.RunId, evt.Seq),
            "start" => new ChatToolStartEvent(
                label,
                identity.Name,
                ToolArgs: toolArgs,
                ToolCallId: toolCallId,
                IdentityStrength: identity.Strength,
                RunId: evt.RunId,
                HandoffInput: ChatToolHandoff.ReadInput(identity.Name,
                    evt.Data.TryGetProperty("args", out var args) ? args : null),
                InputDetails: NativeToolProjector.ExtractInputDetails(evt.Data, identity.Name),
                ParentCallId: NativeToolProjector.GetStringProperty(evt.Data, "parentToolCallId") is { Length: > 0 } parent
                    ? parent : null,
                ActivityFacts: ChatToolActivityFacts.Read(evt.Data),
                IsExecutionStart: true,
                ProducerStartedAtMs: ProducerTimestampMs(evt.Ts)),
            "result" when NativeToolProjector.IsToolResultError(evt.Data) =>
                new ChatToolErrorEvent(
                    NativeToolProjector.ExtractToolResultErrorText(evt.Data),
                    ToolCallId: toolCallId,
                    RunId: evt.RunId,
                    ErrorTextQuality: NativeToolProjector.HasSafeToolErrorSummary(evt.Data)
                        ? ChatToolErrorTextQuality.SafeSummary
                        : ChatToolErrorTextQuality.Unspecified),
            "result" => new ChatToolOutputEvent(
                NativeToolProjector.ExtractToolResultText(evt.Data, string.Empty),
                ToolCallId: toolCallId,
                RunId: evt.RunId,
                HandoffReceipt: evt.Data.TryGetProperty("result", out var result)
                    ? ChatToolHandoff.ReadReceipt(result) : null,
                DiffFacts: evt.Data.TryGetProperty("result", out var diffResult)
                    ? ChatToolResultDiffFacts.Read(diffResult) : null),
            "error" => new ChatToolErrorEvent(
                NativeToolProjector.ExtractToolErrorText(evt.Data, label),
                ToolCallId: toolCallId,
                RunId: evt.RunId),
            _ => null,
        };
    }

    private static ChatToolDiffStat? ReadLiveDiff(JsonElement data) =>
        data.TryGetProperty("diff", out var diff) && diff.ValueKind == JsonValueKind.Object
        && diff.TryGetProperty("added", out var added) && added.ValueKind == JsonValueKind.Number
        && added.TryGetInt64(out var a) && a >= 0
        && diff.TryGetProperty("removed", out var removed) && removed.ValueKind == JsonValueKind.Number
        && removed.TryGetInt64(out var r) && r >= 0
            ? new(a, r) : null;

    private static string? ReviewText(JsonElement data, string key, int limit)
    {
        var value = NativeToolProjector.SanitizeToolDisplayValue(
            NativeToolProjector.GetStringProperty(data, key))?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;
        if (value.Length <= limit)
            return value;
        return value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];
    }

    private static ChatToolReview? ReadToolReview(JsonElement data)
    {
        if (!data.TryGetProperty("review", out var review) || review.ValueKind != JsonValueKind.Object
            || ReviewText(review, "id", 256) is not { } id
            || ReviewText(review, "label", 80) is not { } label
            || ReviewText(review, "status", 32) is not { } status
            || status is not ("in_progress" or "approved" or "denied" or "timed_out" or "aborted"))
            return null;
        return new(id, label, status, ReviewText(review, "riskLevel", 40),
            ReviewText(review, "userAuthorization", 40), ReviewText(review, "rationale", 2000));
    }

    private static ChatEvent? MapGuardianNotice(AgentEventInfo evt, Func<string, string>? getString)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        var phase = NativeToolProjector.GetStringProperty(evt.Data, "phase");
        var status = NativeToolProjector.GetStringProperty(evt.Data, "status");
        // Targeted reviews are delivered on the generic, correlated tool review path.
        if (phase is "started" or "completed"
            && ReviewText(evt.Data, "targetItemId", 256) is not null)
            return null;
        var (key, label) = (phase, status) switch
        {
            ("strict_review_required", _) => ("Required", "Provider review required"),
            ("warning", _) => ("Warning", "Provider review warning"),
            ("started", "inProgress") => ("Working", "Provider review in progress"),
            ("completed", "approved") => ("Approved", "Provider review approved"),
            ("completed", "denied") => ("Denied", "Provider review did not approve the request"),
            ("completed", "timedOut") => ("TimedOut", "Provider review timed out"),
            ("completed", "aborted") => ("Aborted", "Provider review canceled"),
            _ => ((string?)null, (string?)null),
        };
        if (label is null)
            return null;
        var text = string.Join("\n", new[] { Localized("Chat_Review_" + key, label, getString), ReviewText(evt.Data, "message", 2000),
            ReviewText(evt.Data, "rationale", 2000) }.Where(value => value is not null));
        return new ChatStatusEvent(text, phase is "warning" or "strict_review_required" ||
            status is "denied" or "timedOut" or "aborted" ? ChatTone.Warning : ChatTone.Info);
    }

    private static ChatEvent? MapItem(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;

        var kind = NativeToolProjector.GetStringProperty(evt.Data, "kind");
        var phase = NativeToolProjector.GetStringProperty(evt.Data, "phase");
        if (string.Equals(kind, "preamble", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(evt.RunId))
                return null;
            var preambleId = NativeToolProjector.GetStringProperty(evt.Data, "itemId").Trim();
            if (preambleId.Length == 0)
                preambleId = NativeToolProjector.GetStringProperty(evt.Data, "id").Trim();
            var text = ChatContentFormatting.NormalizePreamble(
                NativeToolProjector.GetStringProperty(evt.Data, "progressText"));
            return new ChatPreambleEvent(evt.RunId, preambleId.Length == 0 ? null : preambleId, text, evt.Seq,
                text.Length == 0 || phase is not ("start" or "update"));
        }
        if (string.Equals(kind, "reasoning", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(phase, "end", StringComparison.OrdinalIgnoreCase)
                ? new ChatReasoningEndEvent()
                : null;
        }

        if (string.Equals(kind, "command", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(kind, "patch", StringComparison.OrdinalIgnoreCase))
        {
            var normalizedPhase = phase.ToLowerInvariant();
            if (normalizedPhase is not ("start" or "update" or "end"))
                return null;

            var toolCallId = NativeToolProjector.ExtractToolCorrelationId(evt.Data);
            var childStatus = NativeToolProjector.GetStringProperty(evt.Data, "status");
            var childIdentity = NativeToolProjector.ExtractToolIdentity(evt.Data);
            var commandArgs = NativeToolProjector.ExtractSafeToolDisplayArgs(evt.Data);
            if (normalizedPhase == "end")
            {
                if (IsErrorLikeToolStatus(childStatus))
                {
                    return new ChatToolErrorEvent(
                        NativeToolProjector.ExtractToolErrorText(
                            evt.Data,
                            ToolStatusFallback(childStatus)),
                        ToolCallId: toolCallId,
                        RunId: evt.RunId, ActivityFacts: ChatToolActivityFacts.Read(evt.Data));
                }

                if (IsCompletedToolStatus(childStatus))
                {
                    return new ChatToolOutputEvent(
                        string.Empty,
                        ToolCallId: toolCallId,
                        RunId: evt.RunId, ActivityFacts: ChatToolActivityFacts.Read(evt.Data));
                }

                return string.IsNullOrWhiteSpace(toolCallId)
                    ? null
                    : new ChatToolPresentationEvent(
                        toolCallId,
                        childIdentity.Name,
                        childIdentity.Strength,
                        commandArgs,
                        ActivatesTurn: false,
                        RunId: evt.RunId,
                        InputDetails: NativeToolProjector.ExtractInputDetails(evt.Data, childIdentity.Name),
                        ActivityFacts: ChatToolActivityFacts.Read(evt.Data));
            }

            if (string.IsNullOrWhiteSpace(toolCallId))
                return null;

            return new ChatToolPresentationEvent(
                toolCallId,
                childIdentity.Name,
                childIdentity.Strength,
                commandArgs,
                ActivatesTurn: normalizedPhase == "start",
                RunId: evt.RunId,
                InputDetails: NativeToolProjector.ExtractInputDetails(evt.Data, childIdentity.Name),
                ActivityFacts: ChatToolActivityFacts.Read(evt.Data));
        }

        if (!string.Equals(kind, "tool", StringComparison.OrdinalIgnoreCase))
            return null;

        var title = NativeToolProjector.GetStringProperty(evt.Data, "title");
        var identity = NativeToolProjector.ExtractToolIdentity(evt.Data);
        var toolArgs = NativeToolProjector.ExtractSafeToolDisplayArgs(evt.Data);
        var label = NativeToolProjector.FirstToolDisplayValue(toolArgs);
        if (string.IsNullOrWhiteSpace(label))
            label = NativeToolProjector.SanitizeToolDisplayValue(title);
        var itemId = NativeToolProjector.ExtractToolCorrelationId(evt.Data);
        var status = NativeToolProjector.GetStringProperty(evt.Data, "status");

        return phase.ToLowerInvariant() switch
        {
            "update" when !string.IsNullOrEmpty(itemId) => new ChatToolPresentationEvent(
                itemId, identity.Name, identity.Strength, toolArgs, ActivatesTurn: false, RunId: evt.RunId,
                InputDetails: NativeToolProjector.ExtractInputDetails(evt.Data, identity.Name), ActivityFacts: ChatToolActivityFacts.Read(evt.Data)),
            "start" => new ChatToolStartEvent(
                label,
                identity.Name,
                ToolArgs: toolArgs,
                ToolCallId: itemId,
                IdentityStrength: identity.Strength,
                RunId: evt.RunId,
                InputDetails: NativeToolProjector.ExtractInputDetails(evt.Data, identity.Name),
                ActivityFacts: ChatToolActivityFacts.Read(evt.Data),
                IsExecutionStart: true,
                ProducerStartedAtMs: ProducerTimestampMs(evt.Ts)),
            "end" when IsErrorLikeToolStatus(status) => new ChatToolErrorEvent(
                NativeToolProjector.ExtractToolErrorText(
                    evt.Data,
                    ToolStatusFallback(status)),
                ToolCallId: itemId,
                RunId: evt.RunId, ActivityFacts: ChatToolActivityFacts.Read(evt.Data)),
            "end" => new ChatToolOutputEvent(
                string.Empty,
                ToolCallId: itemId,
                RunId: evt.RunId, ActivityFacts: ChatToolActivityFacts.Read(evt.Data)),
            "error" => new ChatToolErrorEvent(
                NativeToolProjector.SanitizeToolDisplayValue(title),
                ToolCallId: itemId,
                RunId: evt.RunId, ActivityFacts: ChatToolActivityFacts.Read(evt.Data)),
            _ => null,
        };
    }

    internal static long? ProducerTimestampMs(double timestamp) =>
        double.IsFinite(timestamp) && timestamp > 0 &&
        timestamp <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? (long)timestamp
            : null;

    private static ChatEvent? MapCommandOutput(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        var phase = StringProperty(evt.Data, "phase").ToLowerInvariant();
        if (phase is "update" or "delta")
            return new ChatToolProgressEvent(
                phase == "delta" ? StringProperty(evt.Data, "delta") : NativeToolProjector.ExtractCommandOutputText(evt.Data),
                NativeToolProjector.ExtractToolCorrelationId(evt.Data), evt.RunId, evt.Seq, Append: phase == "delta");
        if (phase != "end")
            return null;

        var output = NativeToolProjector.ExtractCommandOutputText(evt.Data);
        var itemId = NativeToolProjector.ExtractToolCorrelationId(evt.Data);
        var status = NativeToolProjector.GetStringProperty(evt.Data, "status");
        if (IsErrorLikeToolStatus(status))
        {
            var fallback = string.IsNullOrEmpty(output)
                ? ToolStatusFallback(status)
                : output;
            return new ChatToolErrorEvent(
                NativeToolProjector.ExtractToolErrorText(evt.Data, fallback),
                ToolCallId: itemId,
                RunId: evt.RunId);
        }

        if (string.IsNullOrEmpty(output) && !IsCompletedToolStatus(status))
            return null;

        return new ChatToolOutputEvent(
            output,
            ToolCallId: itemId,
            RunId: evt.RunId);
    }

    private static ChatEvent? MapPatch(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object ||
            !string.Equals(
                NativeToolProjector.GetStringProperty(evt.Data, "phase"),
                "end",
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ChatToolOutputEvent(
            NativeToolProjector.ExtractPatchSummaryText(evt.Data),
            ToolCallId: NativeToolProjector.ExtractToolCorrelationId(evt.Data),
            RunId: evt.RunId);
    }

    private static bool IsErrorLikeToolStatus(string status) =>
        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase);

    private static bool IsCompletedToolStatus(string status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);

    private static string ToolStatusFallback(string status) =>
        string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase)
            ? "Tool blocked"
            : "Tool failed";

    private static ChatEvent? MapCompaction(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        return StringProperty(evt.Data, "phase") switch
        {
            "start" => new ChatProgressEvent("Compacting context"),
            "end" when evt.Data.TryGetProperty("willRetry", out var retry) && retry.ValueKind == JsonValueKind.True =>
                new ChatProgressEvent("Retrying after context compaction"),
            "end" => new ChatProgressEvent("Working"),
            _ => null,
        };
    }

    private static ChatEvent? MapRunStatus(AgentEventInfo evt) =>
        evt.Data.ValueKind == JsonValueKind.Object && StringProperty(evt.Data, "phase") == "retrying"
            ? new ChatProgressEvent("Retrying the model request",
                evt.Data.TryGetProperty("retryAt", out var retryAt)
                && retryAt.ValueKind == JsonValueKind.Number
                && retryAt.TryGetDouble(out var retryAtMs) && double.IsFinite(retryAtMs)
                && retryAtMs is > 0 and < 253402300799999
                    ? (long)retryAtMs : null)
            : null;

    private static ChatEvent? MapUsage(AgentEventInfo evt)
    {
        if (string.IsNullOrWhiteSpace(evt.RunId) || evt.Seq <= 0 || evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        if (evt.Data.TryGetProperty("usageReport", out var report) && report.ValueKind == JsonValueKind.Object &&
            StringProperty(report, "state") == "unavailable")
            return new ChatRunUsageEvent(evt.RunId, null, evt.Seq);
        return evt.Data.TryGetProperty("outputTokens", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var tokens) && tokens >= 0 ? new ChatRunUsageEvent(evt.RunId, tokens, evt.Seq) : null;
    }

    private static ChatEvent? MapFallback(AgentEventInfo evt, Func<string, string>? getString)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        var model = NativeToolProjector.SanitizeToolDisplayValue(
            StringProperty(evt.Data, "activeModel"));
        if (string.IsNullOrWhiteSpace(model))
            model = NativeToolProjector.SanitizeToolDisplayValue(StringProperty(evt.Data, "toModel"));
        return new ChatStatusEvent(
            StringProperty(evt.Data, "phase") == "fallback_cleared"
                ? Localized("Chat_Status_PrimaryRestored", "Primary model restored", getString)
                : string.IsNullOrWhiteSpace(model)
                    ? Localized("Chat_Status_FallbackSwitching", "Switching to a fallback model", getString)
                    : string.Format(Localized("Chat_Status_FallbackModel", "Using fallback model: {0}", getString), model),
            ChatTone.Warning);
    }

    private static ChatEvent? MapNotice(AgentEventInfo evt, Func<string, string>? getString)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        if (StringProperty(evt.Data, "reason") == "chat_stream_incomplete")
            return new ChatStatusEvent(Localized("Chat_Status_StreamIncomplete",
                "Live response is incomplete. Reconnect or reload conversation history to recover.", getString), ChatTone.Info);
        var text = NativeToolProjector.SanitizeToolDisplayValue(StringProperty(evt.Data, "message"));
        return string.IsNullOrWhiteSpace(text) ? null : new ChatStatusEvent(text, ChatTone.Info);
    }

    private static string Localized(string key, string fallback, Func<string, string>? getString)
    {
        var value = (getString ?? LocalizationHelper.GetString)(key);
        return string.IsNullOrEmpty(value) || value == key ? fallback : value;
    }

    private static ChatEvent? MapJob(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object)
            return null;
        return StringProperty(evt.Data, "state").ToLowerInvariant() switch
        {
            "done" => new ChatTurnEndEvent(),
            "error" => new ChatErrorEvent(ResolveErrorText(evt)),
            _ => null,
        };
    }

    private static ChatEventMapping MapApproval(AgentEventInfo evt)
    {
        if (evt.Data.ValueKind != JsonValueKind.Object ||
            !string.Equals(
                StringProperty(evt.Data, "phase"),
                "requested",
                StringComparison.OrdinalIgnoreCase))
        {
            return new(null);
        }

        var approvalId = StringProperty(evt.Data, "approvalId");
        var slug = StringProperty(evt.Data, "approvalSlug");
        var requestId = !string.IsNullOrEmpty(slug) ? slug : approvalId;
        if (string.IsNullOrEmpty(requestId))
            return new(null);

        var hostStatus = ExecApprovalCommandDisplaySanitizer.SanitizeWithStatus(StringProperty(evt.Data, "host"));
        var host = hostStatus.Text;
        var commandStatus = ExecApprovalCommandDisplaySanitizer.SanitizeWithStatus(StringProperty(evt.Data, "command"));
        var titleStatus = ExecApprovalCommandDisplaySanitizer.SanitizeWithStatus(StringProperty(evt.Data, "title"));
        var title = titleStatus.Text;
        var messageStatus = ExecApprovalCommandDisplaySanitizer.SanitizeWithStatus(StringProperty(evt.Data, "message"));
        var detail = string.IsNullOrEmpty(messageStatus.Text)
            ? commandStatus.Text
            : string.IsNullOrEmpty(commandStatus.Text)
                ? messageStatus.Text
                : messageStatus.Text + "\n\n" + commandStatus.Text;
        if (string.IsNullOrWhiteSpace(commandStatus.Text))
        {
            const string missingCommand =
                "No command was included with this approval, so only Deny is available.";
            detail = string.IsNullOrEmpty(detail) ? missingCommand : detail + "\n\n" + missingCommand;
        }

        var canReviewInFull = !string.IsNullOrWhiteSpace(commandStatus.Text)
            && !commandStatus.Truncated && !commandStatus.Oversized && !commandStatus.UnsafeConcealment
            && !messageStatus.Truncated && !messageStatus.Oversized && !messageStatus.UnsafeConcealment
            && !hostStatus.Truncated && !hostStatus.Oversized && !hostStatus.UnsafeConcealment
            && !titleStatus.Truncated && !titleStatus.Oversized && !titleStatus.UnsafeConcealment;
        var mapped = new ChatPermissionRequestEvent(
            requestId,
            !string.IsNullOrEmpty(title) ? title : "Exec approval",
            !string.IsNullOrEmpty(host) ? host : "node",
            detail,
            canReviewInFull ? ChatPermissionActionKeys.ExecApprovalDefaults : [ChatPermissionActionKeys.Deny]);
        var alternateId = !string.IsNullOrEmpty(slug) ? approvalId : slug;
        return new(mapped, new ChatApprovalIdentity(requestId, alternateId));
    }

    private static string StringProperty(JsonElement data, string name) =>
        data.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    /// <summary>
    /// Display form of a Gateway-supplied failure explanation: log redaction (URL query secrets, key=value
    /// credentials, local identity) followed by the display redaction and length cap that the terminal chat
    /// frame's error text already gets (bare provider keys, bearer tokens).
    /// </summary>
    internal static string SanitizeGatewayErrorText(string error) =>
        NativeToolProjector.SanitizeToolDisplayValue(TokenSanitizer.SanitizeLogMessage(error));

    private static string ResolveErrorText(AgentEventInfo evt)
    {
        if (!string.IsNullOrWhiteSpace(evt.Summary))
            return evt.Summary;

        // Gateway lifecycle failures carry their explanation in data.error.
        var error = StringProperty(evt.Data, "error");
        if (!string.IsNullOrWhiteSpace(error))
            return SanitizeGatewayErrorText(error);

        var message = StringProperty(evt.Data, "message");
        return string.IsNullOrWhiteSpace(message) ? "Agent error" : SanitizeGatewayErrorText(message);
    }
}
