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
    private sealed class ReorderDrag(Border grip, uint pointer, Grid[] rows, int from, double y, double offset, double pitch, ScrollViewer scroll, Action<int, int> move)
    {
        public readonly Border Grip = grip;
        public readonly ScrollViewer Scroll = scroll;
        public readonly Action<int, int> Move = move;
        public readonly uint Pointer = pointer;
        public readonly Grid[] Rows = rows;
        public readonly int From = from;
        public readonly double Start = y + offset, Pitch = pitch;
        public double Y = y;
        public int To = from;
        public bool Active;
        public readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        public readonly Dictionary<int, TranslateTransform> Shifts = [];
        public TranslateTransform Shift(int index)
        {
            if (Shifts.TryGetValue(index, out var transform)) return transform;
            var shift = new TranslateTransform();
            Rows[index].RenderTransform = shift;
            return Shifts[index] = shift;
        }
    }

    private ReorderDrag? _reorder;

    private void AddReorderGrip(Grid row, Button select, CommandSpec command, int index)
    {
        var grip = (Border)((DataTemplate)Root.Resources["CommandGrip"]).LoadContent();
        ToolTipService.SetToolTip(grip, "拖动排序 · 聚焦指令名称后按 Ctrl+↑/↓ 移动");
        AutomationProperties.SetName(grip, "拖动排序 " + command.Name);
        int column = Grid.GetColumn(select);
        row.ColumnDefinitions.Insert(column, new() { Width = GridLength.Auto });
        Grid.SetColumn(grip, column);
        Grid.SetColumn(select, column + 1);
        row.BorderThickness = new Thickness(1);
        row.CornerRadius = new CornerRadius(5);
        row.Children.Add(grip);
        select.PreviewKeyDown += (_, e) =>
        {
            if (!IsDown(VirtualKey.Control) || e.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
            e.Handled = true;
            if (_reorder != null || e.KeyStatus.WasKeyDown) return;
            int to = index + (e.Key == VirtualKey.Up ? -1 : 1);
            if (to >= 0 && to < Library.Children.Count) MoveShortcut(index, to, true);
        };
        AttachReorder(grip, row, Library, LibraryScroll, (from, to) => MoveShortcut(from, to, false));
    }

    private void AttachReorder(Border grip, Grid row, StackPanel list, ScrollViewer scroll, Action<int, int> move)
    {
        grip.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(scroll);
            if (_reorder != null || !point.Properties.IsLeftButtonPressed || list.Children.Count < 2 ||
                !grip.CapturePointer(e.Pointer)) return;
            _reorder = new(grip, e.Pointer.PointerId, list.Children.Cast<Grid>().ToArray(), list.Children.IndexOf(row),
                point.Position.Y, scroll.VerticalOffset, row.ActualHeight + list.Spacing, scroll, move);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (_reorder is not { } drag || drag.Pointer != e.Pointer.PointerId || drag.Grip != grip) return;
            e.Handled = true;
            MoveGrip(drag, e.GetCurrentPoint(scroll).Position.Y);
        };
        grip.PointerReleased += (_, e) =>
        {
            if (_reorder is not { } drag || drag.Pointer != e.Pointer.PointerId || drag.Grip != grip) return;
            e.Handled = true;
            var position = e.GetCurrentPoint(scroll).Position;
            MoveGrip(drag, position.Y);
            EndReorder(position.X >= 0 && position.X <= scroll.ActualWidth &&
                position.Y >= 0 && position.Y <= scroll.ActualHeight);
        };
        grip.PointerCanceled += CancelGrip;
        grip.PointerCaptureLost += CancelGrip;
    }

    private void CancelGrip(object sender, PointerRoutedEventArgs e)
    {
        if (_reorder is { } drag && ReferenceEquals(sender, drag.Grip) && e.Pointer.PointerId == drag.Pointer)
            EndReorder(false);
    }

    private void MoveGrip(ReorderDrag drag, double y)
    {
        drag.Y = y;
        double delta = y + drag.Scroll.VerticalOffset - drag.Start;
        if (!drag.Active)
        {
            if (Math.Abs(delta) < 4) return;
            drag.Active = true;
            var row = drag.Rows[drag.From];
            Canvas.SetZIndex(row, 1);
            row.Background = Dock.Background;
            row.BorderBrush = AccentChip.Background;
            drag.Timer.Tick += ReorderTick;
            drag.Timer.Start();
        }
        double shift = Math.Clamp(delta, -drag.From * drag.Pitch, (drag.Rows.Length - 1 - drag.From) * drag.Pitch);
        drag.Shift(drag.From).Y = shift;
        int to = drag.From + (int)Math.Round(shift / drag.Pitch, MidpointRounding.AwayFromZero);
        if (drag.To == to) return;
        drag.To = to;
        AnimateSiblings(drag);
    }

    private void ReorderTick(object? sender, object args)
    {
        if (_reorder is not { Active: true } drag || !ReferenceEquals(sender, drag.Timer)) return;
        bool visible = drag.Scroll == PageEditScroll ? _editingRail :
            LibraryPage.Visibility == Visibility.Visible && (_floating.ContainsKey(LibraryPage) ||
                (Dock.Visibility == Visibility.Visible && TerminalLayout.Visibility == Visibility.Visible));
        if (_closed || _exiting || !visible || !drag.Grip.IsLoaded || drag.Rows[drag.From].Parent == null)
        {
            EndReorder(false);
            return;
        }

        const double edge = 36;
        double speed = drag.Y < edge ? drag.Y - edge : Math.Max(0, drag.Y - drag.Scroll.ActualHeight + edge);
        if (speed != 0)
        {
            double offset = Math.Clamp(drag.Scroll.VerticalOffset + Math.Clamp(speed / 2, -16, 16),
                0, drag.Scroll.ScrollableHeight);
            drag.Scroll.ChangeView(null, offset, null, true);
            MoveGrip(drag, drag.Y);
        }

        AnimateSiblings(drag);
    }

    private static void AnimateSiblings(ReorderDrag drag)
    {
        // Keep layout slots fixed while dragging. Only animate siblings between the old and new slots.
        for (int i = 0; i < drag.Rows.Length; i++)
        {
            if (i == drag.From) continue;
            double target = i > drag.From && i <= drag.To ? -drag.Pitch :
                i < drag.From && i >= drag.To ? drag.Pitch : 0;
            if (target == 0 && !drag.Shifts.ContainsKey(i)) continue;
            var transform = drag.Shift(i);
            double current = transform.Y;
            if (current != target)
                transform.Y = Math.Abs(current - target) < 0.5 ? target : current + (target - current) * 0.34;
        }
    }

    private void EndReorder(bool commit)
    {
        if (_reorder is not { } drag) return;
        _reorder = null;
        drag.Timer.Stop();
        drag.Timer.Tick -= ReorderTick;
        drag.Grip.ReleasePointerCaptures();
        if (!drag.Active) return;
        foreach (int index in drag.Shifts.Keys) drag.Rows[index].ClearValue(UIElement.RenderTransformProperty);
        var row = drag.Rows[drag.From];
        row.ClearValue(Panel.BackgroundProperty);
        row.ClearValue(Grid.BorderBrushProperty);
        Canvas.SetZIndex(row, 0);
        if (commit && drag.From != drag.To) drag.Move(drag.From, drag.To);
    }

    private void MoveShortcut(int from, int to, bool keyboard)
    {
        string? group = Groups.SelectedIndex > 0 ? Groups.SelectedItem as string : null;
        var copy = CommandLibrary.Reorder(_commands, group, from, to);
        var selected = CheckedCommands().ToHashSet(ReferenceEqualityComparer.Instance);
        double offset = LibraryScroll.VerticalOffset;
        if (!SaveLibrary(copy, group)) return;
        foreach (var pair in _libraryChecks) pair.Check.IsChecked = selected.Contains(pair.Command);
        CountSelected();
        if (keyboard)
        {
            var row = (Grid)Library.Children[to];
            row.Children.OfType<Button>().First().Focus(FocusState.Keyboard);
            row.StartBringIntoView();
        }
        else LibraryScroll.ChangeView(null, offset, null, true);
    }
}
