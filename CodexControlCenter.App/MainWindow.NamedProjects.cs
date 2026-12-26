using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Globalization;
using System.Runtime.InteropServices;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private Point? _sessionDragStart;
    private SessionInfo? _dragSession;
    private const string SessionDragFormat = "CodexControlCenter.InternalSession";
    private Popup? _sessionDragGhost;
    private SessionPlacementAdorner? _placementPreview;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X; public int Y; }
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    private void ShowSessionDragGhost(SessionInfo session)
    {
        var label = new ConsoleFrame
        {
            Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6), Opacity = .86, IsHitTestVisible = false,
            Child = new TextBlock { Text = session.Name, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)FindResource("Ink"), FontWeight = FontWeights.SemiBold }
        };
        _sessionDragGhost = new Popup { PlacementTarget = this, Placement = PlacementMode.Relative,
            AllowsTransparency = true, StaysOpen = true, IsHitTestVisible = false, Child = label };
        MoveSessionDragGhost();
        _sessionDragGhost.IsOpen = true;
    }

    private void MoveSessionDragGhost()
    {
        if (_sessionDragGhost is not { } ghost || !GetCursorPos(out var cursor)) return;
        var position = PointFromScreen(new Point(cursor.X, cursor.Y));
        ghost.HorizontalOffset = position.X + 14;
        ghost.VerticalOffset = position.Y + 18;
    }

    private void ClearPlacementPreview()
    {
        if (_placementPreview is not { } preview) return;
        AdornerLayer.GetAdornerLayer(preview.AdornedElement)?.Remove(preview);
        _placementPreview = null;
    }

    private void PreviewSessionPlacement(Button button)
    {
        if (_placementPreview?.AdornedElement == button || _dragSession is not { } session) return;
        ClearPlacementPreview();
        var layer = AdornerLayer.GetAdornerLayer(button);
        if (layer is null) return;
        _placementPreview = new SessionPlacementAdorner(button, session.Name,
            (Brush)FindResource("Panel"), (Brush)FindResource("Ink"));
        layer.Add(_placementPreview);
    }

    private sealed class SessionPlacementAdorner : Adorner
    {
        private readonly string _name;
        private readonly Brush _background;
        private readonly Brush _foreground;
        public SessionPlacementAdorner(UIElement element, string name, Brush background, Brush foreground) : base(element)
        {
            _name = name; _background = background; _foreground = foreground; IsHitTestVisible = false;
        }
        protected override void OnRender(DrawingContext drawing)
        {
            var size = AdornedElement.RenderSize;
            var row = new Rect(0, size.Height + 1, size.Width, 29);
            drawing.DrawRoundedRectangle(_background, new Pen(_foreground, 1), row, 4, 4);
            var text = new FormattedText(_name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, _foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = Math.Max(1, size.Width - 16), Trimming = TextTrimming.CharacterEllipsis };
            drawing.DrawText(text, new Point(8, size.Height + 7));
        }
    }

    private void SessionNavigation_DragStart(object sender, MouseButtonEventArgs e)
    {
        _sessionDragStart = null;
        _dragSession = null;
        if (ItemsControl.ContainerFromElement(SessionNavigation, e.OriginalSource as DependencyObject) is ListBoxItem item &&
            item.DataContext is SessionInfo session)
        {
            _sessionDragStart = e.GetPosition(SessionNavigation);
            _dragSession = session;
        }
    }

    private void SessionNavigation_DragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _sessionDragStart = null; _dragSession = null; return; }
        if (_sessionDragStart is not { } start || _dragSession is not { } session) return;
        var position = e.GetPosition(SessionNavigation);
        if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _sessionDragStart = null;
        try
        {
            ShowSessionDragGhost(session);
            void Feedback(object sender, GiveFeedbackEventArgs args) => MoveSessionDragGhost();
            SessionNavigation.GiveFeedback += Feedback;
            try
            {
            var data = new DataObject(SessionDragFormat, session.Id);
            DragDrop.DoDragDrop(SessionNavigation, data, DragDropEffects.Move);
            }
            finally { SessionNavigation.GiveFeedback -= Feedback; }
        }
        finally
        {
            ClearPlacementPreview();
            if (_sessionDragGhost is { } ghost) { ghost.IsOpen = false; ghost.Child = null; }
            _sessionDragGhost = null;
            _dragSession = null;
        }
    }

    private bool IsInternalSessionDrop(DragEventArgs e) =>
        _dragSession is { } session && e.Data.GetDataPresent(SessionDragFormat, false) &&
        e.Data.GetData(SessionDragFormat, false) is string id && id == session.Id;

    private void SessionTarget_DragOver(object sender, DragEventArgs e)
    {
        var valid = IsInternalSessionDrop(e) && sender is Button { Tag: string target } &&
            (target is "Pinned" or "Recents" || _viewModel.NamedProjects.Any(p => p.Name == target));
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        MoveSessionDragGhost();
        if (valid && sender is Button button) PreviewSessionPlacement(button);
        else ClearPlacementPreview();
        e.Handled = true;
    }

    private void SessionTarget_DragLeave(object sender, DragEventArgs e)
    {
        if (_placementPreview?.AdornedElement == sender) ClearPlacementPreview();
    }

    private async void SessionTarget_Drop(object sender, DragEventArgs e)
    {
        if (!IsInternalSessionDrop(e) || _dragSession is not { } session || sender is not Button { Tag: string target }) return;
        e.Handled = true;
        ClearPlacementPreview();
        await MoveSessionAsync(session, target);
    }

    private async void PinSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is { } session) await MoveSessionAsync(session, "Pinned");
        else _viewModel.ReportStatus("Select a session to pin.");
    }

    private async Task MoveSessionAsync(SessionInfo session, string target)
    {
        try
        {
            var annotation = _viewModel.AnnotationFor(session.Id);
            if (target == "Pinned")
            {
                if (!annotation.Pinned) await _viewModel.SaveAnnotationAsync(session.Id, annotation with { Pinned = true });
            }
            else
            {
                var project = _viewModel.NamedProjects.FirstOrDefault(p => p.Name == target);
                if (target != "Recents" && project is null) return;
                _viewModel.AssignNamedProject(session.Id, project?.Id);
                if (annotation.Pinned) await _viewModel.SaveAnnotationAsync(session.Id, annotation with { Pinned = false });
            }
            _viewModel.ReportStatus($"Session moved to {target}.");
        }
        catch (Exception ex) { _viewModel.ReportStatus($"Could not move session: {ex.Message}"); }
    }
    private string? ProjectNameDialog(string title, string initial)
    {
        var name = new TextBox { Text = initial, MaxLength = 100 };
        var dialog = LocalDialog(title, "Save", new StackPanel
        {
            Children = { new TextBlock { Text = "Project name" }, name }
        });
        return dialog.ShowDialog() == true ? name.Text : null;
    }

    private void NewNamedProject_Click(object sender, RoutedEventArgs e) => CreateProject(false);

    private void CreateProject(bool assign)
    {
        var session = _viewModel.SelectedSession;
        if (ProjectNameDialog("New named project", "") is not { } name) return;
        try
        {
            var project = _viewModel.CreateNamedProject(name);
            if (assign && session is not null) _viewModel.AssignNamedProject(session.Id, project.Id);
            _viewModel.ReportStatus($"Project “{project.Name}” created.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _viewModel.ReportStatus($"Could not save project: {ex.Message}"); }
    }

    private void SessionNavigation_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(SessionNavigation, e.OriginalSource as DependencyObject) is ListBoxItem item)
            item.IsSelected = true;
    }

    private void SessionNavigation_MenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (SessionNavigation.ContextMenu is not { } menu) return;
        menu.Items.Clear();
        if (_viewModel.SelectedSession is not { } session) { e.Handled = true; return; }
        var assign = new MenuItem { Header = "Move to project" };
        void Assign(string? id)
        {
            try { _viewModel.AssignNamedProject(session.Id, id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { _viewModel.ReportStatus($"Could not assign project: {ex.Message}"); }
        }
        foreach (var project in _viewModel.NamedProjects)
        {
            var item = new MenuItem { Header = project.Name };
            item.Click += (_, _) => Assign(project.Id);
            assign.Items.Add(item);
        }
        assign.Items.Add(new Separator());
        var recent = new MenuItem { Header = "Recents" };
        recent.Click += (_, _) => Assign(null);
        assign.Items.Add(recent);
        var create = new MenuItem { Header = "New named project…" };
        create.Click += (_, _) => CreateProject(true);
        assign.Items.Add(create);
        menu.Items.Add(assign);
        var unfile = new MenuItem { Header = "Remove from named project" };
        unfile.Click += (_, _) => Assign(null);
        menu.Items.Add(unfile);
        var rename = new MenuItem { Header = "Rename project", IsEnabled = _viewModel.NamedProjects.Count > 0 };
        foreach (var project in _viewModel.NamedProjects)
        {
            var item = new MenuItem { Header = project.Name };
            item.Click += (_, _) =>
            {
                if (ProjectNameDialog("Rename project", project.Name) is not { } name) return;
                try { _viewModel.RenameNamedProject(project.Id, name); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { _viewModel.ReportStatus($"Could not rename project: {ex.Message}"); }
            };
            rename.Items.Add(item);
        }
        menu.Items.Add(rename);
        menu.Items.Add(new Separator());
        var properties = new MenuItem { Header = "Rename, pin, archive…" };
        properties.Click += SessionProperties_Click;
        menu.Items.Add(properties);
    }
}
