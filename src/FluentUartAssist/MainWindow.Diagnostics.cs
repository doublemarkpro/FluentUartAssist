using System.Collections.ObjectModel;
using System.Diagnostics;
using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private void ArrangeFrameTools(object sender, SizeChangedEventArgs e)
    {
        bool stacked = e.NewSize.Width < 740;
        Grid.SetRow(FrameHint, stacked ? 1 : 0);
        Grid.SetColumn(FrameHint, stacked ? 0 : 3);
        Grid.SetColumnSpan(FrameHint, stacked ? 7 : 1);
        FrameHint.Margin = new Thickness(0, stacked ? 4 : 0, 0, 0);
    }

    private readonly List<BusFrame> _frames = [];
    private readonly ObservableCollection<BusFrame> _shown = [];
    private readonly Stopwatch _busTime = new();
    private BusStatistics _totals = new();
    private long _requests => _totals.Requests;
    private long _errors => _totals.Bad;
    private long _timeouts => _totals.Count(BusResult.Timeout);
    private bool _refreshingFrames;
    private Guid? _scope;
    private int _kind = -1;

    private void InitializeDiagnostics()
    {
        FrameList.ItemsSource = _shown;
        FrameKind.ItemsSource = new[] { "全部通信", "仅失败", "超时", "CRC / LRC", "从站异常", "协议错误", "连接错误", "写入", "统计报告" };
        FrameKind.SelectedIndex = 0;
        FrameKind.SelectionChanged += (_, _) => { FrameHold.IsChecked = false; RenderFrames(); };
        FrameScope.Click += (_, _) => { FrameHold.IsChecked = false; RenderFrames(); };
        FrameHold.Click += (_, _) => RenderFrames();
        FrameList.ItemClick += (_, _) => FrameHold.IsChecked = true;
        FrameList.IsItemClickEnabled = true;
    }

    private void LogFrame(GroupState g, ModbusRequest command, ModbusClient client, long ms, Exception? failure)
    {
        var frame = BusFrame.Capture(g.Id, g.Group.Name, BusEndpoint, command, client, ms, failure);
        _totals.Add(frame);
        g.Stats.Add(frame);
        if (_frames.Count == 200) _frames.RemoveAt(199);
        _frames.Insert(0, frame);
    }

    private bool Match(BusFrame f) => (!_scope.HasValue || f.GroupId == _scope) && (_kind switch
    {
        1 => f.Result != BusResult.Success,
        2 => f.Result == BusResult.Timeout,
        3 => f.Result is BusResult.Crc or BusResult.Lrc,
        4 => f.Result == BusResult.Exception,
        5 => f.Result == BusResult.Protocol,
        6 => f.Result == BusResult.Transport,
        7 => f.Command.Write,
        _ => true
    });

    private void RenderFrames()
    {
        bool visible = BusViews.SelectedItem == FrameTab;
        FrameView.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible || _refreshingFrames) return;
        Guid? scope = FrameScope.IsChecked == true ? SelectedGroup.Id : null;
        bool changed = _scope != scope || _kind != FrameKind.SelectedIndex;
        if (changed) FrameHold.IsChecked = false;
        if (FrameHold.IsChecked == true) return;
        _kind = FrameKind.SelectedIndex;
        _scope = scope;
        var stats = scope == null ? _totals : SelectedGroup.Stats;
        bool report = _kind == 8;
        var name = scope == null ? "全部组" : SelectedGroup.Group.Name;
        string details = $"{stats.Latency}\n{stats.Breakdown}".Replace("   ·   ", " · ");
        FrameStats.Text = $"{name} · 请求 {stats.Requests} · 失败 {stats.Bad} · 成功率 {stats.SuccessRate:F1}% · {details}";
        FrameList.Visibility = report ? Visibility.Collapsed : Visibility.Visible;
        CopyList.Visibility = FrameList.Visibility;
        Grid.SetColumn(FrameDetail, report ? 0 : 1);
        Grid.SetColumnSpan(FrameDetail, report ? 2 : 1);
        if (report)
        {
            FrameHint.Text = "点击冻结以便查看和复制";
            FrameText.Text = $"全局请求占用估算 { _totals.Busy(_busTime.ElapsedMilliseconds):F1}%   ·   运行 {_busTime.Elapsed.TotalSeconds:F1} 秒\n" +
                "占用包含等待和超时。时延仅计成功请求，P95 取最近 256 次成功样本。\n" +
                (scope == null ? "\n全部请求\n" + _totals.Report() + "\n" : "") +
                string.Concat(_groups.Where(g => scope == null || g.Id == scope).Select(g =>
                    $"\n{g.Group.Name}   ·   {g.Group.Description}   ·   实测周期 {g.ActualPeriod?.ToString() ?? "—"} ms\n{g.Stats.Report()}\n"));
            return;
        }

        _refreshingFrames = true;
        try
        {
            var newest = _frames.Where(Match).ToArray();
            bool same = newest.Length > 0 && _shown.Count > 0 && ReferenceEquals(newest[0], _shown[0]);
            if (changed || !same)
            {
                if (!changed && newest.Length > 1 && _shown.Count > 0 && ReferenceEquals(newest[1], _shown[0]))
                    _shown.Insert(0, newest[0]);
                else
                {
                    _shown.Clear();
                    foreach (var frame in newest) _shown.Add(frame);
                }
            }
            while (_shown.Count > newest.Length) _shown.RemoveAt(_shown.Count - 1);
            FrameHint.Text = $"最近 {_frames.Count} 条中匹配 {_shown.Count} 条   ·   选中冻结";
            if (_shown.Count == 0)
            {
                FrameText.Text = _frames.Count == 0 ? "等待读取或写入。保留最近 200 次通信。" : "最近的通信中没有匹配记录。";
                return;
            }
            if (!same || changed || FrameList.SelectedIndex != 0)
            {
                FrameList.SelectedIndex = 0;
                FrameList.ScrollIntoView(_shown[0]);
                ShowFrame(_shown[0]);
            }
        }
        finally { _refreshingFrames = false; }
    }

    private void SelectFrame(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingFrames || FrameList.SelectedItem is not BusFrame frame) return;
        FrameHold.IsChecked = true;
        ShowFrame(frame);
    }

    private void ShowFrame(BusFrame frame)
    {
        FrameText.Text = frame.Detail();
        FrameScroll.ChangeView(null, 0, null, true);
    }

    private void CopyFrames(object sender, RoutedEventArgs args) => CopyValue(FrameText.Text);
    private void CopyFrameList(object sender, RoutedEventArgs args)
    {
        if (_shown.Count > 0) CopyValue(string.Join("\n\n", _shown.Select(f => f.Detail())));
    }

    private void ClearFrames(object sender, RoutedEventArgs args) { ResetFrames(); UpdateTotals(); RenderFrames(); }

    private void ResetFrames()
    {
        _frames.Clear();
        _shown.Clear();
        _totals = new();
        foreach (var g in _groups) g.Stats = new();
        if (_busTime.IsRunning) _busTime.Restart(); else _busTime.Reset();
        FrameHold.IsChecked = false;
        _kind = -1;
    }
}
