namespace FluentUartAssist.Core;

/// <summary>Layout in logical pixels measured inside the serial workspace, including when detached.</summary>
public readonly record struct SerialToolLayout(bool Overlay, double PanelWidth)
{
    private const int MinimumLog = 572, MinimumPanel = 380, Gap = 12;
    public const int SplitWidth = MinimumLog + MinimumPanel + Gap;

    public static SerialToolLayout Arrange(double width, int preferred)
    {
        bool overlay = width < SplitWidth;
        double limit = width - Gap - (overlay ? 162 : MinimumLog);
        return new(overlay, Math.Clamp(preferred, MinimumPanel, Math.Max(MinimumPanel, limit)));
    }

    // Reserve space for the two views and overflow menu. Unpinned buttons need no space.
    public static bool ShowLabels(double width, int pinned) => width >= 250 + 104 * pinned;
}
