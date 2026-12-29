using System.Windows;

namespace Latch;

public partial class AskWindow : Window
{
    public AskWindow(AppEntry a, int slot, Action<Access> answer)
    {
        InitializeComponent();
        Question.Text = $"Let {a.Name} use Ollama?";
        Where.Text = a.Location;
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
