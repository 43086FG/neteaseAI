using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalAIAgent.Core;

public sealed class ApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public bool Retryable { get; }

    public ApiException(string message, HttpStatusCode status, bool retryable) : base(message)
    {
        StatusCode = status;
        Retryable = retryable;
    }
}

public sealed class ChatStreamResult
{
    public string Content { get; init; } = "";
    public List<ToolCallInfo> ToolCalls { get; init; } = new();
}

/// <summary>OpenAI 兼容接口客户端（流式 SSE + 非流式补全）。</summary>
public sealed class OpenAiClient
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly HashSet<int> RetryableStatus = new() { 408, 409, 425, 429 };
    public const int RequestTimeoutSeconds = 600;

    private static string Endpoint(ModelEntry model)
    {
        var baseUrl = string.IsNullOrWhiteSpace(model.BaseUrl) ? "https://api.deepseek.com/v1" : model.BaseUrl.Trim();
        return baseUrl.TrimEnd('/') + "/chat/completions";
    }

    private static HttpRequestMessage CreateRequest(ModelEntry model, string apiKey, JsonObject payload, bool stream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(model));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(stream ? "text/event-stream" : "application/json"));
        request.Content = new StringContent(JsonUtil.SerializeCompact(payload), Encoding.UTF8, "application/json");
        return request;
    }

    public static JsonArray CloneMessages(IEnumerable<JsonObject> messages)
    {
        var array = new JsonArray();
        foreach (var message in messages) array.Add(message.DeepClone());
        return array;
    }

    public async Task<ChatStreamResult> StreamChatAsync(
        ModelEntry model,
        string apiKey,
        IReadOnlyList<JsonObject> messages,
        IReadOnlyList<JsonObject> tools,
        Action<string> onDelta,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = model.Model,
            ["messages"] = CloneMessages(messages),
            ["stream"] = true,
        };
        if (tools.Count > 0)
        {
            var toolArray = new JsonArray();
            foreach (var tool in tools) toolArray.Add(tool.DeepClone());
            payload["tools"] = toolArray;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        using var request = CreateRequest(model, apiKey, payload, true);
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException($"模型请求超时（{RequestTimeoutSeconds} 秒）", 0, true);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException("网络请求失败：" + ex.Message, 0, true);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadBody(response, ct);
                throw ApiError(response.StatusCode, body);
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Contains("json"))
            {
                // 某些兼容服务忽略 stream=true，直接返回完整 JSON
                var text = await response.Content.ReadAsStringAsync(ct);
                return ParseWholeResponse(text);
            }

            var content = new StringBuilder();
            var slots = new SortedDictionary<int, ToolSlot>();
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (true)
                {
                    var line = await reader.ReadLineAsync(timeout.Token);
                    if (line is null) break;
                    if (line.Length == 0 || line.StartsWith(':')) continue;
                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    var data = line[5..].Trim();
                    if (data == "[DONE]") break;
                    var chunk = JsonUtil.TryParseObject(data);
                    if (chunk?["choices"] is not JsonArray choices || choices.Count == 0) continue;
                    if (choices[0] is not JsonObject choice) continue;
                    if (choice["delta"] is not JsonObject delta) continue;

                    var piece = delta.Str("content");
                    if (piece.Length > 0)
                    {
                        content.Append(piece);
                        onDelta(piece);
                    }

                    if (delta["tool_calls"] is JsonArray calls)
                    {
                        foreach (var node in calls)
                        {
                            if (node is not JsonObject call) continue;
                            var index = 0;
                            try { index = call["index"]!.GetValue<int>(); } catch { /* 默认 0 */ }
                            if (!slots.TryGetValue(index, out var slot))
                            {
                                slot = new ToolSlot();
                                slots[index] = slot;
                            }
                            var id = call.Str("id");
                            if (id.Length > 0) slot.Id = id;
                            if (call["function"] is JsonObject function)
                            {
                                var name = function.Str("name");
                                if (name.Length > 0) slot.Name = name;
                                var args = function.Str("arguments");
                                if (args.Length > 0) slot.Arguments.Append(args);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ApiException($"模型请求超时（{RequestTimeoutSeconds} 秒）", 0, true);
            }
            catch (HttpRequestException ex)
            {
                throw new ApiException("读取模型响应失败：" + ex.Message, 0, true);
            }

            var toolCalls = new List<ToolCallInfo>();
            foreach (var (index, slot) in slots)
            {
                if (slot.Name.Length == 0 && slot.Arguments.Length == 0) continue;
                toolCalls.Add(new ToolCallInfo
                {
                    Id = string.IsNullOrEmpty(slot.Id) ? $"call_{index}" : slot.Id,
                    Name = slot.Name,
                    Arguments = slot.Arguments.Length == 0 ? "{}" : slot.Arguments.ToString(),
                });
            }
            return new ChatStreamResult { Content = content.ToString(), ToolCalls = toolCalls };
        }
    }

    private sealed class ToolSlot
    {
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder Arguments = new();
    }

    private static async Task<string> SafeReadBody(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Length > 1200 ? body[..1200] + "…" : body;
        }
        catch
        {
            return "";
        }
    }

    private static ApiException ApiError(HttpStatusCode status, string body)
    {
        var code = (int)status;
        var message = $"HTTP {code} {status}";
        var detail = ExtractErrorMessage(body);
        if (detail.Length > 0) message += "：" + detail;
        var retryable = RetryableStatus.Contains(code) || (code >= 500 && code <= 599);
        return new ApiException(message, status, retryable);
    }

    private static string ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            var node = JsonNode.Parse(body);
            var error = node?["error"];
            if (error is JsonObject obj)
            {
                var msg = obj.Str("message");
                if (msg.Length > 0) return msg;
            }
            if (error is JsonValue value) return value.ToString();
        }
        catch (JsonException)
        {
            // 原样返回截断文本
        }
        return body.Trim();
    }

    private static ChatStreamResult ParseWholeResponse(string text)
    {
        var root = JsonUtil.TryParseObject(text)
                   ?? throw new ApiException("模型返回了无法解析的响应", 0, true);
        if (root["error"] is not null)
            throw new ApiException(ExtractErrorMessage(text), 0, false);
        var message = root["choices"]?[0]?["message"] as JsonObject;
        var content = message.Str("content");
        var toolCalls = new List<ToolCallInfo>();
        if (message?["tool_calls"] is JsonArray calls)
        {
            foreach (var node in calls)
            {
                if (node is not JsonObject call) continue;
                var function = call["function"] as JsonObject;
                toolCalls.Add(new ToolCallInfo
                {
                    Id = call.Str("id"),
                    Name = function?.Str("name") ?? "",
                    Arguments = function?.Str("arguments") ?? "{}",
                });
            }
        }
        return new ChatStreamResult { Content = content, ToolCalls = toolCalls };
    }

    /// <summary>非流式补全，用于标题总结 / 连通测试。</summary>
    public async Task<string> CompleteAsync(
        ModelEntry model, string apiKey, string systemPrompt, string userPrompt,
        int maxTokens, CancellationToken ct)
    {
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
            new JsonObject { ["role"] = "user", ["content"] = userPrompt },
        };
        var payload = new JsonObject
        {
            ["model"] = model.Model,
            ["messages"] = messages,
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.3,
            ["stream"] = false,
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var request = CreateRequest(model, apiKey, payload, false);
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException("模型请求超时（90 秒）", 0, true);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException("网络请求失败：" + ex.Message, 0, true);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw ApiError(response.StatusCode, text);
            var root = JsonUtil.TryParseObject(text)
                       ?? throw new ApiException("模型返回了无法解析的响应", 0, true);
            var message = root["choices"]?[0]?["message"] as JsonObject;
            return message.Str("content");
        }
    }

    public static bool IsRetryable(Exception ex)
    {
        if (ex is ApiException api) return api.Retryable;
        return ex is HttpRequestException or TaskCanceledException or TimeoutException or IOException;
    }
}
