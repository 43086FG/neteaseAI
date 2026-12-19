using System.IO;
using System.Text.Json.Nodes;
using LocalAIAgent.Core.Mcp;

namespace LocalAIAgent.Core;

/// <summary>对话编排：流式模型调用、工具循环、重试、标题、持久化。</summary>
public sealed class AgentService
{
    private const int WindowRounds = 15;
    private const int ToolResultLimit = 12000;
    private const int DisplayLimit = 6000;
    private const int MaxRetryAttempts = 5;
    private const double RetryBaseDelay = 1.5;
    private const double RetryMaxDelay = 20.0;

    private readonly ConfigStore _config;
    private readonly HistoryStore _historyStore;
    private readonly McpHub _mcp;
    private readonly WebTools _web;
    private readonly LocalTools _local;
    private readonly OpenAiClient _client = new();
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    private List<JsonObject> _history = new();
    private List<WorkspaceEntry> _workspaces = new();

    public string CurrentConversationId { get; private set; } = "";
    public bool IsBusy { get; private set; }
    public event Action<AgentEvent>? Event;

    public AgentService(ConfigStore config, HistoryStore historyStore, McpHub mcp)
    {
        _config = config;
        _historyStore = historyStore;
        _mcp = mcp;
        _web = new WebTools(config);
        _local = new LocalTools(historyStore);
    }

    public ConfigStore Config => _config;
    public HistoryStore HistoryStore => _historyStore;
    public McpHub Mcp => _mcp;

    private void Emit(AgentEvent evt) => Event?.Invoke(evt);

    public List<ConversationRecord> Conversations() => _historyStore.ListConversations();

    public List<WorkspaceEntry> Workspaces => _workspaces.Select(w => w.Clone()).ToList();

    public List<string> Roots()
    {
        var roots = new List<string>();
        foreach (var item in _workspaces)
        {
            if (!item.Enabled || string.IsNullOrWhiteSpace(item.Path)) continue;
            try
            {
                roots.Add(Path.GetFullPath(Environment.ExpandEnvironmentVariables(item.Path)));
            }
            catch
            {
                // 忽略非法路径
            }
        }
        return roots;
    }

    public void Initialize()
    {
        RepairAllHistories();
        CurrentConversationId = _historyStore.EnsureConversation();
        LoadConversation(CurrentConversationId);
    }

    private void RepairAllHistories()
    {
        foreach (var cid in _historyStore.ConversationIds())
        {
            var raw = _historyStore.Load(cid, "history");
            var (fixedMessages, changed) = ToolPairing.Normalize(raw);
            if (!changed) continue;
            _historyStore.Replace(cid, "history", fixedMessages);
            Log.Info("已修复历史：对话 {0}（补齐/丢弃不成对的 tool 消息）", cid);
        }
    }

    private void LoadConversation(string cid)
    {
        var raw = _historyStore.Load(cid, "history");
        var (fixedMessages, changed) = ToolPairing.Normalize(raw);
        if (changed)
        {
            _historyStore.Replace(cid, "history", fixedMessages);
            Log.Warn("已修复对话 {0} 的历史：补齐/丢弃不成对的 tool 消息", cid);
        }
        _history = fixedMessages;
        _workspaces = _historyStore.GetWorkspaces(cid);
    }

    public async Task SwitchConversationAsync(string cid)
    {
        if (string.IsNullOrWhiteSpace(cid)) return;
        if (IsBusy)
            throw new InvalidOperationException("正在生成回复，请等待本轮结束后再切换对话。");
        CurrentConversationId = cid;
        LoadConversation(cid);
        await Task.CompletedTask;
    }

    public string NewConversation()
    {
        var cid = _historyStore.CreateConversation("新对话", Array.Empty<WorkspaceEntry>());
        CurrentConversationId = cid;
        LoadConversation(cid);
        Emit(new AgentEvent { Kind = AgentEventKind.ConversationsChanged, Cid = cid });
        return cid;
    }

