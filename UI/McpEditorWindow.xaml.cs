using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using LocalAIAgent.Core;
using LocalAIAgent.Core.Mcp;

namespace LocalAIAgent.UI;

public partial class McpEditorWindow : Window
{
    private readonly McpHub _hub;
    private readonly string? _editName;

    private const string TemplateJson = """
{
  "mcpServers": {
    "mod-debug-bridge": {
      "command": "C:\\Path\\To\\python.exe",
      "args": ["C:\\Path\\To\\mod-debug-bridge-main\\server.py"],
      "env": { "PYTHONIOENCODING": "utf-8" }
    }
  }
}
""";

    public McpEditorWindow(McpHub hub, string? editName)
    {
        InitializeComponent();
        _hub = hub;
        _editName = editName;
        HeaderText.Text = editName is null ? "新建 MCP" : $"编辑 MCP：{editName}";
        if (editName is not null && hub.ConfigSnapshot()[editName] is JsonObject config)
        {
            Editor.Text = JsonUtil.Serialize(new JsonObject
            {
                ["mcpServers"] = new JsonObject { [editName] = config.DeepClone() },
            });
        }
        else
        {
            Editor.Text = TemplateJson;
        }
        Loaded += (_, _) => Editor.Focus();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        JsonObject parsed;
        try
        {
            parsed = JsonUtil.TryParseObject(Editor.Text)
                     ?? throw new InvalidOperationException("JSON 格式错误");
        }
        catch (JsonException ex)
        {
            NoteText.Text = "JSON 格式错误：" + ex.Message;
            return;
        }
        catch (Exception ex)
        {
            NoteText.Text = "JSON 格式错误：" + ex.Message;
            return;
        }

        var servers = parsed["mcpServers"] as JsonObject
                      ?? (parsed["mcpServers"] is null ? parsed : null);
        if (servers is null)
        {
            NoteText.Text = "mcpServers 必须是对象。";
            return;
        }
        if (servers.Count == 0)
        {
            NoteText.Text = "至少要有一个服务，格式：{\"mcpServers\": {\"名称\": {\"command\": \"...\", \"args\": [...]}}}";
            return;
        }

        JsonObject normalized;
        try
        {
            var next = _hub.ConfigSnapshot();
            if (_editName is not null && servers[_editName] is null) next.Remove(_editName);
            foreach (var pair in servers) next[pair.Key] = pair.Value?.DeepClone();
            normalized = McpHub.NormalizeServers(next);
        }
        catch (Exception ex)
        {
            NoteText.Text = ex.Message;
            return;
        }

        SaveButton.IsEnabled = false;
        NoteText.Text = "正在写入配置并启动子进程…";
        var names = servers.Select(p => p.Key).ToHashSet();
        try
        {
            await _hub.ApplyConfigAsync(normalized);
            if (!IsVisible) return;
            var failed = _hub.Status()
                .Where(s => names.Contains(s.Name) && !s.Ready)
                .Select(s => $"{s.Name}：{(s.Error.Length > 0 ? s.Error : "未连接")}")
                .ToList();
            if (failed.Count > 0)
            {
                NoteText.Text = "配置已保存，但启动未成功：" + string.Join("；", failed) +
                                "。可检查命令/路径后点「编辑」修正。";
                return;
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            NoteText.Text = "保存失败：" + ex.Message;
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
