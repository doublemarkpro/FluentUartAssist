using FluentUartAssist.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class WaveTimeSurface : Grid
{
    private readonly InputSystemCursor _horizontal = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

    private bool _movingMarker;

    internal void ShowMarkerCursor(bool active)
    {
        if (active == _movingMarker) return;
        _movingMarker = active;
        ProtectedCursor = active ? _horizontal : null;
    }
}

public sealed partial class LogicHeightGrip : Grid
{
    public LogicHeightGrip() => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
}

public sealed partial class MainWindow
{
    private readonly Dictionary<int, ChannelStyle> _channelStyles = [];
    // Hardware aliases belong to the session, even when a pin is temporarily disabled.
    private readonly Dictionary<int, string> _samplingNames;
    private bool _useSamplingNames;
    private double? _waveSplit;
    private int _resizePin;
    private int _resizeHeight;
    private LogicLaneLayout LogicRows() => new(VisibleLogicPins, ChannelHeight);
    private int DefaultChannelHeight => _logic is { Pending: true } && _visiblePins.Count > 0
        ? Math.Clamp((int)(LogicScroll.ActualHeight / _visiblePins.Count), 57, ChannelStyle.Maximum) : 57;
    private double ChannelHeight(int pin) => _channelStyles.GetValueOrDefault(pin)?.Height ?? DefaultChannelHeight;
    private string ChannelAlias(int pin) => _channelStyles.GetValueOrDefault(pin)?.Name ??
        (_useSamplingNames ? _samplingNames.GetValueOrDefault(pin, "") : "");
    private ChannelStyle StyleOf(int pin) => _channelStyles.TryGetValue(pin, out var style) ? style :
        new(pin, ChannelAlias(pin), Height: DefaultChannelHeight);
    private ChannelStyle[] ProjectChannelStyles() => _logicOrder
        .Where(pin => _channelStyles.ContainsKey(pin) || _useSamplingNames && _samplingNames.ContainsKey(pin))
        .Select(StyleOf).ToArray();
    private SolidColorBrush ChannelBrush(int pin) =>
        StyleOf(pin).Rgb is uint rgb ? new(ColorOf(rgb)) : LogicBrush(pin);

    private readonly Dictionary<int, SolidColorBrush> _channelInk = [];

    private void RefreshChannelInk()
    {
        if (_capture == null) return;
        foreach (var channel in _capture.Channels)
        {
            int pin = channel.Id;
            var color = StyleOf(pin).Rgb is uint rgb
                ? ColorOf(AppearanceOptions.AccentText(rgb, Root.ActualTheme == ElementTheme.Dark))
                : LogicBrush(pin).Color;
            if (_channelInk.TryGetValue(pin, out var brush)) brush.Color = color;
            else _channelInk[pin] = new(color);
        }
    }

    private string ChannelLabel(LogicChannel channel) => ChannelAlias(channel.Id) is { Length: > 0 } name
        ? $"CH{channel.Id} · {name}" : channel.Label;

    private string NamedChannel(LogicChannel channel) => ChannelAlias(channel.Id) is { Length: > 0 } name
        ? name : channel.Name == channel.Id.ToString() ? "" : channel.Name;

    private string ChannelName(LogicChannel channel) => NamedChannel(channel) is { Length: > 0 } name
        ? name : _byPin.TryGetValue(channel.Id, out var group) ? group[0].Bus : "";

    private void RestorePresentation(LogicPresentation? view, bool useSamplingNames)
    {
        _useSamplingNames = useSamplingNames;
        _channelStyles.Clear();
        if (view != null) foreach (var style in view.Channels) _channelStyles.Add(style.Pin, style);
        _channelInk.Clear();
        RefreshChannelInk();
        _waveSplit = view?.Split;
        _listShare = view?.ListShare ?? .6;
        _drawerWidth = view?.DrawerWidth ?? 320;
        _restorePane = null;
        SetWaveExpanded(false);
        _resultsMode = 0;
        ArrangeLogicPanels();
        HidePulse();
        UnpinPulse(this, new());
        _beforeDrag = null;
        _markerHistory.Reset();
        _timeMarks = view?.Markers ?? TimeMarkers.Empty;
        UpdateLogicMeasure();
        LayoutLinked();
    }

