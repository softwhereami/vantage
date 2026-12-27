using System.IO;
using CodexControlCenter.Core;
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
        var tasks = new ComboBox { DisplayMemberPath=nameof(LocalPlanItem.Title), Margin=new Thickness(0,8,0,4) };
        System.Windows.Automation.AutomationProperties.SetName(tasks,"Unfinished goals and tasks");
        var add = new Button { Content="Add selected item to notes", HorizontalAlignment=HorizontalAlignment.Left };
        var status = new TextBlock { TextWrapping=TextWrapping.Wrap };
        try
        {
            var plan = new LocalTaskPlanStore(Path.Combine(CodexPaths.AppData,"task-plans.json")).Load(chat.Id);
            var unfinished = plan.Where(item=>!item.Completed).ToArray();
            if (unfinished.Length>0)
            {
                tasks.ItemsSource=unfinished;
                tasks.SelectedIndex=0;
                content.Children.Add(tasks);
                content.Children.Add(add);
                add.Click+=(_,_)=>
                {
                    if(tasks.SelectedItem is not LocalPlanItem item)return;
                    var stateLabel=LocalTaskPlanStore.IsBlocked(item,plan) ? "Blocked" : "Open";
                    var line=$"- {stateLabel} {item.Kind}: {item.Title}";
                    var updated=notes.Text.Length==0 ? line : notes.Text+"\r\n"+line;
                    if(updated.Length>notes.MaxLength)
                    { status.Text="Shorten the notes to fit this item within 1,200 characters."; return; }
                    notes.Text=updated;
                    notes.ScrollToEnd();
                    status.Text="Added a snapshot. Review it before continuing the thread.";
                };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { status.Text="The task plan is unavailable. You can still edit the notes."; }
        content.Children.Add(status);
        if (LocalDialog("Carry-over for " + chat.Name, "Save", content).ShowDialog() == true && _viewModel.SelectedSession?.Id == chat.Id)
            _viewModel.SetCarryOver(chat.Id, notes.Text.Trim(), recent.IsChecked == true, files.IsChecked == true);
    }
}
