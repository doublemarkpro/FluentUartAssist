using FluentUartAssist.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using VirtualKey = Windows.System.VirtualKey;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private DispatcherQueue _logQueue = null!;
    private DispatcherQueueTimer? _logTimer;
    private long _lastFlush, _unseen;
    private int _queued;
    private bool _reviewing, _towardEnd;
    private int _draftAnchor = -1;
    private double _draftPressX;
    private bool Following => Follow.IsChecked == true && !_reviewing && !HoldingSelection && !_vm.Paused;

    private void InitializeTerminal()
    {
        _logQueue = DispatcherQueue;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated) return;
            _scrolling = false;
            _draftAnchor = -1;
            EndReorder(false);
        };
        _logTimer = _logQueue.CreateTimer();
        _logTimer.IsRepeating = false;
        _logTimer.Tick += (_, _) => DrainLog();
        _vm.Log.DataAvailable += QueueLogRefresh;
        _logScroll = FindScroll(Records);
        Records.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            int delta = e.GetCurrentPoint(Records).Properties.MouseWheelDelta;
            _towardEnd = delta < 0;
            if (delta > 0 && _logScroll is { ScrollableHeight: > 0 }) ReviewHistory();
        }), true);
        Records.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _scrolling = true), true);
        Records.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(EndLogDrag), true);
        Records.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(EndLogDrag), true);
        Records.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(EndLogDrag), true);
        if (_logScroll is { } scroll)
        {
            scroll.ViewChanging += (_, e) =>
            {
                if (!_scrolling) return;
                _towardEnd = e.NextView.VerticalOffset > scroll.VerticalOffset;
                if (e.NextView.VerticalOffset < scroll.VerticalOffset - 2) ReviewHistory();
            };
            scroll.ViewChanged += (_, e) =>
            {
                if (e.IsIntermediate) return;
                if (_reviewing && scroll.VerticalOffset <= 1 && !_scrolling) LoadPreviousRows();
                if (!_towardEnd) return;
                _towardEnd = false;
                if (scroll.ScrollableHeight - scroll.VerticalOffset <= 2 && _reviewing)
                {
                    _reviewing = false;
                    UpdateFollowState();
                }
            };
            if (scroll.Content is FrameworkElement content)
                content.SizeChanged += (_, _) => ScrollToLatest();
        }
        Draft.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(DraftPressed), true);
        Draft.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(DraftReleased), true);
        Draft.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => _draftAnchor = -1), true);
    }

    // Runs on the serial worker. Keep at most one wake-up pending per window, never wait for XAML.
    private void QueueLogRefresh()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        if (!_logQueue.TryEnqueue(() =>
        {
            if (_closed || _exiting) return;
            long wait = 16 - (Environment.TickCount64 - _lastFlush);
            if (wait <= 0) DrainLog();
            else
            {
                _logTimer!.Interval = TimeSpan.FromMilliseconds(wait);
                _logTimer.Start();
            }
        })) Volatile.Write(ref _queued, 0);
    }

    private void DrainLog()
    {
        Volatile.Write(ref _queued, 0);
        if (!_closed && !_exiting) FlushTerminal();
    }

    private void FlushTerminal()
    {
        if (_scrolling || _vm.Paused || TerminalLayout.Visibility != Visibility.Visible ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        // Only a live pointer drag defers appending. A completed selection can coexist with new output.
        if (_vm.Refresh() is not { } change) return;
        _lastFlush = Environment.TickCount64;
        if (!Following) _unseen += change.Added.Count(f => f.Text.Length != 0);
        RenderLog(_vm.Project(change, Following && SearchBar.Visibility != Visibility.Visible));
        ScrollToLatest();
        RenderStatus();
    }

    private void EndLogDrag(object sender, PointerRoutedEventArgs args)
    {
        _scrolling = false;
        if (_reviewing && _logScroll is { VerticalOffset: <= 1 }) LoadPreviousRows();
        QueueLogRefresh();
        ScrollToLatest();
    }

    private void ExpandLogHistory()
    {
        if (_vm.ScreenOffset > 0) RenderLog(_vm.ExpandScreen(), true);
    }

    private void LoadPreviousRows()
    {
        if (_vm.ScreenOffset == 0 || HoldingSelection) return;
        int offset = _vm.ScreenOffset;
        ExpandLogHistory();
        Records.Document.GetRange(offset, offset).ScrollIntoView(PointOptions.Start);
    }

    private void ReviewHistory()
    {
        _reviewing = true;
        UpdateFollowState();
    }

    private void UpdateFollowState()
    {
        if (Following) _unseen = 0;
        JumpLive.Visibility = !Following && !_vm.Paused && _vm.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        JumpText.Text = _unseen == 0 ? "最新" : $"最新 +{Math.Min(9999, _unseen)}";
    }

    // Sending is an explicit return to the live exchange, unless the user disabled following.
    private void FollowManualSend()
    {
        if (_closed || _exiting || _vm.Paused || Follow.IsChecked != true) return;
        ResumeFollowing();
    }

    private void CheckLogPosition()
    {
        // RichEdit can publish the new extent after the queued append has already scrolled.
        // Recheck after layout, including a final isolated response with no subsequent data.
        if (!Following || _scrolling || TerminalLayout.Visibility != Visibility.Visible) return;
        if (_logScroll is { } scroll && scroll.ScrollableHeight - scroll.VerticalOffset > 0.5)
            ScrollToLatest();
    }

    private void ScrollToLatest()
    {
        if (_scrollPending || _closed || _vm.Length == 0 || !Following || _scrolling) return;
        _scrollPending = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _scrollPending = false;
            if (_closed || _vm.Length == 0 || _scrolling || !Following ||
                TerminalLayout.Visibility != Visibility.Visible) return;
            if (_logScroll is { } scroll)
            {
                if (scroll.ScrollableHeight - scroll.VerticalOffset > 0.5)
                    scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            }
            else Records.Document.GetRange(_vm.ScreenLength, _vm.ScreenLength).ScrollIntoView(PointOptions.None);
        });
    }

    private void JumpToLatest(object sender, RoutedEventArgs args) => ResumeFollowing();

    private void ResumeFollowing()
    {
        _scrolling = _reviewing = _towardEnd = false;
        Follow.IsChecked = true;
        if (HoldingSelection) Records.Document.Selection.SetRange(_vm.ScreenLength, _vm.ScreenLength);
        _selectedText = false;
        FlushTerminal();
        ScrollToLatest();
        RenderStatus();
    }

    private void FollowChanged(object sender, RoutedEventArgs args)
    {
        if (Follow.IsChecked == true) ResumeFollowing();
        else UpdateFollowState();
    }

    private void LogLayoutChanged(object sender, RoutedEventArgs args)
    {
        var layout = ReferenceEquals(sender, GroupedLayout) ? LogLayout.Grouped : LogLayout.Compact;
        if (_style.Layout == layout)
        {
            ((ToggleButton)sender).IsChecked = true;
            return;
        }
        _style = _style with { Layout = layout };
        Reformat();
        SavePreferences();
    }

    private void DraftPressed(object sender, PointerRoutedEventArgs args)
    {
        _draftAnchor = -1;
        var p = args.GetCurrentPoint(Draft);
        if (!p.Properties.IsLeftButtonPressed || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            IsDown(VirtualKey.Shift) || Draft.Text.Length == 0) return;
        _draftAnchor = Draft.SelectionStart;
        _draftPressX = p.Position.X;
    }

    private void DraftReleased(object sender, PointerRoutedEventArgs args)
    {
        int anchor = _draftAnchor;
        _draftAnchor = -1;
        int length = Draft.Text.Length;
        if (anchor < 0 || anchor >= length || Draft.SelectionStart != anchor ||
            Draft.SelectionLength == length - anchor) return;
        var point = args.GetCurrentPoint(Draft).Position;
        if (point.X - _draftPressX < 4) return;
        // WinUI can report an empty selection when a drag ends in the blank part of the last line.
        // Character rectangles are relative to the text area, excluding the TextBox margins.
        var end = Draft.GetRectFromCharacterIndex(length - 1, true);
        double x = point.X - Draft.Padding.Left - Draft.BorderThickness.Left;
        double y = point.Y - Draft.Padding.Top - Draft.BorderThickness.Top;
        if (x >= end.X && (end.Y == 0 || y >= end.Y - 4 && y <= end.Bottom + 4))
            Draft.Select(anchor, length - anchor);
    }
}
