using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalAIAgent.Core;

public static class JsonUtil
{
    public static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(JsonNode? node) => node?.ToJsonString(WriteOptions) ?? "{}";
    public static string SerializeCompact(JsonNode? node) => node?.ToJsonString(CompactOptions) ?? "{}";

    public static JsonObject? TryParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Str(this JsonObject? obj, string name, string fallback = "")
    {
        if (obj is null) return fallback;
        var node = obj[name];
        if (node is null) return fallback;
        try
        {
            return node.GetValue<string>();
        }
        catch
        {
            return node.ToJsonString();
        }
    }

    public static bool Bool(this JsonObject? obj, string name, bool fallback = false)
    {
        if (obj is null) return fallback;
        var node = obj[name];
        if (node is null) return fallback;
        try
        {
            return node.GetValue<bool>();
        }
        catch
        {
            return fallback;
        }
    }

    public static JsonArray StrArray(this JsonObject? obj, string name)
    {
        if (obj?[name] is JsonArray array) return array;
        return new JsonArray();
    }
}
