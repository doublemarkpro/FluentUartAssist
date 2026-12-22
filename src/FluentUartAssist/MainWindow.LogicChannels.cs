using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private readonly Dictionary<int, Canvas> _logicLanes = [];
    private ChannelDrag? _channelMove;

    private sealed class ChannelDrag(LogicChannelMove move, double y, double offset)
    {
        public readonly LogicChannelMove Move = move;
        public int From => Move.From;
        public readonly double Start = y + offset;
        public double Y = y;
        public bool Active;
        public readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        public readonly Dictionary<int, double> Positions = [];
    }

    private void DrawChannelHeader(Canvas lane, LogicChannel channel, Brush ink)
    {
        int pin = channel.Id;
        var name = ChannelName(channel);
        double top = Math.Floor((lane.Height - (name.Length == 0 ? 20 : 38)) / 2);
        var row = new Grid { Width = Axis - 13, Height = 20 };
        var title = new TextBlock
        {
            Text = (StyleOf(pin).Flip ? "¬CH" : "CH") + pin, Foreground = _channelInk[pin],
            FontFamily = new FontFamily("Consolas,Microsoft YaHei UI"), FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left
        };
        row.Children.Add(title);
        if (_visiblePins.Count > 1)
        {
            var grip = (Border)((DataTemplate)Root.Resources["CommandGrip"]).LoadContent();
            grip.HorizontalAlignment = HorizontalAlignment.Right;
            grip.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(grip, "调整通道顺序 " + ChannelLabel(channel));
            ToolTipService.SetToolTip(grip, "上下拖动通道名称或手柄调整顺序，Esc 取消");
            row.Children.Add(grip);
        }
        Shape(lane, row, 10, top);
        if (name.Length != 0) Mark(lane, name, 10, top + 20, Axis - 12, ink);
    }

    private void BeginChannelMove(int from, double y)
    {
        _dragLogic = LogicDrag.Channel;
        _channelMove = new(new(_logicOrder, _visiblePins, from, ChannelHeight), y, LogicScroll.VerticalOffset);
    }

    private void CancelChannelKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape) return;
        if (_dragLogic == LogicDrag.Flag)
        {
            CancelMarkerDrag();
            LogicFlags.ReleasePointerCaptures();
            LogicPlot.ReleasePointerCaptures();
            LinkedChart.ReleasePointerCaptures();
            args.Handled = true;
            return;
        }
        if (_dragLogic == LogicDrag.Height)
        {
            ResizeLogicChannel(0);
            _dragLogic = LogicDrag.None;
            LogicPlot.ReleasePointerCaptures();
            args.Handled = true;
            return;
        }
        if (_channelMove == null) return;
        EndChannelMove(false);
        args.Handled = true;
    }

    private void MoveChannel(double y)
    {
        if (_channelMove is not { } drag) return;
        drag.Y = y;
        double delta = y + LogicScroll.VerticalOffset - drag.Start;
        if (!drag.Active)
        {
            if (Math.Abs(delta) < 4 || _visiblePins.Count < 2) return;
            CancelLogicClick();
            drag.Active = true;
            drag.Timer.Tick += ChannelMoveTick;
            drag.Timer.Start();
        }
        drag.Move.Update(delta);
        ArrangeChannelMove(drag);
    }

    private void ChannelMoveTick(object? sender, object args)
    {
        if (_channelMove is not { Active: true } drag || !ReferenceEquals(sender, drag.Timer)) return;
        if (_closed || _exiting || LogicLayout.Visibility != Visibility.Visible)
        {
            EndChannelMove(false);
            return;
        }
        double edge = Math.Min(32, LogicScroll.ActualHeight / 4);
        double speed = drag.Y < edge ? drag.Y - edge : Math.Max(0, drag.Y - LogicScroll.ActualHeight + edge);
        if (speed != 0)
        {
            double offset = Math.Clamp(LogicScroll.VerticalOffset + Math.Clamp(speed / 2, -15, 15), 0, LogicScroll.ScrollableHeight);
            if (offset != LogicScroll.VerticalOffset) LogicScroll.ChangeView(null, offset, null, true);
        }
        MoveChannel(drag.Y);
    }

    // Move labels, annotations and the actual signal together. Keep the ruler,
    // time cursors and the linked N6705 chart stationary.
    private void ArrangeChannelMove(ChannelDrag drag)
    {
        foreach (var (index, lane) in _logicLanes)
        {
            double target = drag.Move.Position(index);
            if (index == drag.From)
            {
                if (Canvas.GetZIndex(lane) != 1)
                {
                    Canvas.SetZIndex(lane, 1);
                    lane.Background = ((Panel)VisualTreeHelper.GetParent(LogicScroll)).Background;
                    var accent = ChannelBrush(VisibleLogicPins.ElementAt(index));
                    Band(lane, accent, 0, 0, lane.Width, lane.Height, .08);
                    Band(lane, accent, 0, 0, 3, lane.Height, 1);
                    Band(lane, accent, 0, 0, lane.Width, 1, .7);
                    Band(lane, accent, 0, lane.Height - 1, lane.Width, 1, .7);
                }
                Canvas.SetTop(lane, target);
            }
            else
            {
                double previous = drag.Positions.GetValueOrDefault(index, Canvas.GetTop(lane));
                double y = Math.Abs(previous - target) < .5 ? target : previous + (target - previous) * .36;
                drag.Positions[index] = y;
                Canvas.SetTop(lane, y);
            }
        }
    }

    private void EndChannelMove(bool commit)
    {
        if (_channelMove is not { } drag) return;
        _channelMove = null;
        _dragLogic = LogicDrag.None;
        drag.Timer.Stop();
        drag.Timer.Tick -= ChannelMoveTick;
        LogicPlot.ReleasePointerCaptures();
        if (!drag.Active) return;
        if (commit && drag.From != drag.Move.To) _logicOrder = drag.Move.Result();
        ScheduleLogicDraw();
    }
}
