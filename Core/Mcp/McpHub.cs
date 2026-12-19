using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LocalAIAgent.Core.Mcp;

public sealed class McpServerStatus
{
    public string Name { get; init; } = "";
    public bool Ready { get; init; }
    public bool Enabled { get; init; }
    public string Error { get; init; } = "";
    public int ToolCount { get; init; }
    public string Command { get; init; } = "";
    public List<string> Args { get; init; } = new();
}

/// <summary>读取 mcp_config.json，拉起所有 MCP 子进程并合并工具列表。</summary>
public sealed class McpHub
{
    private readonly object _configGate = new();
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly Dictionary<string, McpServerConnection> _servers = new();
    private readonly Dictionary<string, (McpServerConnection Connection, string Tool)> _registry = new();
    private List<JsonObject> _specs = new();

    public string ConfigPath { get; }
    public event Action? StateChanged;

    public McpHub(string configPath)
    {
        ConfigPath = configPath;
        EnsureConfig();
    }

    private void EnsureConfig()
    {
        if (File.Exists(ConfigPath)) return;
        try
        {
            File.WriteAllText(ConfigPath, JsonUtil.Serialize(new JsonObject
            {
                ["mcpServers"] = new JsonObject(),
            }));
            Log.Info("已生成空的 MCP 配置：{0}", ConfigPath);
        }
        catch (Exception ex)
        {
            Log.Warn("创建 mcp_config.json 失败：{0}", ex.Message);
        }
    }

    public JsonObject LoadServers()
    {
        lock (_configGate)
        {
            try
            {
                if (!File.Exists(ConfigPath)) return new JsonObject();
                var root = JsonUtil.TryParseObject(File.ReadAllText(ConfigPath));
                return root?["mcpServers"] is JsonObject servers
                    ? (JsonObject)servers.DeepClone()
                    : new JsonObject();
            }
            catch (Exception ex)
            {
                Log.Error("读取 mcp_config.json 失败：{0}", ex.Message);
                return new JsonObject();
            }
        }
    }

    public JsonObject ConfigSnapshot() => LoadServers();

