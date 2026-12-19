using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalAIAgent.Core;
using LocalAIAgent.Core.Mcp;
using LocalAIAgent.UI;
using Microsoft.Win32;

namespace LocalAIAgent;

public sealed class ConversationItem : INotifyPropertyChanged
{
    public string Id { get; init; } = "";

    private string _title = "";
    public string Title
    {
        get => _title;
        set
        {
            if (_title == value) return;
            _title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    private static AgentService Agent => App.Agent;
    private static McpHub Mcp => App.Mcp;

    private readonly ObservableCollection<ConversationItem> _conversations = new();
    private readonly List<Attachment> _attachments = new();
    private readonly Dictionary<string, ToolCardRefs> _toolCards = new();
    private readonly DispatcherTimer _renderTimer;

    private MarkdownView? _streamView;
    private FrameworkElement? _streamCard;
    private string _streamingText = "";
    private bool _streaming;
    private Border? _retryNotice;
    private TextBlock? _retryText;
    private bool _suppressSelection;
    private bool _suppressModelChange;

    private sealed class ToolCardRefs
    {
        public TextBlock State = null!;
        public TextBlock Result = null!;
        public TextBlock Glyph = null!;
        public Expander Expander = null!;
    }

    public MainWindow()
    {
        InitializeComponent();
        ConversationList.ItemsSource = _conversations;
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(80),
        };
        _renderTimer.Tick += (_, _) => FlushStreamView();
        DataObject.AddPastingHandler(InputBox, OnPaste);

        Loaded += (_, _) =>
        {
            Agent.Event += OnAgentEvent;
            Mcp.StateChanged += OnMcpStateChanged;
            RefreshModelCombo();
            RefreshConversations();
            RenderTranscript();
            UpdateStatus();
            InputBox.Focus();
        };
        Closed += (_, _) =>
        {
            Agent.Event -= OnAgentEvent;
            Mcp.StateChanged -= OnMcpStateChanged;
        };
    }

    // ---------------- 事件分发 ----------------
    private void OnAgentEvent(AgentEvent evt)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnAgentEvent(evt)));
            return;
        }
        HandleAgentEvent(evt);
    }

    private void OnMcpStateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnMcpStateChanged));
            return;
        }
        UpdateMcpStatus();
    }

    private void HandleAgentEvent(AgentEvent evt)
    {
        if (evt.Kind == AgentEventKind.Title || evt.Kind == AgentEventKind.ConversationsChanged)
        {
            RefreshConversations();
            if (evt.Kind == AgentEventKind.Title && evt.Cid == Agent.CurrentConversationId)
            {
                Title = string.IsNullOrWhiteSpace(evt.Title) ? "本地 AI 工作台" : evt.Title + " - 本地 AI 工作台";
            }
            return;
        }
        if (!string.IsNullOrEmpty(evt.Cid) && evt.Cid != Agent.CurrentConversationId) return;

        switch (evt.Kind)
        {
            case AgentEventKind.UserMessage:
                GreetingPanel.Visibility = Visibility.Collapsed;
                AddUserCard(evt.Text, evt.Attachments ?? new List<Attachment>());
                ScrollToEnd();
                break;
            case AgentEventKind.AssistantStart:
                RemoveRetryNotice();
                FinalizeStreamCard();
                (_streamCard, _streamView) = AddAssistantCard("");
                _streamingText = "";
                _streaming = true;
                _renderTimer.Start();
                ScrollToEnd();
                break;
            case AgentEventKind.AssistantDelta:
                if (!_streaming) break;
                _streamingText += evt.Text;
                break;
            case AgentEventKind.AssistantDiscard:
                _renderTimer.Stop();
                if (_streamCard is not null)
                {
                    ThreadPanel.Children.Remove(_streamCard);
                }
                _streamCard = null;
                _streamView = null;
                _streamingText = "";
                _streaming = false;
                break;
            case AgentEventKind.AssistantEnd:
                _renderTimer.Stop();
                _streaming = false;
                if (_streamView is null)
                {
                    if (!string.IsNullOrWhiteSpace(evt.Text)) AddAssistantCard(evt.Text);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(evt.Text))
                    {
                        if (_streamCard is not null) ThreadPanel.Children.Remove(_streamCard);
                    }
                    else
                    {
                        _streamView.SetMarkdown(evt.Text);
                    }
                    _streamView = null;
                    _streamCard = null;
                }
                RemoveRetryNotice();
                ScrollToEnd();
                break;
            case AgentEventKind.Retry:
                ShowRetryNotice(evt.Text);
                break;
            case AgentEventKind.ToolStart:
                AddToolCard(evt.ToolCallId, evt.Name, evt.ArgumentsJson);
                ScrollToEnd();
                break;
            case AgentEventKind.ToolResult:
                UpdateToolCard(evt.ToolCallId, evt.Content, evt.IsError);
                ScrollToEnd();
                break;
            case AgentEventKind.Error:
                _renderTimer.Stop();
                _streaming = false;
                if (_streamCard is not null)
                {
                    ThreadPanel.Children.Remove(_streamCard);
                    _streamCard = null;
                    _streamView = null;
                }
                RemoveRetryNotice();
                AddErrorCard(evt.Text);
                ScrollToEnd();
                break;
        }
    }

    private void FlushStreamView()
    {
        if (!_streaming || _streamView is null) return;
        _streamView.SetMarkdown(_streamingText + "\n\n▍");
    }

    private void FinalizeStreamCard()
    {
        if (_streamView is null) return;
        _renderTimer.Stop();
        _streamView.SetMarkdown(_streamingText);
        _streamView = null;
        _streamCard = null;
        _streamingText = "";
        _streaming = false;
    }

    // ---------------- 会话列表 ----------------
    private void RefreshConversations()
    {
        var records = Agent.Conversations();
        _suppressSelection = true;
        _conversations.Clear();
        foreach (var record in records)
        {
            _conversations.Add(new ConversationItem { Id = record.Id, Title = record.Title });
        }
        _suppressSelection = false;

        var current = _conversations.FirstOrDefault(item => item.Id == Agent.CurrentConversationId);
        if (current is not null && ConversationList.SelectedItem != current)
        {
            _suppressSelection = true;
            ConversationList.SelectedItem = current;
            _suppressSelection = false;
        }
        var title = Agent.HistoryStore.TitleOf(Agent.CurrentConversationId);
        Title = string.IsNullOrWhiteSpace(title) || title == "新对话"
            ? "本地 AI 工作台"
            : title + " - 本地 AI 工作台";
    }

    private async void ConversationList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (ConversationList.SelectedItem is not ConversationItem item) return;
        if (item.Id == Agent.CurrentConversationId) return;
        if (Agent.IsBusy)
        {
            _suppressSelection = true;
            ConversationList.SelectedItem = _conversations.FirstOrDefault(c => c.Id == Agent.CurrentConversationId);
            _suppressSelection = false;
            MessageBox.Show(this, "正在生成回复，请等待本轮结束后再切换对话。", "本地 AI 工作台",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await Agent.SwitchConversationAsync(item.Id);
        RenderTranscript();
        UpdateStatus();
    }

    private void NewConversation_Click(object sender, RoutedEventArgs e)
    {
        if (Agent.IsBusy)
        {
            MessageBox.Show(this, "正在生成回复，请稍后再新建对话。", "本地 AI 工作台");
            return;
        }
        Agent.NewConversation();
        RefreshConversations();
        RenderTranscript();
        UpdateStatus();
        InputBox.Focus();
    }

    private void ConversationList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(ConversationList, (DependencyObject)e.OriginalSource)
                   as ListBoxItem;
        if (item is not null) item.IsSelected = true;
    }

    private void RenameConversation_Click(object sender, RoutedEventArgs e)
    {
        if (ConversationList.SelectedItem is not ConversationItem item) return;
        var dialog = new RenameWindow(item.Title) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        Agent.RenameConversation(item.Id, dialog.ResultTitle);
        RefreshConversations();
    }

    private async void DeleteConversation_Click(object sender, RoutedEventArgs e)
    {
        if (ConversationList.SelectedItem is not ConversationItem item) return;
        await DeleteConversationAsync(item);
    }

    private async void DeleteConversationInline_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ConversationItem item)
        {
            e.Handled = true;
            await DeleteConversationAsync(item);
        }
    }

    private async Task DeleteConversationAsync(ConversationItem item)
    {
        if (Agent.IsBusy)
        {
            MessageBox.Show(this, "正在生成回复，请稍后再删除对话。", "本地 AI 工作台");
            return;
        }
        if (MessageBox.Show(this, $"确定删除对话「{item.Title}」？删除后无法恢复。", "本地 AI 工作台",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await Agent.DeleteConversationAsync(item.Id);
        RefreshConversations();
        RenderTranscript();
        UpdateStatus();
    }

    // ---------------- 渲染 ----------------
    private void RenderTranscript()
    {
        ThreadPanel.Children.Clear();
        _toolCards.Clear();
        _streamView = null;
        _streamCard = null;
        _retryNotice = null;
        _retryText = null;

        var entries = Agent.Transcript();
        foreach (var entry in entries)
        {
            var role = entry.Str("role");
            var text = entry.Str("text");
            if (role == "user")
            {
                AddUserCard(text, ParseAttachments(entry["attachments"] as JsonArray));
            }
            else if (role == "assistant")
            {
                if (entry.Bool("is_error")) AddErrorCard(text);
                else if (!string.IsNullOrWhiteSpace(text)) AddAssistantCard(text);
            }
            else if (role == "tool")
            {
                var args = entry["args"] is JsonObject argsObject
                    ? JsonUtil.Serialize(argsObject)
                    : entry.Str("args");
                var callId = "history_" + Guid.NewGuid().ToString("N");
                AddToolCard(callId, entry.Str("name"), args, completed: true);
                if (_toolCards.TryGetValue(callId, out var refs))
                {
                    UpdateToolCard(callId, text, entry.Bool("is_error"));
                }
            }
        }

        GreetingPanel.Visibility = ThreadPanel.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatus();
        ScrollToEnd();
    }

    private static List<Attachment> ParseAttachments(JsonArray? array)
    {
        var result = new List<Attachment>();
        if (array is null) return result;
        foreach (var node in array)
        {
            if (node is not JsonObject item) continue;
            result.Add(new Attachment
            {
                Kind = item.Str("kind", "text"),
                Name = item.Str("name"),
                Mime = item.Str("mime", "image/png"),
                DataUrl = item.Str("data_url"),
                Text = item.Str("text"),
                Size = item["size"] is JsonNode sizeNode && int.TryParse(sizeNode.ToString(), out var size) ? size : 0,
            });
        }
        return result;
    }

    private void AddUserCard(string text, IReadOnlyList<Attachment> attachments)
    {
        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0) return;
        var outer = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 640,
            Margin = new Thickness(40, 0, 0, 18),
        };

        var media = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var item in attachments)
        {
            if (item.Kind == "image" && item.DataUrl.Length > 0)
            {
                var image = DataUrlToImage(item.DataUrl);
                if (image is not null)
                {
                    media.Children.Add(new Border
                    {
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Margin = new Thickness(0, 0, 6, 4),
                        ClipToBounds = true,
                        Child = new Image
                        {
                            Source = image, MaxWidth = 240, MaxHeight = 200, Stretch = Stretch.Uniform,
                        },
                    });
                }
            }
            else
            {
                media.Children.Add(new Border
                {
                    Background = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = new TextBlock
                    {
                        Text = "📄 " + item.Name,
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x3C, 0x44, 0x52)),
                    },
                });
            }
        }
        if (media.Children.Count > 0) outer.Children.Add(media);

        if (!string.IsNullOrWhiteSpace(text))
        {
            outer.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF3, 0xF5)),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 9, 14, 9),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14.5,
                    LineHeight = 23,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
                },
            });
        }
        ThreadPanel.Children.Add(outer);
    }

    private (FrameworkElement Card, MarkdownView View) AddAssistantCard(string text)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatar = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#FF4D6BFE"),
                (Color)ColorConverter.ConvertFromString("#FF7A5CFF"), 45),
            Child = new TextBlock
            {
                Text = "AI", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        grid.Children.Add(avatar);

        var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        body.Children.Add(new TextBlock
        {
            Text = "助手", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
            Margin = new Thickness(0, 0, 0, 4),
        });
        var view = new MarkdownView();
        view.SetMarkdown(text);
        body.Children.Add(view);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);

        ThreadPanel.Children.Add(grid);
        return (grid, view);
    }

    private void AddToolCard(string callId, string name, string argsJson, bool completed = false)
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var glyph = new TextBlock
        {
            Text = completed ? "•" : "◌",
            FontSize = 12,
            Margin = new Thickness(0, 1, 7, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0x8B, 0x24)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(glyph);

        var title = new TextBlock
        {
            Text = name,
            FontFamily = new FontFamily("Consolas, Cascadia Mono"),
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3B, 0x5B, 0xDB)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        header.Children.Add(title);

        var state = new TextBlock
        {
            Text = completed ? "完成" : "执行中…",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        Grid.SetColumn(state, 2);
        header.Children.Add(state);

        var body = new StackPanel { Margin = new Thickness(2, 6, 2, 2) };
        body.Children.Add(new TextBlock
        {
            Text = "参数", FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
            Margin = new Thickness(0, 4, 0, 4),
        });
        body.Children.Add(CodeBox(PrettyJson(argsJson), 180));

        body.Children.Add(new TextBlock
        {
            Text = "结果", FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
            Margin = new Thickness(0, 8, 0, 4),
        });
        var result = new TextBlock
        {
            FontFamily = new FontFamily("Consolas, Cascadia Mono"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29)),
            Text = completed ? "" : "（等待返回…）",
        };
        body.Children.Add(new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Child = new ScrollViewer
            {
                MaxHeight = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = result,
            },
        });

        var expander = new Expander
        {
            Header = header,
            Content = body,
            IsExpanded = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
        };
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFB, 0xFB, 0xFD)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 6, 10, 8),
            Margin = new Thickness(38, 0, 0, 12),
            Child = expander,
        };
        ThreadPanel.Children.Add(border);
        _toolCards[callId] = new ToolCardRefs
        {
            State = state, Result = result, Glyph = glyph, Expander = expander,
        };
    }

    private void UpdateToolCard(string callId, string content, bool isError)
    {
        if (!_toolCards.TryGetValue(callId, out var refs)) return;
        refs.State.Text = isError ? "失败" : "完成";
        refs.State.Foreground = new SolidColorBrush(isError
            ? Color.FromRgb(0xE5, 0x48, 0x4D)
            : Color.FromRgb(0x22, 0xA0, 0x6B));
        refs.Glyph.Text = isError ? "✗" : "✓";
        refs.Glyph.Foreground = new SolidColorBrush(isError
            ? Color.FromRgb(0xE5, 0x48, 0x4D)
            : Color.FromRgb(0x22, 0xA0, 0x6B));
        refs.Result.Text = string.IsNullOrEmpty(content) ? "（无输出）" : content;
        if (isError) refs.Expander.IsExpanded = true;
    }

    private static Border CodeBox(string text, double maxHeight) => new()
    {
        Background = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(9, 7, 9, 7),
        Child = new ScrollViewer
        {
            MaxHeight = maxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(text) ? "{}" : text,
                FontFamily = new FontFamily("Consolas, Cascadia Mono"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(0x4A, 0x53, 0x61)),
            },
        },
    };

    private static string PrettyJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        try
        {
            var node = JsonNode.Parse(raw);
            return node is null ? raw : node.ToJsonString(JsonUtil.WriteOptions);
        }
        catch
        {
            return raw;
        }
    }

    private void AddErrorCard(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        ThreadPanel.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF5, 0xF4)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xF0, 0xC2, 0xBD)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(38, 0, 0, 14),
            Child = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x38, 0x2C)),
            },
        });
    }

    private void ShowRetryNotice(string text)
    {
        if (_retryNotice is null)
        {
            _retryText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x5B, 0x12)),
            };
            _retryNotice = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF9, 0xEC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xF3, 0xDF, 0xAE)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(38, 0, 0, 10),
                Child = _retryText,
            };
            ThreadPanel.Children.Add(_retryNotice);
        }
        if (_retryText is not null) _retryText.Text = text;
    }

    private void RemoveRetryNotice()
    {
        if (_retryNotice is null) return;
        ThreadPanel.Children.Remove(_retryNotice);
        _retryNotice = null;
        _retryText = null;
    }

    private void ScrollToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() => ChatScroll.ScrollToEnd()), DispatcherPriority.Background);
    }

    // ---------------- 顶部状态 ----------------
    private void RefreshModelCombo()
    {
        _suppressModelChange = true;
        ModelCombo.ItemsSource = null;
        ModelCombo.DisplayMemberPath = "Label";
        ModelCombo.SelectedValuePath = "Id";
        var models = Agent.Config.Models;
        ModelCombo.ItemsSource = models;
        ModelCombo.SelectedValue = Agent.Config.ActiveModelId;
        if (ModelCombo.SelectedIndex < 0 && models.Count > 0) ModelCombo.SelectedIndex = 0;
        _suppressModelChange = false;
        UpdateKeyState();
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModelChange) return;
        if (ModelCombo.SelectedItem is not ModelEntry model) return;
        if (model.Id == Agent.Config.ActiveModelId) return;
        Agent.Config.SetActiveModel(model.Id);
        UpdateKeyState();
    }

    private void UpdateKeyState()
    {
        var model = Agent.Config.ActiveModel();
        var hasKey = model.HasKey || !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
        KeyDot.Fill = new SolidColorBrush(hasKey
            ? Color.FromRgb(0x22, 0xA0, 0x6B)
            : Color.FromRgb(0xE5, 0x48, 0x4D));
        KeyText.Text = hasKey ? "Key 已配置" : "Key 未配置";
        KeyText.Foreground = new SolidColorBrush(hasKey
            ? Color.FromRgb(0x1F, 0x7A, 0x44)
            : Color.FromRgb(0xB4, 0x38, 0x2C));
    }

    private void UpdateStatus()
    {
        var roots = Agent.Roots();
        var mounted = roots.Count;
        WsText.Text = mounted > 0 ? $"工作区：{mounted} 个目录" : "工作区（未挂载）";
        ComposerWsText.Text = mounted > 0 ? $"工作区 {mounted}" : "工作区";
        WorkspaceBanner.Visibility = mounted == 0 ? Visibility.Visible : Visibility.Collapsed;
        GreetingWorkspaceButton.Content = mounted > 0 ? "管理工作区" : "挂载工作区";

        UpdateKeyState();
        UpdateMcpStatus();

        if (mounted == 0)
            GreetingHint.Text = "当前对话还没有挂载工作区，先挂载至少一个目录才能开始对话。";
        else if (!Agent.Config.ActiveModel().HasKey)
            GreetingHint.Text = "工作区已就绪。接着在设置里为当前模型填入 API Key，就可以开始对话。";
        else
            GreetingHint.Text = "工作区与模型已就绪。可以直接提问，或继续新建 MCP 服务扩展工具。";

        UpdateSendEnabled();
        InputHint.Visibility = string.IsNullOrEmpty(InputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMcpStatus()
    {
        var status = Mcp.Status().Where(s => s.Enabled).ToList();
        if (status.Count == 0)
        {
            McpDot.Fill = new SolidColorBrush(Color.FromRgb(0xC4, 0xC9, 0xD4));
            McpBrief.Text = "MCP 未配置";
            return;
        }
        var ready = status.Count(s => s.Ready);
        var tools = status.Where(s => s.Ready).Sum(s => s.ToolCount);
        if (ready > 0)
        {
            McpDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xA0, 0x6B));
            McpBrief.Text = $"MCP {ready} 服务 · {tools} 工具";
        }
        else
        {
            McpDot.Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
            McpBrief.Text = "MCP 连接失败";
        }
    }

    private void UpdateSendEnabled()
    {
        // 有文本/附件就点亮发送按钮；未挂载工作区时点击只提示，不会真正发送
        var canSend = !Agent.IsBusy &&
                      (!string.IsNullOrWhiteSpace(InputBox.Text) || _attachments.Count > 0);
        SendButton.IsEnabled = canSend;
    }

    private void SetBusy(bool busy)
    {
        SendButton.IsEnabled = !busy &&
                               (!string.IsNullOrWhiteSpace(InputBox.Text) || _attachments.Count > 0);
    }

    // ---------------- 输入 / 附件 ----------------
    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        InputHint.Visibility = string.IsNullOrEmpty(InputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateSendEnabled();
    }

    private async void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        await SendCurrentAsync();
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e) { }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendCurrentAsync();

    private async Task SendCurrentAsync()
    {
        if (Agent.IsBusy) return;
        if (Agent.Roots().Count == 0)
        {
            UpdateStatus();
            AddErrorCard("当前对话还没有挂载工作区：请先挂载至少一个目录，再发消息。");
            ScrollToEnd();
            return;
        }
        var text = InputBox.Text.Trim();
        if (text.Length == 0 && _attachments.Count == 0) return;

        var attachments = _attachments.ToList();
        InputBox.Text = "";
        _attachments.Clear();
        RefreshAttachmentPanel();
        SetBusy(true);
        try
        {
            await Agent.SendAsync(text, attachments);
        }
        catch (Exception ex)
        {
            AddErrorCard("发送失败：" + ex.Message);
        }
        finally
        {
            SetBusy(false);
            RefreshConversations();
            UpdateStatus();
            InputBox.Focus();
        }
    }

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Title = "选择图片或代码/文本文件",
            Filter = "所有文件|*.*|图片|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp|代码/文本|*.py;*.js;*.ts;*.json;*.cs;*.xaml;*.html;*.css;*.md;*.txt;*.xml;*.yaml;*.yml",
        };
        if (dialog.ShowDialog(this) != true) return;
        foreach (var file in dialog.FileNames) AddAttachmentFromPath(file);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                foreach (var file in files) AddAttachmentFromPath(file);
            }
            e.Handled = true;
            return;
        }
        var image = AttachmentLoader.LoadClipboardImage();
        if (image is not null)
        {
            AddAttachment(image);
            e.Handled = true;
        }
    }

    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (System.Windows.Clipboard.ContainsImage())
        {
            var image = AttachmentLoader.LoadClipboardImage();
            if (image is not null)
            {
                AddAttachment(image);
                e.CancelCommand();
            }
            return;
        }
        if (e.DataObject.GetDataPresent(DataFormats.FileDrop) &&
            e.DataObject.GetData(DataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files) AddAttachmentFromPath(file);
            e.CancelCommand();
        }
    }

    private void AddAttachmentFromPath(string path)
    {
        var attachment = AttachmentLoader.LoadFile(path);
        if (attachment is null)
        {
            MessageBox.Show(this, $"无法读取附件：{path}\n（只支持图片或较小的文本/代码文件）", "本地 AI 工作台",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        AddAttachment(attachment);
    }

    private void AddAttachment(Attachment attachment)
    {
        if (_attachments.Count >= 10)
        {
            MessageBox.Show(this, "一次最多添加 10 个附件。", "本地 AI 工作台");
            return;
        }
        _attachments.Add(attachment);
        RefreshAttachmentPanel();
        UpdateSendEnabled();
    }

    private void RefreshAttachmentPanel()
    {
        AttachmentPanel.Children.Clear();
        foreach (var attachment in _attachments)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 4) };
            if (attachment.Kind == "image")
            {
                var image = DataUrlToImage(attachment.DataUrl);
                if (image is not null)
                {
                    content.Children.Add(new Image
                    {
                        Source = image, Width = 30, Height = 30, Stretch = Stretch.UniformToFill,
                        Margin = new Thickness(0, 0, 7, 0),
                    });
                }
            }
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = attachment.Name, FontSize = 12, MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            info.Children.Add(new TextBlock
            {
                Text = attachment.Kind == "image" ? "图片" : $"{attachment.Size} 字符",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
            });
            content.Children.Add(info);

            var remove = new Button
            {
                Content = "×", Width = 18, Height = 18, Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E)),
                Cursor = Cursors.Hand,
            };
            remove.Click += (_, _) =>
            {
                _attachments.Remove(attachment);
                RefreshAttachmentPanel();
                UpdateSendEnabled();
            };
            content.Children.Add(remove);

            AttachmentPanel.Children.Add(new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 4, 6, 4),
                Child = content,
            });
        }
    }

    private static BitmapImage? DataUrlToImage(string dataUrl)
    {
        try
        {
            var index = dataUrl.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;
            var bytes = Convert.FromBase64String(dataUrl[(index + 7)..]);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.DecodePixelWidth = 360;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    // ---------------- 对话框 ----------------
    private void OpenWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (Agent.IsBusy)
        {
            MessageBox.Show(this, "正在生成回复，请稍后再修改工作区。", "本地 AI 工作台");
            return;
        }
        var dialog = new WorkspaceWindow(Agent.Workspaces) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        Agent.SetWorkspaces(dialog.Workspaces);
        UpdateStatus();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(Agent, Mcp) { Owner = this };
        dialog.ShowDialog();
        RefreshModelCombo();
        UpdateStatus();
    }

    private void NewMcpFromGreeting_Click(object sender, RoutedEventArgs e)
    {
        var editor = new McpEditorWindow(Mcp, null) { Owner = this };
        editor.ShowDialog();
        UpdateMcpStatus();
    }

    private async void ClearConversation_Click(object sender, RoutedEventArgs e)
    {
        if (Agent.IsBusy)
        {
            MessageBox.Show(this, "正在生成回复，请稍后再清空。", "本地 AI 工作台");
            return;
        }
        if (MessageBox.Show(this, "清空当前对话的全部消息？此操作不可恢复。", "本地 AI 工作台",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await Agent.ClearCurrentAsync();
        RenderTranscript();
    }
}
