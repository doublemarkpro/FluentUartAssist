using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace FluentUartAssist;

internal static class ButtonMenu
{
    // Match the placement of declarative button flyouts. Pointer menus keep their click coordinates.
    public static MenuFlyout Create() => new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
}
