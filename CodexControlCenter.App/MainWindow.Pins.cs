using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record WidgetPin(Guid Id, bool Closed = false, double Height = 84);
    private List<WidgetPin> ReadPins()
    {
        if (_widgetChat is null || _viewModel.WidgetState(_widgetChat,"inspector") is not { } data) return [];
        try { return JsonSerializer.Deserialize<List<WidgetPin>>(data) ?? []; }
        catch (JsonException) { return []; }
    }

    private void PinSessionWidget_Click(object sender,RoutedEventArgs e)
    {
        if (_widgetChat is not { } chat || ActiveWidget(sender) is not { } widget) return;
        var pins = ReadPins();
        pins.RemoveAll(x => x.Id == widget.Id);
        pins.Insert(0,new(widget.Id));
        _viewModel.SetWidgetState(chat,"inspector",JsonSerializer.Serialize(pins.Take(64)));
        DrawPinnedWidgets();
        ShowTool(WidgetInspectorTab);
    }

    private void DrawPinnedWidgets()
    {
        PinnedWidgets.Children.Clear();
        if (_widgetChat is not { } chat) return;
        var pins = ReadPins();
        void Save(bool redraw = true)
        {
            if (_viewModel.SelectedSession?.Id != chat || _widgetChat != chat) return;
            _viewModel.SetWidgetState(chat,"inspector",JsonSerializer.Serialize(pins));
            if (redraw) DrawPinnedWidgets();
        }
        foreach (var pin in pins.ToArray())
        {
            if (_renderedWidgets.FirstOrDefault(x => x.Id == pin.Id) is not { } widget) continue;
            var stack = new StackPanel { DataContext = widget };
            var header = new TextBlock { Text = widget.Category + "  /  " + widget.Widget.Title,
                ToolTip = widget.Label, TextWrapping = TextWrapping.Wrap };
            header.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
            var bar = new WrapPanel();
            stack.Children.Add(header); stack.Children.Add(bar);
            void Key(string title, string hint, RoutedEventHandler click)
            {
                var button = new Button { Content = title, Padding = new Thickness(4,1,4,1), ToolTip = hint };
                System.Windows.Automation.AutomationProperties.SetName(button,hint);
                button.Click += click; bar.Children.Add(button);
            }
            Key("Review","Review action",ReviewSessionWidget_Click);
            Key("Edit","Edit widget",EditSessionWidget_Click);
            Key(pin.Closed ? "+" : "−","Toggle summary",(_,_) => { pins[pins.IndexOf(pin)] = pin with { Closed = !pin.Closed }; Save(); });
            Key("↑","Move up",(_,_) => { var i = pins.IndexOf(pin); if (i > 0) { pins.RemoveAt(i); pins.Insert(i-1,pin); Save(); } });
            Key("↓","Move down",(_,_) => { var i = pins.IndexOf(pin); if (i < pins.Count-1) { pins.RemoveAt(i); pins.Insert(i+1,pin); Save(); } });
            Key("×","Unpin",(_,_) => { pins.Remove(pin); Save(); });
            if (!pin.Closed)
            {
                var body = new TextBox { Text = widget.Summary, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = Math.Clamp(pin.Height,42,300) };
                var resize = new Thumb { Height = 5, Cursor = System.Windows.Input.Cursors.SizeNS, ToolTip = "Resize summary" };
                resize.SetResourceReference(BackgroundProperty,"Line");
                resize.DragDelta += (_,e) => body.Height = Math.Clamp(body.Height+e.VerticalChange,42,300);
                resize.DragCompleted += (_,_) => { pins[pins.IndexOf(pin)] = pin with { Height = body.Height }; Save(); };
                stack.Children.Add(body); stack.Children.Add(resize);
            }
            var frame = new Border { Child=stack, BorderThickness = new Thickness(1), Padding = new Thickness(5), Margin = new Thickness(0,2,0,4) };
            frame.SetResourceReference(Border.BorderBrushProperty,"FrameLine");
            PinnedWidgets.Children.Add(frame);
        }
        if (PinnedWidgets.Children.Count == 0)
            PinnedWidgets.Children.Add(new TextBlock { Text = "Right-click a chat widget to pin it here.", TextWrapping = TextWrapping.Wrap });
    }
}
