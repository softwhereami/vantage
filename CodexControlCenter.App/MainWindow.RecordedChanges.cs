using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly List<Run> _recordedHunks = [];
    private int _recordedHunkIndex = -1;

    private void PreviousRecordedHunk_Click(object sender, RoutedEventArgs e) => MoveRecordedHunk(-1);
    private void NextRecordedHunk_Click(object sender, RoutedEventArgs e) => MoveRecordedHunk(1);

    private void MoveRecordedHunk(int delta)
    {
        var next = _recordedHunkIndex + delta;
        if (next < 0 || next >= _recordedHunks.Count) return;
        if (_recordedHunkIndex >= 0) _recordedHunks[_recordedHunkIndex].Background = null;
        _recordedHunkIndex = next;
        var line = _recordedHunks[next];
        line.Background = (Brush)FindResource("FocusFill");
        UpdateHunkControls();
        line.BringIntoView();
    }

    private void UpdateHunkControls()
    {
        if (RecordedHunkPosition is null) return;
        RecordedHunkPosition.Text = _recordedHunks.Count == 0 ? "No hunks" : $"Hunk {_recordedHunkIndex + 1} of {_recordedHunks.Count}";
        RecordedPreviousHunk.IsEnabled = _recordedHunkIndex > 0;
        RecordedNextHunk.IsEnabled = _recordedHunkIndex >= 0 && _recordedHunkIndex + 1 < _recordedHunks.Count;
    }

    private void RecordedReview_Loaded(object sender, RoutedEventArgs e)
    {
        if (RecordedEdits.SelectedItem is null && RecordedEdits.HasItems) RecordedEdits.SelectedIndex = 0;
        UpdateRecordedPatch();
        RecordedEdits.Focus();
    }

    private void RecordedTurnFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RecordedEdits is null || !ReferenceEquals(sender, e.OriginalSource)) return;
        if (RecordedTurnFilter.SelectedIndex == 0)
        {
            RecordedEdits.ItemsSource = _viewModel.FileEvents;
        }
        else
        {
            var turn = _viewModel.FileEvents.FirstOrDefault(edit => edit.TurnId is not null)?.TurnId;
            RecordedEdits.ItemsSource = turn is null ? Array.Empty<ActivityEvent>() :
                _viewModel.FileEvents.Where(edit => edit.TurnId == turn).ToArray();
            if (turn is null) _viewModel.ReportStatus("No turn identifier was reported for these edits.");
        }
        if (RecordedEdits.HasItems && RecordedEdits.SelectedIndex < 0) RecordedEdits.SelectedIndex = 0;
    }

    private void ShowRecordedChanges(ActivityEvent item)
    {
        if (_viewModel.FileEvents.FirstOrDefault(edit => edit.Id == item.Id) is { } recorded)
        {
            ShowTool(GitTab);
            SourceControlRecordedTab.IsSelected = true;
            if (!RecordedEdits.Items.Contains(recorded)) RecordedTurnFilter.SelectedIndex = 0;
            RecordedEdits.SelectedItem = recorded;
            RecordedEdits.ScrollIntoView(recorded);
            RecordedEdits.Focus();
            return;
        }
        ShowStandaloneRecordedChange(item);
    }

    private void RecordedReview_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.System && e.SystemKey is Key.Up or Key.Down)
        {
            MoveRecordedHunk(e.SystemKey == Key.Up ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.J or Key.K) ||
            !RecordedEdits.HasItems || RecordedEditFiles.IsDropDownOpen) return;
        var delta = e.Key == Key.J ? 1 : -1;
        RecordedEdits.SelectedIndex = Math.Clamp(RecordedEdits.SelectedIndex + delta, 0, RecordedEdits.Items.Count - 1);
        RecordedEdits.ScrollIntoView(RecordedEdits.SelectedItem);
        e.Handled = true;
    }

    private void RecordedEdit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RecordedEditFiles is null || !ReferenceEquals(sender, e.OriginalSource)) return;
        RecordedEditFiles.ItemsSource = RecordedEdits.SelectedItem is ActivityEvent edit ? RecordedFileChange.From(edit) : [];
        RecordedEditFiles.SelectedIndex = RecordedEditFiles.HasItems ? 0 : -1;
        UpdateRecordedPatch();
    }

    private void RecordedEditFile_Changed(object sender, SelectionChangedEventArgs e) => UpdateRecordedPatch();

    private void UpdateRecordedPatch()
    {
        if (RecordedPatch is null) return;
        _recordedHunks.Clear();
        _recordedHunkIndex = -1;
        UpdateHunkControls();
        var file = RecordedEditFiles.SelectedItem as RecordedFileChange;
        RecordedEditFiles.ToolTip = file?.Path;
        RecordedOpenFile.IsEnabled = file is not null;
        RecordedUndo.IsEnabled = file?.CanPreviewUndo == true;
        var body = new Paragraph { Margin = new Thickness(0) };
        RecordedPatch.Document.Blocks.Clear();
        RecordedPatch.Document.PagePadding = new Thickness(0);
        RecordedPatch.Document.Blocks.Add(body);
        var text = file?.Diff;
        if (string.IsNullOrWhiteSpace(text))
        {
            body.Inlines.Add(new Run(file is null ? "Select a recorded edit to review its patch." : "No text patch was recorded for this file.")
                { Foreground = (Brush)FindResource("Muted") });
            return;
        }
        var lastLine = false;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (lastLine) body.Inlines.Add(new LineBreak());
            lastLine = true;
            var brush = line switch
            {
                _ when line.StartsWith("@@ ", StringComparison.Ordinal) => "Accent",
                _ when line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) => "Muted",
                _ when line.StartsWith('+') => "Success",
                _ when line.StartsWith('-') => "Danger",
                _ => "Ink"
            };
            var changeLine = new Run(line.Replace("\t", "    "));
            changeLine.SetResourceReference(TextElement.ForegroundProperty, brush);
            body.Inlines.Add(changeLine);
            if (line.StartsWith("@@ ", StringComparison.Ordinal)) _recordedHunks.Add(changeLine);
        }
        RecordedPatch.ScrollToHome();
        if (_recordedHunks.Count > 0)
        {
            _recordedHunkIndex = 0;
            _recordedHunks[0].Background = (Brush)FindResource("FocusFill");
            UpdateHunkControls();
        }
    }

    private void OpenReviewedFile_Click(object sender, RoutedEventArgs e)
    {
        if (RecordedEditFiles.SelectedItem is RecordedFileChange file) OpenConversationFile(file.Path, file.Line);
    }

    private void UndoReviewedFile_Click(object sender, RoutedEventArgs e)
    {
        if (RecordedEdits.SelectedItem is ActivityEvent edit && RecordedEditFiles.SelectedItem is RecordedFileChange file)
            PreviewRecordedFileUndo(edit, file);
    }

    private void PreviewRecordedFileUndo(ActivityEvent item, RecordedFileChange file) =>
        _ = PreviewRecordedUndoAsync(item, file.Path, file.Diff);

    private void ShowStandaloneRecordedChange(ActivityEvent item)
    {
        var changes = RecordedFileChange.From(item);
        if (changes.Count == 0)
        {
            _viewModel.ReportStatus("This edit has no recorded file details.");
            return;
        }
        var files = new ComboBox { ItemsSource = changes, DisplayMemberPath = nameof(RecordedFileChange.Path),
            ToolTip = "Select a file to review", Margin = new Thickness(0, 0, 0, 7) };
        var patch = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, Height = 270,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas") };
        var undo = new Button { Content = "Preview undo", Style = (Style)FindResource("QuietButton"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 7, 0, 0) };
        var panel = new StackPanel { Children = { files, patch, undo } };
        var dialog = LocalDialog(_viewingAgent?.Name ?? _viewModel.SelectedSession?.Name ?? "Recorded file changes", "Open file", panel);
        dialog.Width = 640;
        files.SelectionChanged += (_, _) =>
        {
            if (files.SelectedItem is not RecordedFileChange change) return;
            patch.Text = change.Diff.Length == 0 ? "No text diff was recorded for this file." : change.Diff;
            undo.IsEnabled = change.CanPreviewUndo && _viewModel.IsThreadInSelectedChat(item.SessionId);
        };
        files.SelectedIndex = 0;
        var previewUndo = false;
        undo.Click += (_, _) => { previewUndo = true; dialog.DialogResult = true; };
        if (dialog.ShowDialog() != true || files.SelectedItem is not RecordedFileChange selected) return;
        if (previewUndo) _ = PreviewRecordedUndoAsync(item, selected.Path, selected.Diff);
        else OpenConversationFile(selected.Path, selected.Line);
    }
}
