using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using LocalAIAgent.Core;
using MdBlock = Markdig.Syntax.Block;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;

namespace LocalAIAgent.UI;

/// <summary>把 Markdown 渲染为原生 WPF 控件（含代码高亮）。</summary>
public sealed class MarkdownView : ContentControl
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private static readonly Brush CodeBg = new SolidColorBrush(Color.FromRgb(0xF7, 0xF8, 0xFA));
    private static readonly Brush CodeBorder = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8A, 0x91, 0x9E));
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x29));
    private static readonly FontFamily Mono = new("Consolas, Cascadia Mono, Courier New");

    public MarkdownView()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        IsTabStop = false;
    }

    public void SetMarkdown(string? markdown)
    {
        var panel = new StackPanel();
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            try
            {
                var document = Markdown.Parse(markdown, Pipeline);
                foreach (var block in document) AddBlock(panel, block);
            }
            catch
            {
                panel.Children.Add(PlainText(markdown));
            }
        }
        Content = panel;
    }

    private void AddBlock(StackPanel panel, MdBlock block)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var text = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = heading.Level switch { 1 => 20, 2 => 18, 3 => 16, _ => 15 },
                    Margin = new Thickness(0, heading.Level == 1 ? 12 : 10, 0, 6),
                    Foreground = TextBrush,
                };
                if (heading.Inline is not null) AddInlines(text, heading.Inline);
                panel.Children.Add(text);
                break;
            }
            case ParagraphBlock paragraph:
            {
                var text = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 14.5,
                    LineHeight = 24,
                    Margin = new Thickness(0, 0, 0, 8),
                    Foreground = TextBrush,
                };
                if (paragraph.Inline is not null) AddInlines(text, paragraph.Inline);
                panel.Children.Add(text);
                break;
            }
            case FencedCodeBlock fenced:
            {
                panel.Children.Add(CodeBlockView(fenced.Lines.ToString(), fenced.Info ?? ""));
                break;
            }
            case CodeBlock code:
            {
                panel.Children.Add(CodeBlockView(code.Lines.ToString(), ""));
                break;
            }
            case ListBlock list:
            {
                var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                var index = 1;
                foreach (var item in list)
                {
                    if (item is not ListItemBlock listItem) continue;
                    var grid = new Grid { Margin = new Thickness(2, 1, 0, 1) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var marker = new TextBlock
                    {
                        Text = list.IsOrdered ? $"{index}." : "•",
                        FontSize = 14.5,
                        Margin = new Thickness(2, 0, 8, 0),
                        Foreground = list.IsOrdered ? Muted : TextBrush,
                        MinWidth = 14,
                    };
                    Grid.SetColumn(marker, 0);
                    grid.Children.Add(marker);
                    var body = new StackPanel();
                    foreach (var child in listItem)
                    {
                        if (child is ParagraphBlock paragraphBlock)
                        {
                            var text = new TextBlock
                            {
                                TextWrapping = TextWrapping.Wrap,
                                FontSize = 14.5,
                                LineHeight = 23,
                            };
                            if (paragraphBlock.Inline is not null) AddInlines(text, paragraphBlock.Inline);
                            body.Children.Add(text);
                        }
                        else
                        {
                            AddBlock(body, child);
                        }
                    }
                    Grid.SetColumn(body, 1);
                    grid.Children.Add(body);
                    stack.Children.Add(grid);
                    index++;
                }
                panel.Children.Add(stack);
                break;
            }
            case QuoteBlock quote:
            {
                var body = new StackPanel();
                foreach (var child in quote) AddBlock(body, child);
                var border = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xD5, 0xDA, 0xE6)),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB)),
                    Padding = new Thickness(12, 6, 10, 2),
                    Margin = new Thickness(0, 0, 0, 8),
                    CornerRadius = new CornerRadius(0, 8, 8, 0),
                    Child = body,
                };
                panel.Children.Add(border);
                break;
            }
            case ThematicBreakBlock:
                panel.Children.Add(new Border
                {
                    Height = 1, Background = CodeBorder, Margin = new Thickness(0, 8, 0, 10),
                });
                break;
            case MdTable table:
                panel.Children.Add(TableView(table));
                break;
            case HtmlBlock html:
                panel.Children.Add(PlainText(HtmlText.ToText(html.Lines.ToString())));
                break;
            case ContainerBlock container:
                foreach (var child in container) AddBlock(panel, child);
                break;
            case LeafBlock leaf when leaf.Inline is not null:
            {
                var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14.5, LineHeight = 23 };
                AddInlines(text, leaf.Inline);
                panel.Children.Add(text);
                break;
            }
        }
    }

    private static TextBlock PlainText(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 14.5,
        LineHeight = 23,
        Foreground = TextBrush,
        Margin = new Thickness(0, 0, 0, 8),
    };

    private void AddInlines(TextBlock target, ContainerInline container) =>
        AddInlines(target.Inlines, container);

    private void AddInlines(InlineCollection target, ContainerInline container)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case EmphasisInline emphasis:
                {
                    var span = new Span();
                    if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.SemiBold;
                    if (emphasis.DelimiterCount == 1 || emphasis.DelimiterCount == 3)
                        span.FontStyle = FontStyles.Italic;
                    AddInlines(span.Inlines, emphasis);
                    target.Add(span);
                    break;
                }
                case CodeInline code:
                    target.Add(new Run(code.Content)
                    {
                        FontFamily = Mono,
                        FontSize = 12.5,
                        Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF3, 0xF5)),
                        Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x3A, 0x5E)),
                    });
                    break;
                case LinkInline link:
                {
                    var hyperlink = new Hyperlink();
                    AddInlines(hyperlink.Inlines, link);
                    if (!string.IsNullOrWhiteSpace(link.Url))
                    {
                        var url = link.Url!;
                        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                            !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                            url = "https://" + url;
                        try { hyperlink.NavigateUri = new Uri(url); }
                        catch { /* 非法链接按纯文本处理 */ }
                        hyperlink.RequestNavigate += (_, args) =>
                        {
                            try { Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
                            catch { /* 忽略 */ }
                        };
                        hyperlink.Foreground = new SolidColorBrush(Color.FromRgb(0x3B, 0x5B, 0xDB));
                        hyperlink.TextDecorations = TextDecorations.Underline;
                    }
                    target.Add(hyperlink);
                    break;
                }
                case LineBreakInline lineBreak:
                    target.Add(lineBreak.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case AutolinkInline autolink:
                {
                    var hyperlink = new Hyperlink(new Run(autolink.Url))
                    {
                        Foreground = new SolidColorBrush(Color.FromRgb(0x3B, 0x5B, 0xDB)),
                    };
                    try
                    {
                        var url = autolink.Url;
                        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
                        hyperlink.NavigateUri = new Uri(url);
                        hyperlink.RequestNavigate += (_, args) =>
                        {
                            try { Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
                            catch { /* 忽略 */ }
                        };
                    }
                    catch { /* 忽略 */ }
                    target.Add(hyperlink);
                    break;
                }
                case ContainerInline nested:
                    AddInlines(target, nested);
                    break;
                case HtmlInline html:
                    target.Add(new Run(HtmlText.ToText(html.Tag ?? "")));
                    break;
            }
        }
    }


    private FrameworkElement CodeBlockView(string code, string language)
    {
        var lang = (language ?? "").Trim().ToLowerInvariant();
        var header = new Grid { Margin = new Thickness(10, 6, 8, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new TextBlock
        {
            Text = lang.Length > 0 ? lang : "code",
            FontSize = 10.5,
            Foreground = Muted,
            FontFamily = Mono,
        };
        header.Children.Add(label);
        var copy = new Button
        {
            Content = "复制",
            FontSize = 10.5,
            Padding = new Thickness(6, 1, 6, 1),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Muted,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(code); } catch { /* 忽略 */ }
        };
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);

        var body = new TextBlock
        {
            FontFamily = Mono,
            FontSize = 12.5,
            LineHeight = 19,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush,
            Margin = new Thickness(10, 2, 10, 9),
        };
        Highlight(body, code, lang);

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(body);
        return new Border
        {
            Background = CodeBg,
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 2, 0, 10),
            Child = stack,
        };
    }

    private static readonly Regex TokenRegex = new(
        @"(?<comment>/\*[\s\S]*?\*/|//[^\n]*|#[^\n]*|<!--[\s\S]*?-->)|(?<string>""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*')|(?<number>\b\d+(?:\.\d+)?\b)|(?<word>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> CommonKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "while", "return", "function", "class", "new", "const", "let", "var",
        "import", "from", "as", "try", "catch", "finally", "throw", "switch", "case", "break",
        "continue", "def", "lambda", "pass", "raise", "with", "yield", "async", "await", "not",
        "and", "or", "in", "is", "None", "True", "False", "null", "true", "false", "this",
        "public", "private", "static", "void", "int", "string", "bool", "double", "float", "using",
        "namespace", "struct", "enum", "interface", "override", "virtual", "readonly", "foreach",
        "typeof", "instanceof", "extends", "implements", "export", "default", "delete", "self",
    };

    private static void Highlight(TextBlock target, string code, string lang)
    {
        var position = 0;
        foreach (Match match in TokenRegex.Matches(code))
        {
            if (match.Index > position)
                target.Inlines.Add(new Run(code[position..match.Index]));
            var value = match.Value;
            Brush? brush = null;
            var italic = false;
            if (match.Groups["comment"].Success)
            {
                brush = new SolidColorBrush(Color.FromRgb(0x6A, 0x73, 0x7D));
                italic = true;
            }
            else if (match.Groups["string"].Success)
            {
                brush = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
            }
            else if (match.Groups["number"].Success)
            {
                brush = new SolidColorBrush(Color.FromRgb(0xB2, 0x6A, 0x00));
            }
            else if (match.Groups["word"].Success)
            {
                if (CommonKeywords.Contains(value) ||
                    ((lang is "python" or "py") && (value == "print" || value == "elif")))
                    brush = new SolidColorBrush(Color.FromRgb(0x7A, 0x3E, 0x9D));
                else if (lang == "json")
                    brush = null;
            }
            var run = new Run(value);
            if (brush is not null) run.Foreground = brush;
            if (italic) run.FontStyle = FontStyles.Italic;
            target.Inlines.Add(run);
            position = match.Index + match.Length;
        }
        if (position < code.Length) target.Inlines.Add(new Run(code[position..]));
    }

    private FrameworkElement TableView(MdTable table)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 10) };
        var rowIndex = 0;
        foreach (var rowObj in table)
        {
            if (rowObj is not MdTableRow row) continue;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var columnIndex = 0;
            foreach (var cellObj in row)
            {
                if (cellObj is not MdTableCell cell) continue;
                if (grid.ColumnDefinitions.Count <= columnIndex)
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var body = new StackPanel { Margin = new Thickness(7, 4, 7, 4) };
                foreach (var child in cell)
                {
                    if (child is ParagraphBlock paragraph && paragraph.Inline is not null)
                    {
                        var text = new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            FontSize = 13,
                            FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal,
                        };
                        AddInlines(text, paragraph.Inline);
                        body.Children.Add(text);
                    }
                }
                var border = new Border
                {
                    BorderBrush = CodeBorder,
                    BorderThickness = new Thickness(columnIndex == 0 ? 1 : 0, rowIndex == 0 ? 1 : 0, 1, 1),
                    Background = row.IsHeader
                        ? new SolidColorBrush(Color.FromRgb(0xF7, 0xF8, 0xFA))
                        : Brushes.White,
                    Child = body,
                };
                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, columnIndex);
                grid.Children.Add(border);
                columnIndex++;
            }
            rowIndex++;
        }
        return grid;
    }
}