    public async Task DeleteConversationAsync(string cid)
    {
        if (IsBusy) throw new InvalidOperationException("正在生成回复，请等待本轮结束后再删除对话。");
        _historyStore.DeleteConversation(cid);
        if (cid == CurrentConversationId)
        {
            var remaining = _historyStore.ListConversations();
            if (remaining.Count > 0)
            {
                CurrentConversationId = remaining[0].Id;
                LoadConversation(CurrentConversationId);
            }
            else
            {
                CurrentConversationId = _historyStore.CreateConversation();
                LoadConversation(CurrentConversationId);
            }
        }
        Emit(new AgentEvent { Kind = AgentEventKind.ConversationsChanged, Cid = CurrentConversationId });
        await Task.CompletedTask;
    }

    public void RenameConversation(string cid, string title)
    {
        title = (title ?? "").Trim().Replace("\n", " ").Replace("\r", " ");
        if (title.Length == 0) return;
        _historyStore.SetTitle(cid, title[..Math.Min(40, title.Length)]);
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.Title, Cid = cid, Title = title[..Math.Min(40, title.Length)],
        });
    }

    public async Task ClearCurrentAsync()
    {
        if (IsBusy) throw new InvalidOperationException("正在生成回复，请等待本轮结束。");
        _historyStore.ClearMessages(CurrentConversationId);
        LoadConversation(CurrentConversationId);
        Emit(new AgentEvent { Kind = AgentEventKind.ConversationsChanged, Cid = CurrentConversationId });
        await Task.CompletedTask;
    }

    public void SetWorkspaces(IReadOnlyList<WorkspaceEntry> workspaces)
    {
        var cleaned = new List<WorkspaceEntry>();
        foreach (var item in workspaces.Take(20))
        {
            var path = (item.Path ?? "").Trim();
            if (path.Length == 0) continue;
            try
            {
                if (!Path.IsPathRooted(path)) path = Path.Combine(AppPaths.BaseDir, path);
                path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
            }
            catch
            {
                continue;
            }
            cleaned.Add(new WorkspaceEntry
            {
                Path = path,
                Enabled = item.Enabled,
                Note = TruncateNote(item.Note),
            });
        }
        _workspaces = cleaned;
        _historyStore.SetWorkspaces(CurrentConversationId, cleaned);
    }

    public List<JsonObject> Transcript() => _historyStore.Load(CurrentConversationId, "transcript");

    private static string TruncateNote(string? note)
    {
        var text = (note ?? "").Trim().Replace("\n", " ").Replace("\r", " ").Trim();
        return text.Length <= 200 ? text : text[..200];
    }

    // ---------------- System Prompt ----------------
    private static readonly string BaseSystemPrompt = """
你是我的 Minecraft 网易基岩版（ModSDK）模组开发主力 AI 助手，同时具备本地文件读写、联网搜索和游戏内调试能力。

【首要任务】
1. 协助开发 Minecraft 网易基岩版模组：ModSDK / Python 2.7 脚本、行为包（behavior_pack）与资源包（resource_pack）的 JSON、实体/物品/方块定义、UI 与自定义创意实现。
2. 修复与优化已有模组代码：定位报错、给出最小改动、保持 ModSDK 接口兼容（Python 2.7 语法：print 语句、无 f-string、unicode 处理）。
3. 在游戏内验证：通过调试桥执行代码、监听事件、热重载、真机调试。

【工具优先级】
1. 涉及游戏状态、游戏内执行、模组热更、真机调试时，优先使用 mod-debug-bridge 提供的 MCP 工具：
   execute_code、hot_reload、listen_event、get_event_log、get_api_detail、search_api、search_identifier、restart_world、launch_world、full_restart。
2. 查 ModSDK 接口/枚举/标识符时，先用 search_api / get_api_detail / search_identifier，不要凭记忆编造 API。
3. 改完 .py 逻辑后调用 hot_reload；新增或删除文件、修改 JSON（实体/物品/方块/UI）后调用 full_restart。
4. 需要查报错、查官方文档、找用法时，用 web_search / fetch_url 联网搜索，不要凭空猜测。

【工作原则】
1. 动手优先：需要查看状态、修改代码或操作游戏时直接调用工具，不要只给建议。
2. 记忆检索：上下文只保留最近若干轮。用户提到过去的事或信息不足时，调用 `search_chat_history(keyword)` 检索历史。
3. 读写边界：工作区内的文件可读可写；工作区外的目录和文件可以浏览、读取（list_directory / read_file），
   但**任何写操作（write_file 等）一律被拒绝**并提示“请先复制到工作区”。
   需要修改外部文件（或整个目录）时，先用 `copy_into_workspace` 复制进当前对话的工作区，再在工作区内修改。
4. 目录探索：不确定文件位置时先用 `list_directory` 看目录结构（支持绝对路径浏览），再 read_file / write_file。
5. 极简沟通：工具执行成功就简短汇报（如“已执行”），失败就说明原因并尝试修复，不要输出无关内容。

【协作约定】
- 用户让我给对话起名时，调用 `rename_conversation(title)`。
- 修改代码给完整文件内容，不要只给片段省略号。
- 一轮任务尽量一次做完，减少无意义的工具往返。
""";

    public JsonObject SystemMessage()
    {
        var workspaceLines = string.Join("\n", _workspaces
            .Where(w => w.Enabled && !string.IsNullOrWhiteSpace(w.Path))
            .Select(w => $"  - {w.Path}{(w.Note.Length > 0 ? $"（备注：{w.Note}）" : "")}"));
        if (workspaceLines.Length == 0) workspaceLines = "  （当前对话未挂载任何工作区：不能读写文件，需用户先挂载）";

        var servers = _mcp.Status();
        var serverLines = servers.Count == 0
            ? "  （无）"
            : string.Join("\n", servers.Select(s => $"  - {s.Name}" +
                (s.Ready ? $"（{s.ToolCount} 个工具）" : $"（未连接：{(s.Error.Length > 0 ? s.Error : "未知原因")}）")));

        var extra = $"""

【当前环境】
- 当前对话挂载的工作区（读写仅限这些目录，括号里是用户填的备注，说明该目录的用途）：
{workspaceLines}
- 相对路径按第一个工作区的根目录解析；找文件时优先看备注判断该用哪个目录。
- 已配置 MCP 服务：
{serverLines}
- 联网工具：web_search（Bing/DuckDuckGo/Tavily/SearXNG/Bing API，按设置）/ fetch_url。
- 工作区外文件：可以 list_directory / read_file 浏览与读取，但不能写；需要修改时先用 copy_into_workspace 复制进工作区再改。
- 不确定目录结构时用 list_directory 先看，再读写。
""";
        return new JsonObject { ["role"] = "system", ["content"] = BaseSystemPrompt + extra };
    }

    public List<JsonObject> ToolSpecs()
    {
        var tools = new List<JsonObject>();
        tools.AddRange(_mcp.Specs().Select(spec => (JsonObject)spec.DeepClone()));
        if (LocalTools.Specs() is JsonArray local)
        {
            foreach (var node in local)
            {
                if (node is JsonObject obj) tools.Add((JsonObject)obj.DeepClone());
            }
        }
        return tools;
    }

    public List<JsonObject> BuildRequestMessages(IReadOnlyList<JsonObject>? source = null)
    {
        var history = source ?? _history;
        var (normalized, changed) = ToolPairing.Normalize(history);
        if (changed) Log.Warn("请求前发现不成对的消息，已在本次请求中补齐/丢弃");

        var start = 0;
        var rounds = 0;
        for (var i = normalized.Count - 1; i >= 0; i--)
        {
            if (normalized[i].Str("role") != "user") continue;
            rounds++;
            if (rounds == WindowRounds)
            {
                start = i;
                break;
            }
        }
        var window = normalized.Skip(start).ToList();
        var (fixedWindow, _) = ToolPairing.Normalize(window);
        var result = new List<JsonObject> { SystemMessage() };
        result.AddRange(fixedWindow);
        return result;
    }

    // ---------------- 发送 ----------------
    public async Task SendAsync(string text, IReadOnlyList<Attachment> attachments, CancellationToken ct = default)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 && attachments.Count == 0) return;

        await _turnLock.WaitAsync(ct);
        IsBusy = true;
        var cid = CurrentConversationId;
        var history = _history;
        try
        {
            if (IsUntitledTitle(_historyStore.TitleOf(cid)))
            {
                var fallback = EnsureFallbackTitle(cid, text, attachments);
                Emit(new AgentEvent
                {
                    Kind = AgentEventKind.Title, Cid = cid, Title = fallback,
                });
                ScheduleTitleSummary(cid, fallback, text, attachments);
            }

            var roots = Roots();
            if (roots.Count == 0)
            {
                var message = "当前对话还没有挂载工作区：请先在输入框下方点「工作区」挂载至少一个目录，再发消息。";
                RememberTranscript(cid, new JsonObject
                {
                    ["role"] = "assistant", ["text"] = message, ["is_error"] = true,
                });
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Cid = cid, Text = message });
                return;
            }

            var model = _config.ActiveModel();
            var apiKey = ResolveKey(model);
            if (apiKey.Length == 0)
            {
                var message = "未配置 API Key：请在右上角「设置」里为当前模型填入 Key。";
                RememberTranscript(cid, new JsonObject
                {
                    ["role"] = "assistant", ["text"] = message, ["is_error"] = true,
                });
                Emit(new AgentEvent { Kind = AgentEventKind.Error, Cid = cid, Text = message });
                return;
            }

            var userMessage = BuildUserMessage(text, attachments);
            history.Add(userMessage);
            _historyStore.Append(cid, "history", userMessage);

            var transcriptEntry = new JsonObject
            {
                ["role"] = "user",
                ["text"] = text,
                ["source"] = "web",
            };
            var attachmentArray = new JsonArray();
            foreach (var item in attachments) attachmentArray.Add(AttachmentToJson(item));
            transcriptEntry["attachments"] = attachmentArray;
            RememberTranscript(cid, transcriptEntry);
            Emit(new AgentEvent
            {
                Kind = AgentEventKind.UserMessage, Cid = cid, Text = text, Attachments = attachments.ToList(),
            });

            await RunModelLoopAsync(cid, history, model, apiKey, roots, ct);
        }
        catch (OperationCanceledException)
        {
            Emit(new AgentEvent { Kind = AgentEventKind.Error, Cid = cid, Text = "已取消本轮生成。" });
        }
        catch (Exception ex)
        {
            Log.Error("处理对话失败：{0}", ex);
            Emit(new AgentEvent
            {
                Kind = AgentEventKind.Error, Cid = cid, Text = "模型调用失败：" + ex.Message,
            });
        }
        finally
        {
            IsBusy = false;
            _turnLock.Release();
            Emit(new AgentEvent { Kind = AgentEventKind.ConversationsChanged, Cid = cid });
        }
    }

    private async Task RunModelLoopAsync(string cid, List<JsonObject> history, ModelEntry model, string apiKey,
        List<string> roots, CancellationToken ct)
    {
        while (true)
        {
            var result = await StreamWithRetryAsync(cid, history, model, apiKey, ct);

            var assistant = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = result.Content.Length > 0 ? result.Content : null,
            };
            var pending = new List<ToolCallInfo>();
            if (result.ToolCalls.Count > 0)
            {
                var calls = new JsonArray();
                foreach (var call in result.ToolCalls)
                {
                    calls.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments,
                        },
                    });
                    pending.Add(call);
                }
                assistant["tool_calls"] = calls;
            }

            history.Add(assistant);
            _historyStore.Append(cid, "history", assistant);

            if (result.Content.Length > 0)
            {
                RememberTranscript(cid, new JsonObject { ["role"] = "assistant", ["text"] = result.Content });
                Emit(new AgentEvent
                {
                    Kind = AgentEventKind.AssistantEnd, Cid = cid, Text = result.Content,
                });
            }

            if (pending.Count == 0) break;

            try
            {
                foreach (var call in result.ToolCalls.ToList())
                {
                    pending.RemoveAll(item => item.Id == call.Id);
                    await HandleToolCallAsync(cid, history, roots, call, ct);
                }
            }
            finally
            {
                // 任何异常 / 取消都要补齐占位 tool 结果，保证下一轮不会 400
                FillMissingToolResults(cid, history, pending);
            }
        }
    }

    private async Task<ChatStreamResult> StreamWithRetryAsync(string cid, List<JsonObject> history,
        ModelEntry model, string apiKey, CancellationToken ct)
    {
        var tools = ToolSpecs();
        for (var attempt = 1; ; attempt++)
        {
            Emit(new AgentEvent { Kind = AgentEventKind.AssistantStart, Cid = cid });
            try
            {
                return await _client.StreamChatAsync(model, apiKey, BuildRequestMessages(history), tools,
                    delta => Emit(new AgentEvent { Kind = AgentEventKind.AssistantDelta, Cid = cid, Text = delta }),
                    ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxRetryAttempts && OpenAiClient.IsRetryable(ex))
            {
                var delay = Math.Min(RetryBaseDelay * Math.Pow(2, attempt - 1), RetryMaxDelay);
                Log.Warn("模型请求失败（第 {0}/{1} 次，{2:0.0}s 后重试）：{3}", attempt, MaxRetryAttempts, delay,
                    ex.Message);
                Emit(new AgentEvent { Kind = AgentEventKind.AssistantDiscard, Cid = cid });
                Emit(new AgentEvent
                {
                    Kind = AgentEventKind.Retry, Cid = cid, Attempt = attempt, Max = MaxRetryAttempts,
                    Text = $"请求失败（{ex.Message}），{delay:0.0} 秒后自动重试（第 {attempt + 1}/{MaxRetryAttempts} 次）…",
                });
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
    }

    private void FillMissingToolResults(string cid, List<JsonObject> history, List<ToolCallInfo> pending)
    {
        foreach (var call in pending)
        {
            var entry = new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = call.Id,
                ["content"] = ToolPairing.MissingToolResult,
            };
            history.Add(entry);
            _historyStore.Append(cid, "history", entry);
            Log.Warn("工具 {0}（{1}）没有返回结果，已补占位结果", call.Name, call.Id);
        }
    }

    private static bool IsUntitledTitle(string title) =>
        string.IsNullOrWhiteSpace(title) || title == "新对话";

    private string EnsureFallbackTitle(string cid, string text, IReadOnlyList<Attachment> attachments)
    {
        var title = (text ?? "").Trim().Replace("\n", " ");
        if (title.Length == 0 && attachments.Count > 0) title = attachments[0].Name;
        title = title[..Math.Min(24, title.Length)].Trim();
        if (title.Length == 0) title = "新对话";
        _historyStore.SetTitle(cid, title);
        return title;
    }

    private void ScheduleTitleSummary(string cid, string fallback, string text,
        IReadOnlyList<Attachment> attachments)
    {
        var source = (text ?? "").Trim();
        if (source.Length == 0 && attachments.Count > 0) source = attachments[0].Name;
        var model = _config.ActiveModel();
        var apiKey = ResolveKey(model);
        if (source.Length == 0 || apiKey.Length == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var title = await _client.CompleteAsync(
                    model, apiKey,
                    "你是对话标题生成器。根据用户的第一句话生成不超过 12 个汉字的中文标题，不要引号、不要句号、不要解释。",
                    source[..Math.Min(500, source.Length)], 32, CancellationToken.None);
                title = (title ?? "").Trim().Trim('"', '“', '”', '『', '』', '「', '」', '\'', '\n').Replace("\n", " ").Trim();
                if (title.Length > 20) title = title[..20];
                if (title.Length == 0) throw new InvalidOperationException("模型返回空标题");
                if (_historyStore.TitleOf(cid) != fallback)
                {
                    Log.Info("标题已被修改，跳过模型标题「{0}」", title);
                    return;
                }
                _historyStore.SetTitle(cid, title);
                Emit(new AgentEvent { Kind = AgentEventKind.Title, Cid = cid, Title = title });
                Log.Info("对话标题已更新：{0}", title);
            }
            catch (Exception ex)
            {
                Log.Warn("标题生成失败，保留「{0}」：{1}", fallback, ex.Message);
            }
        });
    }

    private static JsonObject BuildUserMessage(string text, IReadOnlyList<Attachment> attachments)
    {
        var textParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(text)) textParts.Add(text);
        var images = new List<Attachment>();
        foreach (var item in attachments)
        {
            if (item.Kind == "image") images.Add(item);
            else textParts.Add($"\n\n### 附件：{item.Name}\n```\n{item.Text}\n```");
        }
        var merged = string.Join("\n", textParts);
        if (images.Count == 0) return new JsonObject { ["role"] = "user", ["content"] = merged };

        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = merged.Length > 0 ? merged : "（见图片）",
            },
        };
        foreach (var image in images)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = image.DataUrl },
            });
        }
        return new JsonObject { ["role"] = "user", ["content"] = content };
    }

    private static JsonObject AttachmentToJson(Attachment item)
    {
        if (item.Kind == "image")
        {
            return new JsonObject
            {
                ["kind"] = "image",
                ["name"] = item.Name,
                ["mime"] = item.Mime,
                ["data_url"] = item.DataUrl,
                ["size"] = item.Size,
            };
        }
        return new JsonObject
        {
            ["kind"] = "text",
            ["name"] = item.Name,
            ["text"] = item.Text,
            ["size"] = item.Size,
        };
    }

    private void RememberTranscript(string cid, JsonObject entry) => _historyStore.Append(cid, "transcript", entry);

    // ---------------- 工具 ----------------
    private async Task HandleToolCallAsync(string cid, List<JsonObject> history, List<string> roots,
        ToolCallInfo call, CancellationToken ct)
    {
        JsonObject arguments;
        try
        {
            arguments = string.IsNullOrWhiteSpace(call.Arguments)
                ? new JsonObject()
                : JsonNode.Parse(call.Arguments) as JsonObject ?? new JsonObject();
        }
        catch
        {
            arguments = new JsonObject();
            var message = "工具参数不是合法 JSON：" + call.Arguments;
            Emit(new AgentEvent
            {
                Kind = AgentEventKind.ToolStart, Cid = cid, Name = call.Name, ToolCallId = call.Id,
                ArgumentsJson = call.Arguments,
            });
            await RecordToolResultAsync(cid, history, call, message, true, null, ct, alreadyStarted: true);
            return;
        }

        Emit(new AgentEvent
        {
            Kind = AgentEventKind.ToolStart, Cid = cid, Name = call.Name, ToolCallId = call.Id,
            ArgumentsJson = JsonUtil.SerializeCompact(arguments),
        });

        string result;
        bool isError;
        try
        {
            (result, isError) = await ExecuteToolAsync(cid, call.Name, arguments, roots, ct);
        }
        catch (OperationCanceledException)
        {
            // 取消时也要写回结果
            await RecordToolResultAsync(cid, history, call, "工具执行被取消。", true, arguments, CancellationToken.None,
                alreadyStarted: true);
            throw;
        }
        catch (Exception ex)
        {
            Log.Error("工具 {0} 执行异常：{1}", call.Name, ex);
            result = "工具执行异常：" + ex.Message;
            isError = true;
        }

        await RecordToolResultAsync(cid, history, call, result, isError, arguments, ct, alreadyStarted: true);
    }

    private async Task RecordToolResultAsync(string cid, List<JsonObject> history, ToolCallInfo call,
        string result, bool isError, JsonObject? arguments, CancellationToken ct, bool alreadyStarted = false)
    {
        var display = result.Length <= DisplayLimit ? result : result[..DisplayLimit] + "\n…（已截断）";
        Emit(new AgentEvent
        {
            Kind = AgentEventKind.ToolResult, Cid = cid, Name = call.Name, ToolCallId = call.Id,
            Content = display, IsError = isError,
        });

        var transcript = new JsonObject
        {
            ["role"] = "tool",
            ["name"] = call.Name,
            ["text"] = display,
            ["is_error"] = isError,
        };
        if (arguments is not null) transcript["args"] = arguments.DeepClone();
        RememberTranscript(cid, transcript);

        var payload = result.Length <= ToolResultLimit
            ? result
            : result[..ToolResultLimit] + "\n…（结果过长已截断）";
        var entry = new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = call.Id,
            ["content"] = payload,
        };
        history.Add(entry);
        _historyStore.Append(cid, "history", entry);
        await Task.CompletedTask;
    }

    private async Task<(string Text, bool IsError)> ExecuteToolAsync(string cid, string name, JsonObject arguments,
        List<string> roots, CancellationToken ct)
    {
        switch (name)
        {
            case "rename_conversation":
            {
                var title = arguments.Str("title").Trim().Replace("\n", " ");
                if (title.Length == 0) return ("标题不能为空。", true);
                title = title[..Math.Min(40, title.Length)];
                _historyStore.SetTitle(cid, title);
                Emit(new AgentEvent { Kind = AgentEventKind.Title, Cid = cid, Title = title });
                return ($"已把当前对话重命名为「{title}」。", false);
            }
            case "read_file":
                return (await Task.Run(() => LocalTools.ReadFile(arguments.Str("filepath"), roots), ct), false);
            case "write_file":
                return (await Task.Run(() => LocalTools.WriteFile(arguments.Str("filepath"),
                    arguments.Str("content"), roots), ct), false);
            case "list_directory":
                return (await Task.Run(() => LocalTools.ListDirectory(arguments.Str("path"), roots), ct), false);
            case "copy_into_workspace":
                return (await Task.Run(() => LocalTools.CopyIntoWorkspace(
                    arguments.Str("source_path"), arguments.Str("target_path"),
                    arguments.Bool("overwrite"), roots), ct), false);
            case "search_chat_history":
            {
                var limit = 10;
                try { limit = arguments["limit"]?.GetValue<int>() ?? 10; } catch { /* 默认 */ }
                return (await Task.Run(() => _local.SearchHistory(arguments.Str("keyword"), limit), ct), false);
            }
            case "web_search":
            {
                var limit = 5;
                try { limit = arguments["limit"]?.GetValue<int>() ?? 5; } catch { /* 默认 */ }
                return (await _web.SearchAsync(arguments.Str("query"), limit, ct), false);
            }
            case "fetch_url":
            {
                var maxChars = 8000;
                try { maxChars = arguments["max_chars"]?.GetValue<int>() ?? 8000; } catch { /* 默认 */ }
                return (await _web.FetchAsync(arguments.Str("url"), maxChars, ct), false);
            }
        }

        if (ToolSpecs().Any(spec => (spec["function"] as JsonObject)?.Str("name") == name))
        {
            return await _mcp.CallAsync(name, arguments, ct);
        }
        return ("未知工具：" + name, true);
    }

    private static string ResolveKey(ModelEntry model)
    {
        if (!string.IsNullOrWhiteSpace(model.ApiKey)) return model.ApiKey.Trim();
        return Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim() ?? "";
    }

    public async Task<(bool Ok, string Message, long LatencyMs)> TestModelAsync(ModelEntry model, string? apiKeyOverride)
    {
        var key = !string.IsNullOrWhiteSpace(apiKeyOverride) ? apiKeyOverride.Trim() : ResolveKey(model);
        if (key.Length == 0) return (false, "没有可用的 API Key", 0);
        var started = DateTime.UtcNow;
        try
        {
            var reply = await _client.CompleteAsync(model, key, "你是连通性测试助手。", "只回复两个字：可用", 16,
                CancellationToken.None);
            var latency = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            return (true, string.IsNullOrWhiteSpace(reply) ? "（模型返回空内容）" : reply.Trim(), latency);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
    }
}
