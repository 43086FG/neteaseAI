using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using LocalAIAgent.Core;
using LocalAIAgent.Core.Mcp;

namespace LocalAIAgent.UI;

public partial class SettingsWindow : Window
{
    private sealed class ModelRow
    {
        public string Id = "";
        public bool HadKey;
        public required TextBox LabelBox;
        public required TextBox UrlBox;
        public required TextBox ModelBox;
        public required PasswordBox KeyBox;
        public required Border Container;
    }

    private readonly AgentService _agent;
    private readonly McpHub _mcp;
    private readonly List<ModelRow> _modelRows = new();

    private static readonly Brush Line = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E));
    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x22, 0xA0, 0x6B));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));

    public SettingsWindow(AgentService agent, McpHub mcp)
    {
        InitializeComponent();
        _agent = agent;
        _mcp = mcp;
        LoadModels();
        LoadWeb();
        RenderMcpPanel();
        DataDirText.Text = AppPaths.DataDir;
        McpPathText.Text = "配置文件：" + _mcp.ConfigPath;
    }

    // ---------------- 模型 ----------------
    private void LoadModels()
    {
        ModelPanel.Children.Clear();
        _modelRows.Clear();
        foreach (var model in _agent.Config.Models) AddModelRow(model);
    }

    private void AddModelRow(ModelEntry? model)
    {
        var labelBox = new TextBox
        {
            Style = (Style)FindResource("FieldBox"),
            Text = model?.Label ?? "",
            Width = 210,
            ToolTip = "显示名称",
        };
        var modelBox = new TextBox
        {
            Style = (Style)FindResource("FieldBox"),
            Text = model?.Model ?? "",
            Margin = new Thickness(8, 0, 0, 0),
            ToolTip = "接口里的模型名，如 deepseek-chat",
        };
        var urlBox = new TextBox
        {
            Style = (Style)FindResource("FieldBox"),
            Text = model?.BaseUrl ?? "",
            Margin = new Thickness(0, 7, 0, 0),
            ToolTip = "Base URL，如 https://api.deepseek.com/v1",
        };
        var keyBox = new PasswordBox
        {
            Height = 29,
            Margin = new Thickness(0, 7, 0, 0),
            PasswordChar = '●',
            ToolTip = "API Key（留空则保持已保存的 Key）",
            Padding = new Thickness(7, 5, 7, 5),
            FontSize = 12.5,
        };
        var keyHint = new TextBlock
        {
            Style = (Style)FindResource("MutedText"),
            Text = model is not null && model.HasKey ? "Key 已配置（留空保持不变）" : "API Key（尚未配置）",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 7, 0, 0),
        };
        var remove = new Button
        {
            Content = "删除",
            Style = (Style)FindResource("FlatButton"),
            Margin = new Thickness(10, 7, 0, 0),
        };

        var top = new StackPanel { Orientation = Orientation.Horizontal };
        top.Children.Add(labelBox);
        top.Children.Add(modelBox);
        var keyLine = new StackPanel { Orientation = Orientation.Horizontal };
        keyBox.Width = 260;
        keyLine.Children.Add(keyBox);
        keyLine.Children.Add(keyHint);
        keyLine.Children.Add(remove);

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "名称 / 模型名", FontSize = 10.5, Foreground = Muted, Margin = new Thickness(0, 0, 0, 4),
        });
        stack.Children.Add(top);
        stack.Children.Add(new TextBlock
        {
            Text = "Base URL", FontSize = 10.5, Foreground = Muted, Margin = new Thickness(0, 7, 0, 0),
        });
        stack.Children.Add(urlBox);
        stack.Children.Add(new TextBlock
        {
            Text = "API Key", FontSize = 10.5, Foreground = Muted, Margin = new Thickness(0, 7, 0, 0),
        });
        stack.Children.Add(keyLine);

        var container = new Border
        {
            Background = Brushes.White,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 8, 11, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack,
        };
        var row = new ModelRow
        {
            Id = model?.Id ?? Guid.NewGuid().ToString("N")[..8],
            HadKey = model?.HasKey ?? false,
            LabelBox = labelBox,
            UrlBox = urlBox,
            ModelBox = modelBox,
            KeyBox = keyBox,
            Container = container,
        };
        remove.Click += (_, _) =>
        {
            _modelRows.Remove(row);
            ModelPanel.Children.Remove(container);
        };
        _modelRows.Add(row);
        ModelPanel.Children.Add(container);
    }

    private void AddModel_Click(object sender, RoutedEventArgs e)
    {
        AddModelRow(new ModelEntry
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Label = "新模型",
            BaseUrl = "https://api.deepseek.com/v1",
            Model = "deepseek-chat",
        });
    }

    private async void TestModel_Click(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestResult.Foreground = Muted;
        TestResult.Text = "测试中…";
        try
        {
            var active = _agent.Config.ActiveModel();
            var row = _modelRows.FirstOrDefault(r => r.Id == active.Id);
            var model = new ModelEntry
            {
                Id = active.Id,
                Label = row?.LabelBox.Text.Trim() ?? active.Label,
                BaseUrl = row?.UrlBox.Text.Trim() ?? active.BaseUrl,
                Model = row?.ModelBox.Text.Trim() ?? active.Model,
                ApiKey = row is not null && row.KeyBox.Password.Length > 0
                    ? row.KeyBox.Password
                    : active.ApiKey,
            };
            var (ok, message, latency) = await _agent.TestModelAsync(model,
                row is not null && row.KeyBox.Password.Length > 0 ? row.KeyBox.Password : null);
            TestResult.Foreground = ok ? Green : Red;
            TestResult.Text = ok ? $"可用：{message}（{latency} ms）" : "失败：" + message;
        }
        catch (Exception ex)
        {
            TestResult.Foreground = Red;
            TestResult.Text = "失败：" + ex.Message;
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var models = new List<ModelEntry>();
        foreach (var row in _modelRows)
        {
            var modelName = row.ModelBox.Text.Trim();
            if (modelName.Length == 0) continue;
            var label = row.LabelBox.Text.Trim();
            if (label.Length == 0) label = modelName;
            models.Add(new ModelEntry
            {
                Id = row.Id,
                Label = label,
                BaseUrl = row.UrlBox.Text.Trim(),
                Model = modelName,
                ApiKey = row.KeyBox.Password,
            });
        }
        if (models.Count == 0)
        {
            MessageBox.Show(this, "至少保留一个模型。", "本地 AI 工作台", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _agent.Config.ReplaceModels(models);
        SaveWeb();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    // ---------------- 联网 ----------------
    private void LoadWeb()
    {
        var web = _agent.Config.Web;
        WebEnabled.IsChecked = web.Bool("enabled", true);
        var provider = web.Str("provider", web.Str("search_engine", "bing"));
        foreach (var item in WebProvider.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), provider, StringComparison.OrdinalIgnoreCase))
            {
                WebProvider.SelectedItem = item;
                break;
            }
        }
        if (WebProvider.SelectedIndex < 0) WebProvider.SelectedIndex = 0;
        WebApiKey.Text = web.Str("api_key");
        WebSearxng.Text = web.Str("searxng_url", "http://127.0.0.1:8888");
        WebProxy.Text = web.Str("proxy");
    }

    private void SaveWeb()
    {
        var provider = (WebProvider.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "bing";
        var current = _agent.Config.Web;
        var web = new System.Text.Json.Nodes.JsonObject
        {
            ["enabled"] = WebEnabled.IsChecked == true,
            ["provider"] = provider,
            ["search_engine"] = provider == "duckduckgo" ? "duckduckgo" : "bing",
            ["api_key"] = WebApiKey.Text.Trim(),
            ["searxng_url"] = WebSearxng.Text.Trim(),
            ["proxy"] = WebProxy.Text.Trim(),
            ["search_endpoint"] = current.Str("search_endpoint", "https://html.duckduckgo.com/html/"),
        };
        _agent.Config.SaveWeb(web);
    }

    // ---------------- MCP ----------------
    private void RenderMcpPanel()
    {
        McpPanel.Children.Clear();
        var status = _mcp.Status();
        if (status.Count == 0)
        {
            McpPanel.Children.Add(new TextBlock
            {
                Text = "还没有配置任何 MCP 服务，点下面的「新建 MCP」添加一个。",
                Style = (Style)FindResource("MutedText"),
                Margin = new Thickness(0, 0, 0, 8),
            });
            return;
        }

        foreach (var server in status)
        {
            var dot = new Ellipse
            {
                Width = 8, Height = 8,
                Fill = server.Enabled ? (server.Ready ? Green : Red) : Muted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            var title = new TextBlock
            {
                Text = server.Name +
                       (!server.Enabled
                           ? " · 已禁用"
                           : server.Ready
                               ? $" · {server.ToolCount} 个工具"
                               : " · 未连接"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
            };
            var command = new TextBlock
            {
                Text = string.Join(" ", new[] { server.Command }.Concat(server.Args)) +
                       (server.Error.Length > 0 ? $"（{server.Error}）" : ""),
                FontSize = 10.5,
                Foreground = Muted,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, Cascadia Mono"),
                Margin = new Thickness(0, 3, 0, 0),
            };
            var info = new StackPanel();
            info.Children.Add(title);
            info.Children.Add(command);

            var edit = new Button { Content = "编辑", Style = (Style)FindResource("FlatButton") };
            var toggle = new Button
            {
                Content = server.Enabled ? "禁用" : "启用",
                Style = (Style)FindResource("FlatButton"),
                Margin = new Thickness(6, 0, 0, 0),
            };
            var delete = new Button
            {
                Content = "删除",
                Style = (Style)FindResource("FlatButton"),
                Margin = new Thickness(6, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x38, 0x2C)),
            };

            edit.Click += (_, _) =>
            {
                var editor = new McpEditorWindow(_mcp, server.Name) { Owner = this };
                editor.ShowDialog();
                RenderMcpPanel();
            };
            toggle.Click += async (_, _) =>
            {
                toggle.IsEnabled = false;
                toggle.Content = server.Enabled ? "禁用中…" : "启用中…";
                try
                {
                    await _mcp.ToggleAsync(server.Name, !server.Enabled);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "切换失败：" + ex.Message, "本地 AI 工作台",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                RenderMcpPanel();
            };
            delete.Click += async (_, _) =>
            {
                if (MessageBox.Show(this, $"从配置里删除 MCP 服务「{server.Name}」？", "本地 AI 工作台",
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                try
                {
                    var servers = _mcp.ConfigSnapshot();
                    servers.Remove(server.Name);
                    await _mcp.ApplyConfigAsync(servers);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "删除失败：" + ex.Message, "本地 AI 工作台",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                RenderMcpPanel();
            };

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            actions.Children.Add(edit);
            actions.Children.Add(toggle);
            actions.Children.Add(delete);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(dot);
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);

            McpPanel.Children.Add(new Border
            {
                BorderBrush = Line,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8, 0, 8),
                Child = grid,
            });
        }
    }

    private void NewMcp_Click(object sender, RoutedEventArgs e)
    {
        var editor = new McpEditorWindow(_mcp, null) { Owner = this };
        editor.ShowDialog();
        RenderMcpPanel();
    }
}
