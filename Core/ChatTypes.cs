namespace LocalAIAgent.Core;

public sealed class Attachment
{
    public string Kind { get; init; } = "text"; // image | text
    public string Name { get; init; } = "";
    public string Mime { get; init; } = "image/png";
    public string DataUrl { get; init; } = "";
    public string Text { get; init; } = "";
    public int Size { get; init; }
}

public sealed class ToolCallInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Arguments { get; init; } = "";
}

public enum AgentEventKind
{
    UserMessage,
    AssistantStart,
    AssistantDelta,
    AssistantEnd,
    AssistantDiscard,
    Retry,
    ToolStart,
    ToolResult,
    Error,
    Title,
    ConversationsChanged,
    McpState,
    Status,
}

public sealed class AgentEvent
{
    public AgentEventKind Kind { get; init; }
    public string Cid { get; init; } = "";
    public string Text { get; init; } = "";
    public string Name { get; init; } = "";
    public string ToolCallId { get; init; } = "";
    public string Content { get; init; } = "";
    public string Title { get; init; } = "";
    public bool IsError { get; init; }
    public int Attempt { get; init; }
    public int Max { get; init; }
    public string ArgumentsJson { get; init; } = "";
    public List<Attachment>? Attachments { get; init; }
}