    private async void EditLogicChannel(int pin)
    {
        if (_capture is not { } cap || AnalysisBusy || _closed) return;
        var initial = StyleOf(pin);
        var original = cap.Channel(pin);
        var name = new TextBox { Header = "通道名称", Text = initial.Name, MaxLength = 64,
            PlaceholderText = original.Label + "（留空使用原名）" };
        var height = new NumberBox { Header = "高度 (px)", Minimum = ChannelStyle.Minimum, Maximum = ChannelStyle.Maximum,
            Value = initial.Height, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var picker = new ColorPicker { Color = ChannelBrush(pin).Color, IsAlphaEnabled = false, IsHexInputVisible = true,
            IsMoreButtonVisible = true, HorizontalAlignment = HorizontalAlignment.Left };
        var auto = new CheckBox { Content = "颜色跟随主题", IsChecked = initial.Rgb == null };
        picker.ColorChanged += (_, _) => auto.IsChecked = false;
        auto.Click += (_, _) =>
        {
            if (auto.IsChecked != true) return;
            picker.Color = LogicBrush(pin).Color;
            auto.IsChecked = true;
        };
        var line = FormLine(name, height);
        line.ColumnDefinitions[1].Width = new GridLength(107);
        var box = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 16, 0), Children = { line, auto, picker } };
        var dialog = Dialog($"通道 CH{pin}", new ScrollViewer { Content = box, MaxHeight = Math.Max(180, Root.ActualHeight - 205) }, "应用");
        dialog.SecondaryButtonText = "恢复默认";
        dialog.Opened += (_, _) => { name.Focus(FocusState.Programmatic); name.SelectAll(); };
        var result = await dialog.ShowAsync();
        if (_closed || result == ContentDialogResult.None || !ReferenceEquals(cap, _capture)) return;
        if (result == ContentDialogResult.Secondary) _channelStyles.Remove(pin);
        else
        {
            var c = picker.Color;
            uint? rgb = auto.IsChecked == true ? null : (uint)(c.R << 16 | c.G << 8 | c.B);
            int size = double.IsFinite(height.Value) ? (int)Math.Round(height.Value) : initial.Height;
            string alias = string.Concat(name.Text.Where(c => !char.IsControl(c))).Trim();
            _channelStyles[pin] = new(pin, alias, rgb, Math.Clamp(size, ChannelStyle.Minimum, ChannelStyle.Maximum), initial.Flip);
        }
        var edited = _channelStyles.GetValueOrDefault(pin)?.Name ?? "";
        if (pin is >= 0 and < 16 && (edited != initial.Name || _useSamplingNames))
        {
            if (edited.Length == 0) _samplingNames.Remove(pin);
            else _samplingNames[pin] = edited;
            SavePreferences();
        }
        RefreshChannelInk();
        ListLogic(keep: SelectedLogic);
        ScheduleLogicDraw();
    }

    private void AddHeightGrip(Canvas lane, Brush ink)
    {
        var handle = new LogicHeightGrip { Height = 7, Width = Axis, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        handle.Children.Add(new Border { Width = 24, Height = 2, CornerRadius = new CornerRadius(1), Opacity = .35, Background = ink });
        ToolTipService.SetToolTip(handle, "拖动调整本通道高度");
        Shape(lane, handle, 0, lane.Height - handle.Height);
    }

    private void ResizeLogicChannel(double delta)
    {
        int height = Math.Clamp(_resizeHeight + (int)Math.Round(delta), ChannelStyle.Minimum, ChannelStyle.Maximum);
        var previous = StyleOf(_resizePin);
        if (height == previous.Height) return;
        _channelStyles[_resizePin] = previous with { Height = height };
        ScheduleLogicDraw();
    }

    private void InitLogicDivider()
    {
        uint? pointer = null;
        double offset = 0;
        LogicDivider.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(LogicDivider).Properties.IsLeftButtonPressed || !LogicDivider.CapturePointer(e.Pointer)) return;
            pointer = e.Pointer.PointerId;
            offset = e.GetCurrentPoint(LogicDivider).Position.Y;
            e.Handled = true;
        };
        LogicDivider.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            double y = e.GetCurrentPoint(LogicBody).Position.Y - offset;
            _waveSplit = Math.Clamp(y / Math.Max(1, LogicBody.ActualHeight - LogicDivider.Height), .05, .95);
            LayoutLinked();
        };
        LogicDivider.PointerReleased += (_, e) =>
        {
            pointer = null;
            LogicDivider.ReleasePointerCapture(e.Pointer);
        };
        LogicDivider.PointerCaptureLost += (_, _) => pointer = null;
        LogicDivider.DoubleTapped += (_, _) => { _waveSplit = null; LayoutLinked(); };
    }

    private void FitLogicHeight(object sender, RoutedEventArgs args)
    {
        if (_visiblePins.Count == 0) return;
        double space = LogicBody.ActualHeight - LogicDivider.Height;
        double need = ChannelStyle.Minimum * _visiblePins.Count + 1 - LogicScroll.ActualHeight;
        if (need > 0 && LogicDivider.Visibility == Visibility.Visible && space > 0)
        {
            _waveSplit = Math.Min(.95, (LogicBody.RowDefinitions[0].ActualHeight + need) / space);
            LayoutLinked();
            LogicBody.UpdateLayout();
        }
        int size = Math.Clamp((int)Math.Floor(LogicScroll.ActualHeight / _visiblePins.Count), ChannelStyle.Minimum, ChannelStyle.Maximum);
        foreach (int pin in _visiblePins) _channelStyles[pin] = StyleOf(pin) with { Height = size };
        LogicScroll.ChangeView(null, 0, null, true);
        ScheduleLogicDraw();
        if (size * _visiblePins.Count > LogicScroll.ActualHeight)
            Notify("通道已缩到最小高度，可在左侧滚动或通过「通道」隐藏暂时不用的信号。", InfoBarSeverity.Informational);
    }
}
