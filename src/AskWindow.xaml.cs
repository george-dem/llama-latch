using System.Windows;

namespace Latch;

public partial class AskWindow : Window
{
    void CloseClicked(object s, RoutedEventArgs e) => Close();

    public AskWindow(AppEntry a, int slot, Action<Access> answer)
    {
        InitializeComponent();
        Question.Text = $"Let {a.Name} use Ollama?";
        Where.Text = a.Location;
        Letter.Text = a.Name.Length > 0 ? a.Name[..1].ToUpperInvariant() : "?";
        MainWindow.ShowPicture(Tile, a, 44, 13);
        FolderButton.IsEnabled = System.IO.Path.IsPathFullyQualified(a.Location);
        FolderButton.Click += (_, _) => App.ShowFolder(a.Location);
        AllowButton.Click += (_, _) => { answer(Access.Allow); Close(); };
        BlockButton.Click += (_, _) => { answer(Access.Block); Close(); };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 16;
            Top = Math.Max(area.Top, area.Bottom - (ActualHeight + 12) * (slot + 1));
        };
    }
}
