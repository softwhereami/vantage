using System.Windows;
using System.Windows.Media;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private sealed record DisplayColors(string Black, string Text, string Secondary, string Light, string Active,
        string Attention, string Rule, string Faint, string Well, string Surface, string Selected);

    private static readonly Dictionary<string, DisplayColors> Displays = new()
    {
        ["Endurance"] = new("#080D10","#DCE8E7","#8A9FA3","#ACD5D8","#7CC5CC","#D9A85E","#42626A","#293B41","#0C1419","#142027","#1A333B"),
        ["Ivory"] = new("#060706","#EBE8D8","#A5A89F","#DADBCB","#91CACB","#EDB460","#666A62","#333831","#0B0D0C","#191C19","#273C3B"),
        ["Lunar"] = new("#020303","#F0F2F1","#A6AFAC","#D9E2DE","#CADAD4","#E8D6AE","#626B67","#2D3431","#0A0D0C","#161B19","#303B38"),
        ["Cryogenic"] = new("#03090D","#D5E9F0","#8CA8B3","#ACDDE7","#74CEDF","#EDB574","#406371","#203941","#071216","#102329","#173D46"),
        ["Amber"] = new("#090703","#F6E4C4","#C3AA83","#F3D49A","#FFBB61","#FFDA95","#7C6746","#403322","#100D08","#231D12","#48351F"),
        ["Phosphor"] = new("#030805","#D3E9CB","#95B49A","#B3D8B6","#96DCAB","#D9BD7D","#42684C","#273F30","#0A120B","#122018","#1D412A"),
        ["Console"] = new("#080D10","#DCE8E7","#8A9FA3","#ACD5D8","#7CC5CC","#D9A85E","#42626A","#293B41","#0C1419","#142027","#1A333B")
    };

    private static Brush Texture(string path, double size, Brush ink, double opacity)
    {
        var area = new Rect(0, 0, size, size);
        var drawing = new GeometryDrawing(null, new Pen(ink, 1), Geometry.Parse(path));
        var texture = new DrawingBrush(drawing)
        {
            ViewportUnits = BrushMappingMode.Absolute, ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = area, Viewbox = area, TileMode = TileMode.Tile, Opacity = opacity
        };
        texture.Freeze();
        return texture;
    }

    private void ApplyScheme(StationOptions settings)
    {
        var colors = Displays.GetValueOrDefault(settings.Scheme ?? "") ?? Displays["Endurance"];
        var resources = Application.Current.Resources;
        resources["TechFont"] = new FontFamily(settings.Face switch
        {
            "Lucida Console" => "Lucida Console, Consolas",
            "Courier New" => "Courier New, Consolas",
            "Cascadia Mono" => "Cascadia Mono, Consolas",
            _ => "Consolas"
        });
        resources["TranscriptFont"] = settings.Mono ? resources["TechFont"] : new FontFamily("Segoe UI");
        resources["TranscriptSize"] = (double)Math.Clamp(settings.TypeSize, 12, 21);
        resources["StampVisibility"] = ShowIf(settings.Timestamps);
        void Paint(string token, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            resources[token] = brush;
        }

        Paint("Canvas", colors.Black);
        Paint("ActionInk", colors.Black);
        Paint("Panel", colors.Black);
        Paint("Recessed", colors.Well);
        Paint("Raised", colors.Surface);
        Paint("Ink", colors.Text);
        Paint("Phosphor", colors.Light);
        Paint("Muted", colors.Secondary);
        Paint("Warning", colors.Attention);
        Paint("FrameLine", colors.Rule);
        Paint("Line", colors.Faint);
        Paint("Hover", colors.Surface);
        Paint("ScrollThumb", colors.Rule);
        var accent = AppAccentPalette.Choices.FirstOrDefault(x => x.Name == _preferences.AccentPalette && x.Name != "Console");
        AppAccentPalette.ApplyDisplay(accent ?? new("Console", colors.Active, colors.Selected, colors.Selected, colors.Selected));
        var tint = AppAccentPalette.Current.Accent;
        Paint("Success", settings.SingleAccent ? tint : "#83D6AC");
        Paint("Danger", settings.SingleAccent ? tint : "#E77D79");
        Paint("AgentInk", settings.SingleAccent ? tint : "#B5A1DD");
        Paint("FileInk", settings.SingleAccent ? tint : "#87B4D8");
        if (settings.SingleAccent) Paint("Warning", tint);
        resources["VaultCameraFps"] = settings.VaultCameraFps;
        resources["GpuSaver"] = settings.GpuSaver;
        resources["AllowMotion"] = CanAnimate;
        resources["PickerAnimation"] = CanAnimate ? System.Windows.Controls.Primitives.PopupAnimation.Fade :
            System.Windows.Controls.Primitives.PopupAnimation.None;
        resources["InstrumentMotion"] = settings.Transitions && CanAnimate;
        resources["SingleAccent"] = settings.SingleAccent;
        bool texture = settings.Grid && !SystemParameters.HighContrast;
        var ink = (Brush)resources["Phosphor"];
        resources["CoordinateGrid"] = texture ? Texture("M8,8.5 H9", 18, ink, .24) : Brushes.Transparent;
        resources["Blueprint"] = texture ? Texture("M0,.5 H32 M.5,0 V32 M14,16 H18 M16,14 V18", 32, ink, .085) : Brushes.Transparent;
        resources["BranchGuides"] = texture ? Texture("M8.5,0 V32 M5,16.5 H12", 32, ink, .09) : Brushes.Transparent;
        resources["Hatching"] = texture ? Texture("M0,8 L8,0", 8, ink, .065) : Brushes.Transparent;
        TerminalPaneControl.Configure(settings.ShellSize, settings.Scrollback, settings.Blink && CanAnimate,
            settings.Cursor, colors.Black, colors.Text, AppAccentPalette.Current.Accent);
        if (UsageHost.Content is UsagePane usage) usage.ShowTokenDetails(settings.Details);
        if (_widget?.FindName("MonitorUsage") is System.Windows.Controls.ContentControl { Content: UsagePane floating })
            floating.ShowTokenDetails(settings.Details);
    }
}
