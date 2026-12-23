using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    // A temporary view, separate from the bus settings saved in a project.
    private LogicReport? _packetReport;
    private LogicReport? DisplayedLogic => _packetReport ?? _logic;
    private LogicViewport _packetScope;
    private LogicFrame? _priorBusRow;

    private string PacketScope(LogicCapture cap)
    {
        var spec = _packetReport!.Plan.Protocol!;
        var name = spec.Name.Length == 0 ? Packet.FormatHex(spec.Header) : spec.Name;
        return $"智能提取 · {name} · 帧头范围 {cap.Ms(_packetScope.Left):0.###} – {cap.Ms(_packetScope.Right):0.###} ms";
    }

    private void PacketDetailSizeChanged(object sender, SizeChangedEventArgs args) => SizePacketTitle();

    private void SizePacketTitle() => LogicDetailTitle.Visibility =
        ShowFlash(LogicPacketSingle.Visibility != Visibility.Visible || WaveDetail.ActualWidth >= 282);

    private async void ExtractLogicSelection(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || !ReadBounds()) return;
        await ExtractLogicPackets(HasLogicSelection ? new(_a, _b) : CurrentView);
    }

    private async void ExtractLogicRow(object sender, RoutedEventArgs args)
    {
        if (AnalysisBusy || SelectedLogic is not { Bus: "UART" } row) return;
        await ExtractLogicPackets(new(row.Start, row.End), row.Channel);
    }

    private async Task ExtractLogicPackets(LogicViewport scope, int? channel = null)
    {
        if (_capture is not { } capture || _logic is not { } original) return;
        var series = _series;
        var decoded = new LogicViewport(_rangeStart, _rangeEnd);
        var view = CurrentView;
        await LogicWork("提取 UART 报文", async token =>
        {
            var (packets, combined) = await Task.Run(() =>
            {
                var spec = original.Plan.Protocol ?? SessionProtocol();
                var found = LogicPackets.Extract(capture, series, original.Plan, spec, scope, channel, token);
                if (found.Frames.Length == 0) return (found, original);
                var context = LogicPackets.Context(capture, series, original, spec, decoded, view, scope, token);
                return (found, LogicPackets.Highlight(capture, context, found, token));
            }, token);
            token.ThrowIfCancellationRequested();
            if (_closed || _capture != capture || _logic != original) return;
            if (packets.Frames.Length == 0)
            {
                var header = Packet.FormatHex(packets.Plan.Protocol!.Header);
                Notify($"范围内未找到帧头 {header}，请检查 UART 参数和协议规则。", InfoBarSeverity.Informational);
                return;
            }
            if (_packetReport == null) _priorBusRow = SelectedLogic;
            _packetReport = combined;
            _packetScope = scope;
            CancelLogicClick();
            CloseLogicOverlay();
            PresentLogic(combined, focus: packets.Frames[0]);
            if (packets.Frames.Length == 1) LocateLogicFrame();
            else
            {
                long end = Math.Max(scope.Right, packets.Frames.Max(f => f.End));
                SetView((scope.Left + end) / 2d, (end - scope.Left) * 1.05);
            }
        });
    }

    private void DrawPacketTimeline(LogicCapture cap, Brush selected)
    {
        // Coalesce dense packets on the overview instead of creating a visual
        // for every byte or packet in a long acquisition.
        double last = -1;
        var ok = LogicBrush(1);
        var error = LogicBrush(4);
        foreach (var frame in _listed)
        {
            if (frame.Protocol == null) continue;
            double x = Axis + frame.Start * WaveWidth / cap.Count;
            double end = Axis + frame.End * WaveWidth / cap.Count;
            if (end <= last) continue;
            double width = Math.Max(3, end - x);
            Band(LogicMap, frame.Status == "正常" ? ok : error, x, 1, width, 5, .95);
            last = x + width;
        }
        if (SelectedLogic is not { } current) return;
        double start = Axis + current.Start * WaveWidth / cap.Count;
        Band(LogicMap, selected, start, 0, Math.Max(4, (current.End - current.Start) * WaveWidth / cap.Count), 9, 1);
        double left = Math.Max(Axis, LogicX(current.Start));
        Band(LogicRuler, selected, left, 20, Math.Min(Axis + WaveWidth, LogicX(current.End)) - left, 3, .95);
    }

    private void ReturnToBuses(object sender, RoutedEventArgs args)
    {
        if (_packetReport == null || _logic == null) return;
        _packetReport = null;
        CancelLogicClick();
        PresentLogic(_logic);
        int index = _priorBusRow == null ? -1 : Array.IndexOf(_listed, _priorBusRow);
        if (index >= 0)
        {
            _listing = true;
            LogicList.SelectedIndex = index;
            _listing = false;
            LogicList.ScrollIntoView(LogicList.SelectedItem);
            ShowLogicDetail();
        }
        _priorBusRow = null;
    }
}
