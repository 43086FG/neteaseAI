using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace LocalAIAgent.Core.Mcp;

public sealed class McpTool
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public JsonObject InputSchema { get; init; } = new();
}

public sealed class McpException : Exception
{
    public McpException(string message) : base(message) { }
}

/// <summary>一个 MCP stdio 服务：JSON-RPC 2.0（按行分隔），支持 initialize / tools/list / tools/call。</summary>
public sealed class McpServerConnection : IAsyncDisposable
{
    private readonly object _writeGate = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly SemaphoreSlim _callLock = new(1, 1);
    private readonly SemaphoreSlim _toolLock = new(1, 1);

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private StreamWriter? _stderrLog;
    private Task? _readerTask;
    private Task? _stderrTask;
    private long _nextId;
    private volatile bool _stopping;

    public string Name { get; }
    public JsonObject Config { get; }
    public bool Ready { get; private set; }
    public string? Error { get; private set; }
    public List<McpTool> Tools { get; } = new();

    public McpServerConnection(string name, JsonObject config)
    {
        Name = name;
        Config = config;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var command = Config.Str("command").Trim();
        if (command.Length == 0)
        {
            Error = "未配置 command";
            return;
        }

        var args = new List<string>();
        if (Config["args"] is JsonArray array)
        {
            foreach (var node in array)
            {
                try { args.Add(node!.GetValue<string>()); }
                catch { args.Add(node?.ToJsonString() ?? ""); }
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var cwd = Config.Str("cwd").Trim();
        psi.WorkingDirectory = Directory.Exists(cwd) ? cwd : AppPaths.BaseDir;

        var env = Config["env"] as JsonObject;
        if (env is not null)
        {
            foreach (var pair in env)
            {
                if (pair.Value is null) continue;
                psi.Environment[pair.Key] = pair.Value.ToString();
            }
        }
        if (!psi.Environment.ContainsKey("PYTHONIOENCODING")) psi.Environment["PYTHONIOENCODING"] = "utf-8";

        try
        {
            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!_process.Start()) throw new McpException("进程启动失败");
        }
        catch (Exception ex)
        {
            Error = "启动失败：" + ex.Message;
            return;
        }

        _stdin = _process.StandardInput;
        _stdin.AutoFlush = false;
        _stdout = _process.StandardOutput;
        _stdin.BaseStream.Flush();

        var logPath = Path.Combine(AppPaths.LogDir, "mcp-" + Sanitize(Name) + ".log");
        try
        {
            _stderrLog = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch
        {
            _stderrLog = null;
        }
        _stderrTask = PumpStderrAsync();

        _readerTask = Task.Run(ReaderLoopAsync);
        _process.EnableRaisingEvents = true;
        _process.Exited += (_, _) => FailPending(new McpException($"MCP 服务 {Name} 进程已退出"));

        try
        {
            var init = await SendRequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "LocalAIAgent", ["version"] = "1.0.0" },
            }, 60, ct);
            _ = init;

            await SendNotificationAsync("notifications/initialized", new JsonObject());

            var listed = await SendRequestAsync("tools/list", new JsonObject(), 30, ct);
            Tools.Clear();
            if (listed["tools"] is JsonArray toolArray)
            {
                foreach (var node in toolArray)
                {
                    if (node is not JsonObject tool) continue;
                    var name = tool.Str("name");
                    if (name.Length == 0) continue;
                    Tools.Add(new McpTool
                    {
                        Name = name,
                        Description = tool.Str("description"),
                        InputSchema = tool["inputSchema"] as JsonObject ?? new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject(),
                        },
                    });
                }
            }
            Ready = true;
            Error = null;
            Log.Info("MCP 服务 {0} 已连接：{1} 个工具（pid={2}）", Name, Tools.Count, _process.Id);
        }
        catch (Exception ex)
        {
            Error = "启动失败：" + ex.Message;
            Log.Warn("MCP 服务 {0} 启动失败：{1}", Name, ex.Message);
            await StopProcessAsync();
        }
    }

    private async Task PumpStderrAsync()
    {
        if (_process is null || _stderrLog is null) return;
        try
        {
            while (true)
            {
                var line = await _process.StandardError.ReadLineAsync();
                if (line is null) break;
                await _stderrLog.WriteLineAsync(line);
            }
        }
        catch
        {
            // 进程退出时忽略
        }
    }

    private async Task ReaderLoopAsync()
    {
        try
        {
            while (!_stopping && _stdout is not null)
            {
                var line = await _stdout.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch
                {
                    continue;
                }
                if (message is null) continue;

                long id = 0;
                var hasId = false;
                if (message["id"] is JsonNode idNode)
                {
                    try
                    {
                        id = idNode.GetValue<long>();
                        hasId = true;
                    }
                    catch
                    {
                        hasId = long.TryParse(idNode.ToString(), out id);
                    }
                }
                if (!hasId) continue;
                if (!_pending.TryRemove(id, out var tcs)) continue;
                tcs.TrySetResult(message);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("读取 MCP {0} 输出失败：{1}", Name, ex.Message);
        }
        finally
        {
            FailPending(new McpException($"MCP 服务 {Name} 已断开连接"));
        }
    }

    private void FailPending(Exception ex)
    {
        foreach (var pair in _pending.ToArray())
        {
            if (_pending.TryRemove(pair.Key, out var tcs)) tcs.TrySetException(ex);
        }
    }

    private async Task SendNotificationAsync(string method, JsonObject parameters)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        };
        await WriteLineAsync(message);
    }

    private async Task<JsonObject> SendRequestAsync(string method, JsonObject parameters, int timeoutSeconds,
        CancellationToken ct)
    {
        if (_process is null || _process.HasExited) throw new McpException($"MCP 服务 {Name} 未运行");
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        };
        try
        {
            await WriteLineAsync(message);
            var completed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), ct);
            if (completed["error"] is JsonObject error)
            {
                var text = error.Str("message");
                if (text.Length == 0) text = error.ToJsonString();
                throw new McpException($"{method} 失败：{text}");
            }
            return completed["result"] as JsonObject ?? new JsonObject();
        }
        catch (TimeoutException)
        {
            throw new McpException($"{method} 超时（{timeoutSeconds} 秒）");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteLineAsync(JsonObject message)
    {
        if (_stdin is null) throw new McpException($"MCP 服务 {Name} 输入流不可用");
        var line = message.ToJsonString(JsonUtil.CompactOptions);
        await _callLock.WaitAsync();
        try
        {
            lock (_writeGate)
            {
                _stdin.WriteLine(line);
                _stdin.Flush();
            }
        }
        catch (Exception ex)
        {
            throw new McpException("写入 MCP 服务失败：" + ex.Message);
        }
        finally
        {
            _callLock.Release();
        }
    }

    public async Task<(string Text, bool IsError)> CallToolAsync(string toolName, JsonObject arguments,
        CancellationToken ct)
    {
        if (!Ready || _process is null || _process.HasExited)
            throw new McpException($"MCP 服务 {Name} 不可用：{Error ?? "未连接"}");

        await _toolLock.WaitAsync(ct);
        try
        {
            var result = await SendRequestAsync("tools/call", new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = arguments.DeepClone(),
            }, 300, ct);

            var texts = new List<string>();
            if (result["content"] is JsonArray content)
            {
                foreach (var node in content)
                {
                    if (node is not JsonObject item) continue;
                    if (item.Str("type") == "text")
                    {
                        var text = item.Str("text");
                        if (text.Length > 0) texts.Add(text);
                    }
                }
            }
            var isError = result.Bool("isError");
            if (texts.Count == 0 && result["structuredContent"] is not null)
            {
                texts.Add(result["structuredContent"]!.ToJsonString(JsonUtil.WriteOptions));
            }
            return (texts.Count > 0 ? string.Join("\n", texts) : "（工具无文本输出）", isError);
        }
        finally
        {
            _toolLock.Release();
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        try
        {
            if (_process is not null && !_process.HasExited)
            {
                try
                {
                    _stdin?.Close();
                }
                catch { /* 忽略 */ }
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await _process.WaitForExitAsync(wait.Token);
                }
                catch (OperationCanceledException)
                {
                    try { _process.Kill(entireProcessTree: true); } catch { /* 忽略 */ }
                }
            }
        }
        finally
        {
            FailPending(new McpException($"MCP 服务 {Name} 已停止"));
            await StopProcessAsync();
        }
    }

    private async Task StopProcessAsync()
    {
        try
        {
            if (_process is not null)
            {
                if (!_process.HasExited)
                {
                    try { _process.Kill(entireProcessTree: true); } catch { /* 忽略 */ }
                }
                _process.Dispose();
            }
        }
        catch { /* 忽略 */ }
        _process = null;
        _stdin = null;
        _stdout = null;
        Ready = false;
        try
        {
            _stderrLog?.Dispose();
        }
        catch { /* 忽略 */ }
        _stderrLog = null;
        _ = _readerTask;
        _ = _stderrTask;
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _callLock.Dispose();
        _toolLock.Dispose();
    }

    private static string Sanitize(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"[^A-Za-z0-9_-]", "_");
}
