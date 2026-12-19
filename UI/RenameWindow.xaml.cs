using System.Windows;

namespace LocalAIAgent.UI;

public partial class RenameWindow : Window
{
    public string ResultTitle { get; private set; } = "";

    public RenameWindow(string current)
    {
        InitializeComponent();
        TitleBox.Text = current;
        Loaded += (_, _) =>
        {
            TitleBox.Focus();
            TitleBox.SelectAll();
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var text = TitleBox.Text.Trim();
        if (text.Length == 0) return;
        ResultTitle = text.Length > 40 ? text[..40] : text;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
