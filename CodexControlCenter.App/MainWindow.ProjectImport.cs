using System.Windows;
using System.Windows.Controls;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private bool _importingNamedProjects;

    private async void ImportNamedProjects_Click(object sender, RoutedEventArgs e)
    {
        if (_importingNamedProjects) return;
        _importingNamedProjects = true;
        try
        {
            _viewModel.ReportStatus("Reading your Codex projects…");
            var projects = await _viewModel.DiscoverNamedProjectsAsync();
            if (projects.Count == 0)
            {
                _viewModel.ReportStatus("This Codex runtime reported no named projects.");
                return;
            }
            var rows = new StackPanel();
            var duplicateNames = projects.GroupBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var choices = projects.Select(project => new CheckBox
            {
                Margin = new Thickness(2, 5, 2, 5),
                Content = duplicateNames.Contains(project.Name) && project.Roots.FirstOrDefault() is { } root
                    ? new TextBlock { Text = $"{project.Name} · {root}", TextWrapping = TextWrapping.Wrap, MaxWidth = 400 }
                    : project.Name,
                ToolTip = project.Roots.Count == 0 ? "Codex project" : string.Join("\n", project.Roots),
                Tag = project
            }).ToArray();
            foreach (var choice in choices) rows.Children.Add(choice);
            var folderSuggestions = new CheckBox
            {
                Content = "Also assign unfiled chats with matching folders",
                IsChecked = false,
                Margin = new Thickness(0, 10, 0, 4)
            };
            var dialog = LocalDialog("Import Codex projects", "Import selected", new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Choose which projects to copy into Vantage.", Margin = new Thickness(0, 0, 0, 8) },
                    new ScrollViewer { Content = rows, MaxHeight = 350, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                    folderSuggestions,
                    new TextBlock { Text = "Shared directories never prove project ownership. Review folder matches carefully.", TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }
                }
            });
            if (dialog.ShowDialog() != true) { _viewModel.ReportStatus("Project import closed."); return; }
            var selected = choices.Where(choice => choice.IsChecked == true)
                .Select(choice => (CodexControlCenter.Core.CodexProjectListing)choice.Tag).ToArray();
            if (selected.Length == 0) { _viewModel.ReportStatus("Select a Codex project to import it."); return; }
            var result = await _viewModel.ImportNamedProjectsAsync(selected, folderSuggestions.IsChecked == true);
            var folderMatches = result.FolderMatches == 0 ? "" : $" {result.FolderMatches} matched by folder.";
            _viewModel.ReportStatus($"Imported {result.Projects} project(s). Assigned {result.Chats} chat(s).{folderMatches}");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _viewModel.ReportStatus($"Could not import Codex projects: {error.Message}"); }
        finally { _importingNamedProjects = false; }
    }
}
