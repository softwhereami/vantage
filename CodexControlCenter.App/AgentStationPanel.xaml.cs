using System.Windows;
using System.Windows.Controls;

namespace CodexControlCenter.App;

public partial class AgentStationPanel : UserControl
{
    public AgentStationPanel() => InitializeComponent();
    public event Action<string>? OpenRequested;

    private void Open(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action }) OpenRequested?.Invoke(action);
    }
}
