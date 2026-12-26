using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed class ImageFocusWindow : Window
{
    private readonly Canvas stage = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Image image;
    private readonly int width, height;
    private readonly List<FocusRegion> regions;
    private readonly TextBox note = new() { MaxLength = 500, MinWidth = 120, ToolTip = "Optional note for this region" };
    private readonly TextBlock status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    private readonly bool editable;
    private double scale = 1;
    private Point offset, start, origin;
    private int selected = -1;
    private FocusRegion? original;
    private enum Drag { None, Draw, Move, Resize, Pan }
    private Drag drag;
    private bool fitted = true;

    internal FocusRegion[] Result => regions.ToArray();

    internal ImageFocusWindow(Window owner, string name, BitmapSource source, FocusRegion[]? boxes = null)
    {
        Owner = owner;
        Title = name;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = Math.Min(SystemParameters.WorkArea.Width, Math.Max(640, owner.ActualWidth - 36));
        Height = Math.Min(SystemParameters.WorkArea.Height, Math.Max(430, owner.ActualHeight - 36));
        MinWidth = 530;
        MinHeight = 340;
        width = source.PixelWidth;
        height = source.PixelHeight;
        editable = boxes is not null;
        regions = [.. boxes ?? []];
        image = new Image { Source = source, Stretch = Stretch.Fill, IsHitTestVisible = false };
        stage.Children.Add(image);
        var root = new DockPanel { Margin = new Thickness(10) };
        var tools = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(tools, Dock.Top);
        root.Children.Add(tools);
        void Tool(string label, Action click, string? hint = null)
        {
            var button = new Button { Content = label, ToolTip = hint ?? label, Margin = new Thickness(0, 0, 4, 0) };
            button.Click += (_, _) => click();
            tools.Children.Add(button);
        }
        Tool("Fit", Fit);
        Tool("−", () => Zoom(.8, Center), "Zoom out");
        Tool("+", () => Zoom(1.25, Center), "Zoom in");
        Tool("1:1", () => Zoom(1 / scale, Center), "Original size");
        tools.Children.Add(status);
        if (editable)
        {
            Tool("Next", () => Select(regions.Count == 0 ? -1 : (selected + 1) % regions.Count));
            Tool("Remove", Remove);
            Tool("Save regions", () => DialogResult = true);
            var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            footer.Children.Add(new TextBlock { Text = "NOTE  ", VerticalAlignment = VerticalAlignment.Center });
            AutomationProperties.SetName(note, "Region note");
            footer.Children.Add(note);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            note.TextChanged += (_, _) =>
            {
                if (selected >= 0) regions[selected] = regions[selected] with { Note = note.Text };
            };
        }
        Tool(editable ? "Cancel" : "Close", Close, "Escape");
        var hint = new TextBlock { Text = editable
            ? "Drag to mark up to 12 regions. Drag inside to move or use the lower-right handle to resize. Right-drag to pan."
            : "Scroll to zoom. Drag to pan.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(hint, Dock.Bottom);
        root.Children.Add(hint);
        var well = new Border { Child = stage };
        well.SetResourceReference(BackgroundProperty, "Recessed");
        root.Children.Add(well);
        WorkbenchDialogChrome.SetContent(this, root);
        stage.SizeChanged += (_, _) => { if (fitted) Fit(); else Paint(); };
        stage.MouseWheel += (_, e) => Zoom(e.Delta > 0 ? 1.2 : 1 / 1.2, e.GetPosition(stage));
        stage.MouseDown += Begin;
        stage.MouseMove += MovePointer;
        stage.MouseUp += (_, _) => { drag = Drag.None; stage.ReleaseMouseCapture(); };
        stage.LostMouseCapture += (_, _) => drag = Drag.None;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && !note.IsKeyboardFocusWithin) Remove();
        };
        Select(regions.Count - 1);
    }

    private Point Center => new(stage.ActualWidth / 2, stage.ActualHeight / 2);
    private Point Pixels(Point p) => new((p.X - offset.X) / scale, (p.Y - offset.Y) / scale);

    private void Fit()
    {
        fitted = true;
        scale = Math.Max(.001, Math.Min(stage.ActualWidth / width, stage.ActualHeight / height));
        offset = new Point(Center.X - width * scale / 2, Center.Y - height * scale / 2);
        Paint();
    }

    private void Zoom(double factor, Point pivot)
    {
        fitted = false;
        var p = Pixels(pivot);
        scale = Math.Clamp(scale * factor, .001, 32);
        offset = new Point(pivot.X - p.X * scale, pivot.Y - p.Y * scale);
        Paint();
    }

    private void Select(int index)
    {
        selected = index;
        note.IsEnabled = index >= 0;
        note.Text = index >= 0 ? regions[index].Note : "";
        Paint();
    }

    private void Remove()
    {
        if (selected < 0) return;
        drag = Drag.None;
        regions.RemoveAt(selected);
        Select(Math.Min(selected, regions.Count - 1));
    }

    private void Begin(object sender, MouseButtonEventArgs e)
    {
        origin = e.GetPosition(stage);
        start = Pixels(origin);
        if (!editable || e.ChangedButton != MouseButton.Left) drag = Drag.Pan;
        else
        {
            var index = regions.FindLastIndex(r => InsideHandle(r) ||
                start.X >= r.X && start.X <= r.X + r.Width && start.Y >= r.Y && start.Y <= r.Y + r.Height);
            if (index < 0 && (regions.Count >= 12 || start.X < 0 || start.Y < 0 || start.X >= width || start.Y >= height)) return;
            Select(index);
            original = index >= 0 ? regions[index] : null;
            drag = original is null ? Drag.Draw : InsideHandle(original) ? Drag.Resize : Drag.Move;
        }
        stage.CaptureMouse();

        bool InsideHandle(FocusRegion r) => Math.Abs(start.X - r.X - r.Width) * scale <= 7 &&
                                             Math.Abs(start.Y - r.Y - r.Height) * scale <= 7;
    }

    private void MovePointer(object sender, MouseEventArgs e)
    {
        if (!stage.IsMouseCaptured || drag == Drag.None) return;
        var point = e.GetPosition(stage);
        if (drag == Drag.Pan)
        {
            fitted = false;
            offset += point - origin;
            origin = point;
        }
        else
        {
            var pixel = Pixels(point);
            var next = drag switch
            {
                Drag.Move => original!.Move((int)Math.Round(pixel.X - start.X), (int)Math.Round(pixel.Y - start.Y), width, height),
                Drag.Resize => FocusRegion.FromCorners(width, height, original!.X, original.Y, pixel.X, pixel.Y),
                _ => FocusRegion.FromCorners(width, height, start.X, start.Y, pixel.X, pixel.Y)
            };
            if (next is null) return;
            if (selected < 0)
            {
                regions.Add(next);
                Select(regions.Count - 1);
            }
            else regions[selected] = next with { Note = note.Text };
        }
        Paint();
    }

    private void Paint()
    {
        image.Width = scale * width;
        image.Height = scale * height;
        Canvas.SetLeft(image, offset.X);
        Canvas.SetTop(image, offset.Y);
        if (stage.Children.Count > 1) stage.Children.RemoveRange(1, stage.Children.Count - 1);
        status.Text = $"{width}×{height}  {scale:P0}" + (editable ? $"  {selected + 1}/{regions.Count}" : "");
        for (int i = 0; i < regions.Count; i++)
        {
            var r = regions[i];
            var line = (Brush)FindResource(i == selected ? "Phosphor" : "Accent");
            var rect = new Border { Width = r.Width * scale, Height = r.Height * scale,
                BorderBrush = line, BorderThickness = new Thickness(i == selected ? 2 : 1),
                Background = new SolidColorBrush(Color.FromArgb(26, 124, 197, 204)), IsHitTestVisible = false };
            var x = offset.X + r.X * scale;
            var y = offset.Y + r.Y * scale;
            Canvas.SetLeft(rect, x);
            Canvas.SetTop(rect, y);
            stage.Children.Add(rect);
            if (i != selected) continue;
            var grip = new Border { Width = 10, Height = 10, Background = line, IsHitTestVisible = false };
            Canvas.SetLeft(grip, x + rect.Width - 5);
            Canvas.SetTop(grip, y + rect.Height - 5);
            stage.Children.Add(grip);
        }
    }
}
