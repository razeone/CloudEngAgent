using System.Text.Json;
using CloudEngAgent.Api.Sse;
using CloudEngAgent.Domain.Runs;
using FluentAssertions;
using Xunit;

namespace CloudEngAgent.Api.Tests.Sse;

public sealed class AgUiEventMapperTests
{
    private static readonly Guid RunId = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");

    private static RunEvent Event(RunEventType type, object payload) =>
        new(RunId, type, JsonSerializer.Serialize(payload), SequenceNo: 1, OccurredAt: DateTimeOffset.UtcNow);

    [Fact]
    public void RunStarted_uses_the_requested_threadId()
    {
        var frames = AgUiEventMapper.Map(Event(RunEventType.RunStarted, new { }), RunId, "thread-1");

        frames.Should().ContainSingle();
        frames[0].EventType.Should().Be("RUN_STARTED");
        frames[0].DataJson.Should().Be($$"""{"type":"RUN_STARTED","threadId":"thread-1","runId":"{{RunId}}"}""");
    }

    [Fact]
    public void Error_payload_becomes_RUN_ERROR_with_exception_type_as_code()
    {
        var frames = AgUiEventMapper.Map(
            Event(RunEventType.Error, new { message = "boom", type = "System.InvalidOperationException" }),
            RunId,
            threadId: null);

        frames.Should().ContainSingle();
        frames[0].EventType.Should().Be("RUN_ERROR");
        frames[0].DataJson.Should().Be("""{"type":"RUN_ERROR","message":"boom","code":"System.InvalidOperationException"}""");
    }

    [Fact]
    public void ToolResult_becomes_TOOL_CALL_RESULT_with_a_stable_messageId()
    {
        var frames = AgUiEventMapper.Map(
            Event(RunEventType.ToolResult, new { toolCallId = "call-1", isError = false, content = "[]" }),
            RunId,
            threadId: null);

        frames.Should().ContainSingle();
        frames[0].EventType.Should().Be("TOOL_CALL_RESULT");
        frames[0].DataJson.Should().Be("""{"type":"TOOL_CALL_RESULT","messageId":"call-1-result","toolCallId":"call-1","role":"tool","content":"[]","isError":false}""");
    }

    [Fact]
    public void Every_frame_carries_its_event_type_in_the_payload()
    {
        var events = new[]
        {
            Event(RunEventType.RunStarted, new { }),
            Event(RunEventType.AgentHandoff, new { from = "a", to = "b" }),
            Event(RunEventType.TextDelta, new { messageId = "m", role = "assistant", delta = "hi" }),
            Event(RunEventType.ToolCall, new { toolCallId = "c", toolName = "t", arguments = "{}" }),
            Event(RunEventType.ToolResult, new { toolCallId = "c", content = "ok" }),
            Event(RunEventType.Error, new { message = "boom", type = "X" }),
            Event(RunEventType.RunFinished, new { status = "Succeeded" }),
        };

        var frames = events.SelectMany(e => AgUiEventMapper.Map(e, RunId, threadId: null)).ToList();

        frames.Select(f => f.EventType).Should().Equal(
            "RUN_STARTED", "STEP_FINISHED", "STEP_STARTED", "TEXT_MESSAGE_CHUNK",
            "TOOL_CALL_START", "TOOL_CALL_ARGS", "TOOL_CALL_END", "TOOL_CALL_RESULT",
            "RUN_ERROR", "RUN_FINISHED");
        foreach (var (eventType, data) in frames)
        {
            using var doc = JsonDocument.Parse(data);
            doc.RootElement.GetProperty("type").GetString().Should().Be(eventType);
        }
    }
}
