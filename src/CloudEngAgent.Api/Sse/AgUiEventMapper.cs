using System.Text.Json;
using CloudEngAgent.Domain.Runs;

namespace CloudEngAgent.Api.Sse;

/// <summary>
/// Maps internal <see cref="RunEvent"/>s to AG-UI protocol events
/// (https://docs.ag-ui.com/concepts/events). Returned tuples are written to
/// the SSE response in order; each tuple becomes one <c>event:</c>/<c>data:</c>
/// frame on the wire.
///
/// AG-UI clients decode an event from the JSON in its <c>data:</c> line, so
/// every payload carries the AG-UI <c>type</c> discriminator (e.g.
/// <c>RUN_STARTED</c>). The same name is used for the SSE <c>event:</c> field.
/// </summary>
internal static class AgUiEventMapper
{
    internal const string RunStarted = "RUN_STARTED";
    internal const string RunFinished = "RUN_FINISHED";
    internal const string RunError = "RUN_ERROR";
    internal const string StepStarted = "STEP_STARTED";
    internal const string StepFinished = "STEP_FINISHED";
    internal const string TextMessageChunk = "TEXT_MESSAGE_CHUNK";
    internal const string ToolCallStart = "TOOL_CALL_START";
    internal const string ToolCallArgs = "TOOL_CALL_ARGS";
    internal const string ToolCallEnd = "TOOL_CALL_END";
    internal const string ToolCallResult = "TOOL_CALL_RESULT";

    public static IReadOnlyList<(string EventType, string DataJson)> Map(RunEvent evt, Guid runId, string? threadId)
    {
        // AG-UI requires a threadId on RUN_STARTED/RUN_FINISHED. When the
        // client did not pass one, treat the run as its own thread.
        var thread = string.IsNullOrEmpty(threadId) ? runId.ToString() : threadId;

        return evt.Type switch
        {
            RunEventType.RunStarted => new[]
            {
                (RunStarted, JsonSerializer.Serialize(new { type = RunStarted, threadId = thread, runId })),
            },
            RunEventType.RunFinished => new[]
            {
                (RunFinished, JsonSerializer.Serialize(new { type = RunFinished, threadId = thread, runId, result = TryParse(evt.PayloadJson) })),
            },
            RunEventType.Error => MapError(evt),
            RunEventType.AgentHandoff => MapHandoff(evt),
            RunEventType.TextDelta => MapText(evt),
            RunEventType.ToolCall => MapToolCall(evt),
            RunEventType.ToolResult => MapToolResult(evt),
            _ => Array.Empty<(string, string)>(),
        };
    }

    private static (string, string)[] MapError(RunEvent evt)
    {
        // Error payloads are { message, type = exception type name }. AG-UI
        // reserves "type" for the event discriminator, so the exception type
        // is sent as the optional "code".
        string? message = null;
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(evt.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                message = GetString(root, "message");
                code = GetString(root, "type");
            }
        }
        catch (JsonException)
        {
            message = evt.PayloadJson;
        }

        return new[]
        {
            (RunError, JsonSerializer.Serialize(new { type = RunError, message = message ?? "Run failed.", code })),
        };
    }

    private static (string, string)[] MapHandoff(RunEvent evt)
    {
        using var doc = JsonDocument.Parse(evt.PayloadJson);
        var from = doc.RootElement.TryGetProperty("from", out var f) ? f.GetString() : null;
        var to = doc.RootElement.TryGetProperty("to", out var t) ? t.GetString() : null;

        var frames = new List<(string, string)>(2);
        if (!string.IsNullOrEmpty(from))
        {
            frames.Add((StepFinished, JsonSerializer.Serialize(new { type = StepFinished, stepName = from })));
        }

        if (!string.IsNullOrEmpty(to))
        {
            frames.Add((StepStarted, JsonSerializer.Serialize(new { type = StepStarted, stepName = to })));
        }

        return frames.ToArray();
    }

    private static (string, string)[] MapText(RunEvent evt)
    {
        using var doc = JsonDocument.Parse(evt.PayloadJson);
        var root = doc.RootElement;
        var payload = new
        {
            type = TextMessageChunk,
            messageId = root.TryGetProperty("messageId", out var m) ? m.GetString() : Guid.NewGuid().ToString("n"),
            role = root.TryGetProperty("role", out var r) ? r.GetString() : "assistant",
            delta = root.TryGetProperty("delta", out var d) ? d.GetString() : string.Empty,
        };
        return new[] { (TextMessageChunk, JsonSerializer.Serialize(payload)) };
    }

    private static (string, string)[] MapToolCall(RunEvent evt)
    {
        using var doc = JsonDocument.Parse(evt.PayloadJson);
        var root = doc.RootElement;
        var toolCallId = root.TryGetProperty("toolCallId", out var id) ? id.GetString() ?? Guid.NewGuid().ToString("n") : Guid.NewGuid().ToString("n");
        var toolCallName = root.TryGetProperty("toolName", out var n) ? n.GetString() : "unknown";
        var arguments = root.TryGetProperty("arguments", out var a) ? a.GetString() ?? "{}" : "{}";

        return new[]
        {
            (ToolCallStart, JsonSerializer.Serialize(new { type = ToolCallStart, toolCallId, toolCallName })),
            (ToolCallArgs, JsonSerializer.Serialize(new { type = ToolCallArgs, toolCallId, delta = arguments })),
            (ToolCallEnd, JsonSerializer.Serialize(new { type = ToolCallEnd, toolCallId })),
        };
    }

    private static (string, string)[] MapToolResult(RunEvent evt)
    {
        using var doc = JsonDocument.Parse(evt.PayloadJson);
        var root = doc.RootElement;
        var toolCallId = GetString(root, "toolCallId") ?? Guid.NewGuid().ToString("n");
        var payload = new
        {
            type = ToolCallResult,
            // AG-UI stores the result as a tool message, which needs its own id.
            // Derive it from the tool call so replays produce the same id.
            messageId = GetString(root, "messageId") ?? toolCallId + "-result",
            toolCallId,
            role = "tool",
            content = GetString(root, "content") ?? string.Empty,
            isError = root.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True,
        };
        return new[] { (ToolCallResult, JsonSerializer.Serialize(payload)) };
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static object? TryParse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
