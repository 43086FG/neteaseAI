using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LocalAIAgent.Core;
using LocalAIAgent.Core.Mcp;

namespace LocalAIAgent;

/// <summary>无界面自测：新会话 / 工作区 / 模型（含工具循环与重试）/ MCP / 重启持久化。</summary>
public static class SelfTest
{
    private static readonly StringBuilder Report = new();
    private static int _failures;

    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LocalAIAgentSelfTest_" + Guid.NewGuid().ToString("N")[..8]);
        var logPath = Path.Combine(Path.GetTempPath(), "LocalAIAgent-selftest.log");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("AGENT_DATA_DIR", root);

        Report.AppendLine("本地 AI 工作台 自测 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Report.AppendLine("临时数据目录：" + root);
        Report.AppendLine();

        MockModelServer? mock = null;
        HistoryStore? history = null;
        McpHub? hub = null;
        try
        {
            mock = new MockModelServer();
            mock.Start();
            Check("模拟模型服务已启动", true, $"http://127.0.0.1:{mock.Port}/v1");

            var config = new ConfigStore(AppPaths.ConfigPath);
            history = new HistoryStore(AppPaths.HistoryDbPath);
            hub = new McpHub(Path.Combine(root, "mcp_config.json"));
            var agent = new AgentService(config, history, hub);
            agent.Initialize();

            config.ReplaceModels(new[]
            {
                new ModelEntry
                {
                    Id = "selftest", Label = "Selftest", BaseUrl = $"http://127.0.0.1:{mock.Port}/v1",
                    Model = "selftest-model", ApiKey = "test-key",
                },
            });
            config.SetActiveModel("selftest");
            Check("模型配置已保存并能读回", config.ActiveModel().Model == "selftest-model" &&
                                              config.ActiveModel().HasKey,
                "模型=" + config.ActiveModel().Model + "，Key 已保存");

            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);
            var cid = agent.NewConversation();
            agent.SetWorkspaces(new[]
            {
                new WorkspaceEntry { Path = workspace, Note = "自测工作区：用来写入测试文件" },
            });
            Check("新建会话", !string.IsNullOrEmpty(cid), cid);
            Check("工作区已挂载并带备注", agent.Roots().Count == 1 &&
                                        agent.Workspaces[0].Note.Contains("自测工作区"),
                agent.Workspaces[0].Path + " / " + agent.Workspaces[0].Note);

            var events = new List<AgentEvent>();
            agent.Event += evt =>
            {
                lock (events) events.Add(evt);
            };

            await agent.SendAsync("请把 hello-native 写入 selftest.txt", Array.Empty<Attachment>());
            var targetFile = Path.Combine(workspace, "selftest.txt");
            Check("模型工具调用落地写文件", File.Exists(targetFile) &&
                                          File.ReadAllText(targetFile) == "hello-native",
                File.Exists(targetFile) ? "内容=" + File.ReadAllText(targetFile) : "文件不存在");

            List<AgentEvent> snapshot;
            lock (events) snapshot = events.ToList();
            Check("界面收到工具开始/结果事件",
                snapshot.Any(e => e.Kind == AgentEventKind.ToolStart && e.Name == "write_file") &&
                snapshot.Any(e => e.Kind == AgentEventKind.ToolResult && !e.IsError),
                "ToolStart=" + snapshot.Count(e => e.Kind == AgentEventKind.ToolStart) +
                "，ToolResult=" + snapshot.Count(e => e.Kind == AgentEventKind.ToolResult));
            Check("助手最终回复已渲染",
                snapshot.Any(e => e.Kind == AgentEventKind.AssistantEnd && e.Text.Contains("文件已写入")),
                snapshot.LastOrDefault(e => e.Kind == AgentEventKind.AssistantEnd)?.Text ?? "");

            var dbHistory = history.Load(cid, "history");
            var toolCalls = dbHistory.FirstOrDefault(m =>
                m.Str("role") == "assistant" && m["tool_calls"] is JsonArray { Count: > 0 });
            var toolCallId = (toolCalls?["tool_calls"]?[0] as JsonObject)?.Str("id") ?? "";
            Check("SQLite 保存 tool_calls 与 tool 结果",
                toolCallId.Length > 0 && dbHistory.Any(m =>
                    m.Str("role") == "tool" && m.Str("tool_call_id") == toolCallId),
                "tool_call_id=" + toolCallId + "，历史消息=" + dbHistory.Count);
            var transcript = history.Load(cid, "transcript");
            Check("界面 transcript 已保存（含工具卡片）",
                transcript.Any(m => m.Str("role") == "user") &&
                transcript.Any(m => m.Str("role") == "assistant") &&
                transcript.Any(m => m.Str("role") == "tool" && m.Str("name") == "write_file"),
                "transcript 条数=" + transcript.Count);

            // 15 轮滑动窗口
            var longHistory = new List<JsonObject>();
            for (var i = 1; i <= 20; i++)
            {
                longHistory.Add(new JsonObject { ["role"] = "user", ["content"] = "问题" + i });
                longHistory.Add(new JsonObject { ["role"] = "assistant", ["content"] = "回答" + i });
            }
            var requestMessages = agent.BuildRequestMessages(longHistory);
            var userCount = requestMessages.Count(m => m.Str("role") == "user");
            var firstUser = requestMessages.FirstOrDefault(m => m.Str("role") == "user")?.Str("content");
            Check("请求只携带最近 15 轮", userCount == 15 && firstUser == "问题6",
                $"user 消息={userCount}，首条={firstUser}");

            // 工具配对修复
            var broken = new List<JsonObject>
            {
                new() { ["role"] = "user", ["content"] = "x" },
                new()
                {
                    ["role"] = "assistant",
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["id"] = "call_missing", ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = "read_file", ["arguments"] = "{}" },
                        },
                    },
                },
                new() { ["role"] = "tool", ["tool_call_id"] = "orphan", ["content"] = "孤儿" },
            };
            var (fixedMessages, changed) = ToolPairing.Normalize(broken);
            Check("配对规范化：补占位、丢孤儿",
                changed &&
                fixedMessages.Any(m => m.Str("role") == "tool" && m.Str("tool_call_id") == "call_missing") &&
                !fixedMessages.Any(m => m.Str("tool_call_id") == "orphan"),
                "消息数=" + fixedMessages.Count);

            // 重试
            mock.FailuresRemaining = 2;
            var before = snapshot.Count(e => e.Kind == AgentEventKind.Retry);
            await agent.SendAsync("重试测试：请回复重试成功", Array.Empty<Attachment>());
            lock (events) snapshot = events.ToList();
            var retryEvents = snapshot.Count(e => e.Kind == AgentEventKind.Retry) - before;
            Check("失败请求自动退避重试", retryEvents >= 2 &&
                                          snapshot.Any(e => e.Kind == AgentEventKind.AssistantEnd &&
                                                            e.Text.Contains("重试成功")),
                "重试提示=" + retryEvents + " 次，服务端请求=" + mock.ChatRequests);

            var (testOk, testMessage, testLatency) = await agent.TestModelAsync(config.ActiveModel(), null);
            Check("模型连通测试", testOk, $"{testMessage}（{testLatency} ms）");

            // 图片附件（OpenAI Vision Base64）
            const string pngDataUrl =
                "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAFgwJ/lVf1GwAAAABJRU5ErkJggg==";
            await agent.SendAsync("看看这张图", new[]
            {
                new Attachment
                {
                    Kind = "image", Name = "dot.png", Mime = "image/png", DataUrl = pngDataUrl,
                    Size = pngDataUrl.Length,
                },
            });
            Check("图片附件按 image_url(Base64) 发送", mock.SawImage, "mock 收到 image_url 内容");
            lock (events) snapshot = events.ToList();
            Check("图片消息得到模型回复",
                snapshot.Any(e => e.Kind == AgentEventKind.AssistantEnd && e.Text.Contains("收到图片")),
                snapshot.LastOrDefault(e => e.Kind == AgentEventKind.AssistantEnd)?.Text ?? "");

            // MCP
            var python = FindPython();
            var script = FindServerScript();
            if (python is null || script is null)
            {
                Check("MCP 服务启动", false, "未找到 python 或 mod-debug-bridge-main/server.py");
            }
            else
            {
                var servers = new JsonObject
                {
                    ["mod-debug-bridge"] = new JsonObject
                    {
                        ["command"] = python,
                        ["args"] = new JsonArray { script },
                        ["env"] = new JsonObject { ["PYTHONIOENCODING"] = "utf-8" },
                        ["enabled"] = true,
                    },
                };
                await hub.ApplyConfigAsync(servers);
                var status = hub.Status();
                var ready = status.FirstOrDefault(s => s.Ready);
                Check("MCP 子进程启动并列出工具", ready is not null && ready.ToolCount > 0,
                    ready is null
                        ? string.Join("；", status.Select(s => s.Name + "=" + s.Error))
                        : $"{ready.Name}：{ready.ToolCount} 个工具");

                var specs = agent.ToolSpecs();
                Check("MCP 工具已合并给模型", specs.Count >= 9,
                    "工具总数=" + specs.Count + "，本地 8 个 + MCP " + (specs.Count - 8));

                var exposed = specs
                    .Where(s => (s["function"] as JsonObject)?.Str("name") == "search_api")
                    .Select(s => (s["function"] as JsonObject)?.Str("name"))
                    .FirstOrDefault();
                if (exposed is null)
                {
                    Check("调用 MCP 工具 search_api", false, "未找到 search_api 工具");
                }
                else
                {
                    var (text, isError) = await hub.CallAsync(exposed,
                        new JsonObject { ["pattern"] = "Event" }, CancellationToken.None);
                    Check("调用 MCP 工具 search_api", !isError && text.Length > 20,
                        (isError ? "错误：" : "返回 " + text.Length + " 字符：") + text[..Math.Min(120, text.Length)]);
                }
            }

            await hub.StopAsync();
            Check("MCP 子进程已清理", hub.Status().Count == 0, "已停止全部服务");

            // 重启持久化
            history.Dispose();
            history = null;

            var config2 = new ConfigStore(AppPaths.ConfigPath);
            var history2 = new HistoryStore(AppPaths.HistoryDbPath);
            var hub2 = new McpHub(Path.Combine(root, "mcp_config.json"));
            var agent2 = new AgentService(config2, history2, hub2);
            agent2.Initialize();
            var transcript2 = agent2.Transcript();
            var workspaces2 = agent2.Workspaces;
            Check("重启后历史仍在", transcript2.Count >= 3 && agent2.CurrentConversationId == cid,
                "conversation=" + agent2.CurrentConversationId + "，transcript=" + transcript2.Count);
            Check("重启后工作区与备注仍在",
                workspaces2.Count == 1 && workspaces2[0].Note.Contains("自测工作区"),
                workspaces2.Count > 0 ? workspaces2[0].Path + " / " + workspaces2[0].Note : "无");
            Check("重启后模型配置与 Key 仍在",
                config2.ActiveModel().HasKey && config2.ActiveModel().Model == "selftest-model",
                config2.ActiveModel().Label + " / " + config2.ActiveModel().Model);
            history2.Dispose();
            await hub2.StopAsync();
        }
        catch (Exception ex)
        {
            Check("自测执行", false, ex.ToString());
        }
        finally
        {
            if (mock is not null) await mock.DisposeAsync();
            history?.Dispose();
            try
            {
                if (hub is not null) await hub.StopAsync();
            }
            catch
            {
                // 忽略
            }
        }

        Report.AppendLine();
        Report.AppendLine(_failures == 0 ? "结果：全部通过" : $"结果：{_failures} 项失败");
        try
        {
            File.WriteAllText(logPath, Report.ToString(), new UTF8Encoding(false));
            File.AppendAllText(Path.Combine(AppPaths.LogDir, "selftest.log"), Report.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 忽略
        }
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (!ok) _failures++;
        Report.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : " —— " + detail)}");
    }

    private static string? FindPython()
    {
        var candidates = new List<string>
        {
            @"C:\Users\Administrator\AppData\Local\Programs\Python\Python314\python.exe",
            @"C:\Users\Administrator\AppData\Local\Programs\Python\Python313\python.exe",
            @"C:\Users\Administrator\AppData\Local\Programs\Python\Python312\python.exe",
        };
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programs = Path.Combine(local, "Programs", "Python");
            if (Directory.Exists(programs))
            {
                candidates.AddRange(Directory.GetDirectories(programs, "Python3*")
                    .Select(dir => Path.Combine(dir, "python.exe")));
            }
        }
        catch
        {
            // 忽略
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindServerScript()
    {
        try
        {
            var dir = new DirectoryInfo(AppPaths.BaseDir);
            for (var i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
            {
                foreach (var folder in new[] { "mod-debug-bridge-main", "mod-debug-bridge" })
                {
                    var candidate = Path.Combine(dir.FullName, folder, "server.py");
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch
        {
            // 忽略
        }
        return null;
    }

    /// <summary>极简 HTTP 服务器，模拟 OpenAI 兼容接口（SSE + 非流式）。</summary>
    private sealed class MockModelServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;
        public int FailuresRemaining;
        public int ChatRequests;
        public volatile bool SawImage;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Start()
        {
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    var headerBytes = new List<byte>();
                    var buffer = new byte[4096];
                    var headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0) return;
                        headerBytes.AddRange(buffer.AsSpan(0, read).ToArray());
                        headerEnd = IndexOfHeaderEnd(headerBytes);
                        if (headerBytes.Count > 1_000_000) return;
                    }

                    var headerText = Encoding.ASCII.GetString(headerBytes.ToArray(), 0, headerEnd);
                    var contentLength = 0;
                    foreach (var line in headerText.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                        }
                    }
                    var bodyBytes = headerBytes.Skip(headerEnd + 4).ToList();
                    while (bodyBytes.Count < contentLength)
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0) break;
                        bodyBytes.AddRange(buffer.AsSpan(0, read).ToArray());
                    }
                    var body = Encoding.UTF8.GetString(bodyBytes.Take(contentLength).ToArray());
                    var payload = JsonUtil.TryParseObject(body) ?? new JsonObject();

                    Interlocked.Increment(ref ChatRequests);
                    var streamRequested = payload.Bool("stream");
                    var messages = payload["messages"] as JsonArray ?? new JsonArray();
                    var systemText = "";
                    var lastUser = "";
                    foreach (var node in messages)
                    {
                        if (node is not JsonObject message) continue;
                        var role = message.Str("role");
                        var content = ExtractText(message["content"]);
                        if (role == "system") systemText = content;
                        if (role == "user") lastUser = content;
                    }
                    var isTitle = systemText.Contains("标题生成器");
                    var hasToolResult = messages.Any(n => n is JsonObject o && o.Str("role") == "tool");
                    if (messages.Any(n => n is JsonObject o && o.Str("role") == "user" &&
                                          ContentHasImage(o["content"])))
                    {
                        SawImage = true;
                    }

                    if (isTitle)
                    {
                        await WriteJsonAsync(stream,
                            new JsonObject
                            {
                                ["choices"] = new JsonArray
                                {
                                    new JsonObject { ["message"] = new JsonObject { ["content"] = "测试标题" } },
                                },
                            });
                        return;
                    }
                    if (!streamRequested)
                    {
                        await WriteJsonAsync(stream,
                            new JsonObject
                            {
                                ["choices"] = new JsonArray
                                {
                                    new JsonObject { ["message"] = new JsonObject { ["content"] = "可用" } },
                                },
                            });
                        return;
                    }
                    if (lastUser.Contains("重试测试") &&
                        Interlocked.Decrement(ref FailuresRemaining) >= 0)
                    {
                        await WriteRawAsync(stream, 500, "application/json",
                            "{\"error\":{\"message\":\"mock 500\"}}");
                        return;
                    }

                    var sse = new StringBuilder();
                    if (lastUser.Contains("看看这张图"))
                    {
                        sse.Append("data: ").Append(new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                new JsonObject { ["delta"] = new JsonObject { ["content"] = "收到图片。" } },
                            },
                        }.ToJsonString()).Append("\n\n");
                    }
                    else if (lastUser.Contains("重试测试"))
                    {
                        sse.Append("data: ").Append(new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                new JsonObject { ["delta"] = new JsonObject { ["content"] = "重试成功。" } },
                            },
                        }.ToJsonString()).Append("\n\n");
                    }
                    else if (hasToolResult)
                    {
                        sse.Append("data: ").Append(new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["delta"] = new JsonObject { ["content"] = "文件已写入，请查看 selftest.txt。" },
                                },
                            },
                        }.ToJsonString()).Append("\n\n");
                    }
                    else
                    {
                        sse.Append("data: ").Append(new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["delta"] = new JsonObject
                                    {
                                        ["role"] = "assistant",
                                        ["content"] = "我来写文件。",
                                    },
                                },
                            },
                        }.ToJsonString()).Append("\n\n");

                        var args = new JsonObject
                        {
                            ["filepath"] = "selftest.txt",
                            ["content"] = "hello-native",
                        }.ToJsonString(JsonUtil.CompactOptions);
                        var toolChunk = new JsonObject
                        {
                            ["choices"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["delta"] = new JsonObject
                                    {
                                        ["tool_calls"] = new JsonArray
                                        {
                                            new JsonObject
                                            {
                                                ["index"] = 0,
                                                ["id"] = "call_test_1",
                                                ["type"] = "function",
                                                ["function"] = new JsonObject
                                                {
                                                    ["name"] = "write_file",
                                                    ["arguments"] = args,
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        };
                        sse.Append("data: ").Append(toolChunk.ToJsonString()).Append("\n\n");
                    }
                    sse.Append("data: [DONE]\n\n");
                    await WriteRawAsync(stream, 200, "text/event-stream", sse.ToString());
                }
            }
            catch
            {
                // 模拟服务忽略连接异常
            }
        }

        private static bool ContentHasImage(JsonNode? content)
        {
            if (content is not JsonArray array) return false;
            return array.Any(node => node is JsonObject item && item.Str("type") == "image_url");
        }

        private static string ExtractText(JsonNode? content)
        {
            if (content is null) return "";
            if (content is JsonValue value) return value.ToString();
            if (content is JsonArray array)
            {
                foreach (var node in array)
                {
                    if (node is JsonObject item && item.Str("type") == "text") return item.Str("text");
                }
            }
            return "";
        }

        private static int IndexOfHeaderEnd(List<byte> data)
        {
            for (var i = 0; i + 3 < data.Count; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        private static Task WriteJsonAsync(NetworkStream stream, JsonObject body) =>
            WriteRawAsync(stream, 200, "application/json", body.ToJsonString());

        private static async Task WriteRawAsync(NetworkStream stream, int status, string contentType, string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var header = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\n" +
                         $"Content-Type: {contentType}; charset=utf-8\r\n" +
                         $"Content-Length: {bytes.Length}\r\n" +
                         "Connection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* 忽略 */ }
            if (_loop is not null)
            {
                try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* 忽略 */ }
            }
            _cts.Dispose();
        }
    }
}
