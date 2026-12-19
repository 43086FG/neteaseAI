using System.Text.Json.Nodes;

namespace LocalAIAgent.Core;

/// <summary>保证 assistant.tool_calls 与 tool 消息一一对应，避免 OpenAI 兼容接口 400。</summary>
public static class ToolPairing
{
    public const string MissingToolResult = "（该工具执行被中断，没有返回结果；如仍需要请重新调用。）";

    public static (List<JsonObject> Messages, bool Changed) Normalize(IReadOnlyList<JsonObject> messages)
    {
        var result = new List<JsonObject>(messages.Count);
        var pending = new List<string>();
        var changed = false;

        void FlushMissing()
        {
            foreach (var callId in pending)
            {
                result.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = callId,
                    ["content"] = MissingToolResult,
                });
                changed = true;
            }
            pending.Clear();
        }

        foreach (var message in messages)
        {
            var role = message.Str("role");
            if (role == "tool")
            {
                var callId = message.Str("tool_call_id");
                if (callId.Length > 0 && pending.Remove(callId))
                {
                    result.Add((JsonObject)message.DeepClone());
                }
                else
                {
                    changed = true; // 孤儿 tool 消息，丢弃
                }
                continue;
            }

            FlushMissing();

            if (role == "assistant" && message["tool_calls"] is JsonArray rawCalls && rawCalls.Count > 0)
            {
                var calls = new JsonArray();
                foreach (var node in rawCalls)
                {
                    if (node is not JsonObject call) { changed = true; continue; }
                    var id = call.Str("id");
                    if (id.Length == 0 || call["function"] is not JsonObject) { changed = true; continue; }
                    calls.Add(call.DeepClone());
                }
                if (calls.Count != rawCalls.Count) changed = true;

                var fixedMessage = (JsonObject)message.DeepClone();
                if (calls.Count > 0)
                {
                    fixedMessage["tool_calls"] = calls;
                    result.Add(fixedMessage);
                    pending.Clear();
                    foreach (var node in calls) pending.Add(((JsonObject)node!).Str("id"));
                }
                else
                {
                    fixedMessage.Remove("tool_calls");
                    result.Add(fixedMessage);
                }
            }
            else
            {
                result.Add((JsonObject)message.DeepClone());
            }
        }

        FlushMissing();
        return (result, changed);
    }
}
