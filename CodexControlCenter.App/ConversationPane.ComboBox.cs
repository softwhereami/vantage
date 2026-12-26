using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexControlCenter.App;

public sealed class ConversationPaneComboBox : ComboBox
{
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Popup") is not Popup popup) return;
        popup.Placement = PlacementMode.Top;
        popup.PlacementTarget = this;
        popup.VerticalOffset = -4;
        popup.PopupAnimation = SystemParameters.ClientAreaAnimation ? PopupAnimation.Fade : PopupAnimation.None;
    }
}
