using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalAIAgent.Core;
using Microsoft.Win32;

namespace LocalAIAgent.UI;

public partial class WorkspaceWindow : Window
{
    private sealed class Row
    {
        public required WorkspaceEntry Entry { get; init; }
        public required TextBox NoteBox { get; init; }
        public required Border Container { get; init; }
    }

    private readonly List<Row> _rows = new();

    public List<WorkspaceEntry> Workspaces { get; private set; } = new();

    public WorkspaceWindow(IReadOnlyList<WorkspaceEntry> current)
    {
        InitializeComponent();
        foreach (var item in current) AddRow(item);
        UpdateEmptyHint();
    }

    private void AddRow(WorkspaceEntry entry)
    {
        var pathText = new TextBlock
        {
            Text = entry.Path,
            FontSize = 12.5,
            FontFamily = new FontFamily("Consolas, Cascadia Mono"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3C, 0x44, 0x52)),
        };
        var noteBox = new TextBox
        {
            Style = (Style)FindResource("FieldBox"),
            Text = entry.Note,
            MaxLength = 200,
            Margin = new Thickness(0, 8, 0, 0),
            ToolTip = "备注会写进 System Prompt（最多 200 字）",
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
            Height = 46,
            VerticalContentAlignment = VerticalAlignment.Top,
        };
        var remove = new Button
        {
            Content = "移除",
            Style = (Style)FindResource("FlatButton"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10, 0, 0, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var stack = new StackPanel();
        stack.Children.Add(pathText);
        stack.Children.Add(noteBox);
        grid.Children.Add(stack);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(remove);

        var container = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEA, 0xED)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid,
        };
        var row = new Row { Entry = entry, NoteBox = noteBox, Container = container };
        _rows.Add(row);
        remove.Click += (_, _) =>
        {
            _rows.Remove(row);
            RowsPanel.Children.Remove(container);
            UpdateEmptyHint();
        };
        RowsPanel.Children.Add(container);
    }

    private void UpdateEmptyHint()
    {
        EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择要挂载到当前对话的目录",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        var selected = dialog.FolderNames.Length > 0 ? dialog.FolderNames : new[] { dialog.FolderName };
        foreach (var folder in selected)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (_rows.Any(r => string.Equals(r.Entry.Path, folder, StringComparison.OrdinalIgnoreCase))) continue;
            AddRow(new WorkspaceEntry { Path = folder, Enabled = true, Note = "" });
        }
        UpdateEmptyHint();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Workspaces = _rows.Select(row => new WorkspaceEntry
        {
            Path = row.Entry.Path,
            Enabled = true,
            Note = row.NoteBox.Text.Trim().Length > 200
                ? row.NoteBox.Text.Trim()[..200]
                : row.NoteBox.Text.Trim(),
        }).ToList();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