    public void SaveServers(JsonObject servers)
    {
        lock (_configGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonUtil.Serialize(new JsonObject
            {
                ["mcpServers"] = servers.DeepClone(),
            }));
        }
    }

    public async Task StartAsync()
    {
        await _reloadLock.WaitAsync();
        try
        {
            await StartAllCoreAsync();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task StartAllCoreAsync()
    {
        var configs = LoadServers();
        foreach (var pair in configs)
        {
            if (pair.Value is not JsonObject config) continue;
            var connection = new McpServerConnection(pair.Key, (JsonObject)config.DeepClone());
            _servers[pair.Key] = connection;
            if (!config.Bool("enabled", true)) continue;
            // 并行启动；每个连接内部有独立超时
        }

        var starts = new List<Task>();
        foreach (var pair in configs)
        {
            if (pair.Value is not JsonObject config) continue;
            if (!config.Bool("enabled", true)) continue;
            if (_servers.TryGetValue(pair.Key, out var connection))
            {
                starts.Add(connection.StartAsync(CancellationToken.None));
            }
        }
        await Task.WhenAll(starts);
        BuildRegistry();

        if (configs.Count == 0) Log.Warn("mcp_config.json 里没有配置任何 MCP 服务");
        StateChanged?.Invoke();
    }

    private async Task StopAllCoreAsync()
    {
        var connections = _servers.Values.ToList();
        _servers.Clear();
        _registry.Clear();
        _specs = new List<JsonObject>();
        foreach (var connection in connections)
        {
            await connection.StopAsync();
            await connection.DisposeAsync();
        }
    }

    public async Task ApplyConfigAsync(JsonObject servers)
    {
        await _reloadLock.WaitAsync();
        try
        {
            await StopAllCoreAsync();
            SaveServers(servers);
            await StartAllCoreAsync();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public async Task ToggleAsync(string name, bool enabled)
    {
        var servers = LoadServers();
        if (servers[name] is not JsonObject entry) throw new ArgumentException("没有找到 MCP 服务：" + name);
        var updated = (JsonObject)entry.DeepClone();
        updated["enabled"] = enabled;
        servers[name] = updated;
        await ApplyConfigAsync(servers);
    }

    public async Task StopAsync()
    {
        await _reloadLock.WaitAsync();
        try
        {
            await StopAllCoreAsync();
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private void BuildRegistry()
    {
        _registry.Clear();
        _specs = new List<JsonObject>();

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var connection in _servers.Values)
        {
            if (!connection.Ready) continue;
            foreach (var tool in connection.Tools)
            {
                counts[tool.Name] = counts.GetValueOrDefault(tool.Name) + 1;
            }
        }

        foreach (var connection in _servers.Values)
        {
            if (!connection.Ready) continue;
            foreach (var tool in connection.Tools)
            {
                var needsPrefix = counts.GetValueOrDefault(tool.Name) > 1 ||
                                  LocalTools.Names.Contains(tool.Name);
                var exposed = needsPrefix
                    ? $"mcp_{Sanitize(connection.Name)}_{Sanitize(tool.Name)}"
                    : Sanitize(tool.Name);
                if (_registry.ContainsKey(exposed)) exposed = $"mcp_{Sanitize(connection.Name)}_{Sanitize(tool.Name)}";
                _registry[exposed] = (connection, tool.Name);
                _specs.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = exposed,
                        ["description"] = $"[{connection.Name}] {(tool.Description.Length > 0 ? tool.Description : tool.Name)}",
                        ["parameters"] = tool.InputSchema.DeepClone(),
                    },
                });
            }
        }
    }

    public List<JsonObject> Specs() => _specs;

    public List<McpServerStatus> Status()
    {
        var result = new List<McpServerStatus>();
        foreach (var pair in _servers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var connection = pair.Value;
            var args = new List<string>();
            if (connection.Config["args"] is JsonArray array)
            {
                foreach (var node in array) args.Add(node?.ToString() ?? "");
            }
            result.Add(new McpServerStatus
            {
                Name = pair.Key,
                Ready = connection.Ready,
                Enabled = connection.Config.Bool("enabled", true),
                Error = connection.Error ?? "",
                ToolCount = connection.Tools.Count,
                Command = connection.Config.Str("command"),
                Args = args,
            });
        }
        return result;
    }

    public async Task<(string Text, bool IsError)> CallAsync(string exposedName, JsonObject arguments,
        CancellationToken ct)
    {
        if (!_registry.TryGetValue(exposedName, out var entry))
            return ("未知工具：" + exposedName, true);
        try
        {
            return await entry.Connection.CallToolAsync(entry.Tool, arguments, ct);
        }
        catch (McpException ex)
        {
            return ($"MCP 工具调用失败（{entry.Connection.Name}）：{ex.Message}", true);
        }
        catch (Exception ex)
        {
            return ($"MCP 工具调用异常（{entry.Connection.Name}）：{ex.Message}", true);
        }
    }

    public static string Sanitize(string name) => Regex.Replace(name ?? "", @"[^A-Za-z0-9_-]", "_");

    /// <summary>校验并清洗界面提交的 mcpServers 配置。</summary>
    public static JsonObject NormalizeServers(JsonObject raw)
    {
        var cleaned = new JsonObject();
        var count = 0;
        foreach (var pair in raw)
        {
            if (++count > 20) break;
            if (pair.Value is not JsonObject config) continue;
            var name = pair.Key.Trim();
            if (name.Length == 0 || name.Length > 60) continue;
            var command = config.Str("command").Trim();
            if (command.Length == 0) continue;

            var entry = new JsonObject { ["command"] = command };
            var args = new JsonArray();
            if (config["args"] is JsonArray argArray)
            {
                foreach (var node in argArray.Take(40)) args.Add(node?.ToString() ?? "");
            }
            else if (config["args"] is JsonValue argValue)
            {
                var text = argValue.ToString();
                if (!string.IsNullOrWhiteSpace(text)) args.Add(text);
            }
            entry["args"] = args;

            if (config.Bool("enabled", true) == false) entry["enabled"] = false;
            if (config["env"] is JsonObject env)
            {
                var cleanEnv = new JsonObject();
                foreach (var item in env.Take(30))
                {
                    cleanEnv[item.Key] = item.Value?.ToString() ?? "";
                }
                entry["env"] = cleanEnv;
            }
            var cwd = config.Str("cwd").Trim();
            if (cwd.Length > 0) entry["cwd"] = cwd;
            cleaned[name] = entry;
        }
        if (cleaned.Count == 0) throw new ArgumentException("至少需要一个填了启动命令的 MCP 服务");
        return cleaned;
    }
}
