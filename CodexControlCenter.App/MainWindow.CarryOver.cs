using System.Windows;
using System.Windows.Controls;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void CarryOver_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { } chat) return;
        var state = _viewModel.ResumeFor(chat.Id);
        var notes = new TextBox { Text = state.CarryNotes ?? "", MaxLength = 1200, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var files = new CheckBox { Content = "Last editor file and line", IsChecked = state.CarryFiles, Margin = new Thickness(0, 8, 0, 4) };
        var recent = new CheckBox { Content = "Short excerpts from the two previous messages", IsChecked = state.CarryRecent };
        var content = new StackPanel { Children =
        {
            new TextBlock { Text = "Write the decisions and unfinished work you want in the next thread.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) },
            notes, files, recent
        }};
        if (LocalDialog("Carry-over for " + chat.Name, "Save", content).ShowDialog() == true && _viewModel.SelectedSession?.Id == chat.Id)
            _viewModel.SetCarryOver(chat.Id, notes.Text.Trim(), recent.IsChecked == true, files.IsChecked == true);
    }
}
