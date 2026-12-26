using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void AlignPromptHint()
    {
        if (!PromptField.IsLoaded || PromptField.Text.Length != 0) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!PromptField.IsLoaded || PromptField.Text.Length != 0) return;
            var caret = PromptField.GetRectFromCharacterIndex(0);
            if (caret.IsEmpty) return;
            PromptHint.Margin = new Thickness(PromptField.Margin.Left + caret.X, caret.Y, 2, 0);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateComposerFiles()
    {
        ComposerFileList.Children.Clear();
        foreach (var file in ContextWorkspace.DraftEntries)
        {
            var name = new TextBlock { Text = file.Source, MaxWidth = 170, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 4, 0), ToolTip = file.ToString() };
            var remove = new Button { Content = "×", ToolTip = $"Remove {file.Source}" };
            AutomationProperties.SetName(remove, $"Remove {file.Source}");
            remove.Click += (_, _) => ContextWorkspace.Detach(file.Id);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(3),
                Children = { name, remove } };
            if (file.Video is not null && _viewModel.SelectedSession is { } chat)
            {
                var edit = new Button { Content = "Edit range", ToolTip = "Review video timing and optionally attach a still frame" };
                edit.Click += (_, _) => EditVideoReference(chat.Id, file);
                row.Children.Insert(1, edit);
            }
            row.SetResourceReference(Panel.BackgroundProperty, "Recessed");
            ComposerFileList.Children.Add(row);
        }
    }
}
