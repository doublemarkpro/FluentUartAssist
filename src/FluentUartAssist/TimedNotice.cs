using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.CompilerServices;

namespace FluentUartAssist;

internal static class TimedNotice
{
    private static readonly ConditionalWeakTable<InfoBar, DispatcherTimer> Timers = new();

    internal static void Show(InfoBar bar, InfoBarSeverity severity, string message)
    {
        var timer = Timers.GetValue(bar, static target =>
        {
            var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            clock.Tick += (_, _) =>
            {
                clock.Stop();
                target.IsOpen = false;
            };
            target.Unloaded += (_, _) => clock.Stop();
            return clock;
        });
        timer.Stop();
        bar.Severity = severity;
        bar.Message = message;
        bar.IsOpen = true;
        timer.Start();
    }
}
