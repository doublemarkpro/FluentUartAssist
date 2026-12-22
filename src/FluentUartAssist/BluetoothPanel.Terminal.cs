using System.Text;
using FluentUartAssist.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace FluentUartAssist;

public sealed record BleRow(string Time, string Direction, string Source, string? Key, string Data, string Size, Brush Ink);

public sealed partial class BluetoothPanel
{
    private bool _paused, _exporting;
    private long _nextPaint, _lastEntry = -1;
    private readonly SolidColorBrush _rx = new(), _tx = new();
    private CommandSpec Command => new("蓝牙指令", Draft.Text, _profile.HexSend ? WireFormat.Hex : WireFormat.Text,
        _profile.Ending, _profile.Send);

    private void UpdateColors()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        _tx.Color = dark ? Colors.LightSkyBlue : Colors.RoyalBlue;
        _rx.Color = dark ? Colors.Turquoise : Colors.SeaGreen;
        TxCount.Foreground = _tx;
        RxCount.Foreground = _rx;
    }

    private void ApplyProfile()
    {
        _loading = true;
        RxMode.SelectedItem = RxMode.Items[_profile.HexReceive ? 1 : 0];
        TxMode.SelectedItem = TxMode.Items[_profile.HexSend ? 1 : 0];
        Ending.SelectedIndex = (int)_profile.Ending;
        Target.ItemsSource = _writers.Select(c => $"{BleChannel.ShortId(c.Id)}  ·  0x{c.Handle:X4}").ToArray();
        Target.SelectedIndex = Array.FindIndex(_writers, w => w.Key == _profile.Target);
        SetWriteMode();
        _loading = false;
        _lastEntry = -1;
    }

    private void UpdateEncodingMenus()
    {
        var labels = Charsets.Labels;
        RxEncoding.Visibility = Show(!_profile.HexReceive);
        TxEncoding.Visibility = Show(!_profile.HexSend);
        TxEncoding.IsEnabled = !_sending;
        RxEncodingLabel.Text = labels[(int)_profile.Receive];
        TxEncodingLabel.Text = labels[(int)_profile.Send];
        AutomationProperties.SetName(RxEncoding, "接收文本编码 " + RxEncodingLabel.Text);
        AutomationProperties.SetName(TxEncoding, "发送文本编码 " + TxEncodingLabel.Text);
    }

    private void ChooseEncoding(object sender, RoutedEventArgs args)
    {
        bool receive = ReferenceEquals(sender, RxEncoding);
        var selected = receive ? _profile.Receive : _profile.Send;
        var menu = ButtonMenu.Create();
        var labels = Charsets.Labels;
        foreach (var encoding in Enum.GetValues<Charset>())
        {
            var item = new RadioMenuFlyoutItem { Text = labels[(int)encoding], IsChecked = selected == encoding };
            item.Click += (_, _) =>
            {
                if (_closing || (!receive && _sending)) return;
                _profile = receive ? _profile with { Receive = encoding } : _profile with { Send = encoding };
                ChangeOptions(receive);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt((Button)sender);
    }

    private void ChangeOptions(bool refresh)
    {
        if (_loading || Ending.SelectedIndex < 0) return;
        _profile = _profile with
        {
            HexReceive = RxMode.SelectedItem == RxMode.Items[1], HexSend = TxMode.SelectedItem == TxMode.Items[1],
            Ending = (LineEnding)Ending.SelectedIndex
        };
        if (refresh) _lastEntry = -1;
        Persist();
        UpdateControls();
    }

    private void ChangeFormat()
    {
        if (_loading || TxMode.SelectedItem == null || (TxMode.SelectedItem == TxMode.Items[1]) == _profile.HexSend) return;
        _loading = true;
        try
        {
            var packet = Command.Build();
            if (packet.Error != null) throw new FormatException(packet.Error);
            if (_profile.HexSend)
            {
                string value = _profile.Send.EncodingFor(true).GetString(packet.Bytes);
                if (value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ||
                    !_profile.Send.EncodingFor(true).GetBytes(value).SequenceEqual(packet.Bytes))
                    throw new FormatException("当前字节无法无损显示为文本。");
                if (value.Length > 2 && value.EndsWith("\r\n", StringComparison.Ordinal))
                {
                    value = value[..^2];
                    Ending.SelectedIndex = (int)LineEnding.CrLf;
                }
                else Ending.SelectedIndex = (int)LineEnding.None;
                // A WinUI TextBox normalizes embedded line breaks. Reject a lossy conversion.
                if (value.Contains('\n')) throw new FormatException("包含换行，请保留 HEX 格式。");
                Draft.Text = value;
            }
            else
            {
                Draft.Text = Packet.FormatHex(packet.Bytes);
                Ending.SelectedIndex = (int)LineEnding.None;
            }
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException or EncoderFallbackException)
        {
            Ending.SelectedIndex = (int)_profile.Ending;
            TxMode.SelectedItem = TxMode.Items[_profile.HexSend ? 1 : 0];
            Message("转换失败，原始输入已保留。" + ex.Message);
        }
        finally { _loading = false; }
        ChangeOptions(false);
    }

    private void ValidateDraft()
    {
        if (_loading) return;
        var packet = Command.Build();
        SizeLabel.Text = packet.Error ?? $"{packet.Bytes.Length:N0} B";
        ToolTipService.SetToolTip(SizeLabel, SizeLabel.Text);
        Send.IsEnabled = _sending || (_job == null && Online && Destination != null && packet.Bytes.Length > 0);
        Save.IsEnabled = !_sending && packet.Bytes.Length > 0;
    }

    private void InputKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter ||
            !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)) return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown && Send.IsEnabled) SendClicked(this, new());
    }

    private void SendClicked(object sender, RoutedEventArgs args)
    {
        if (_sending) { _job?.Cancel(); return; }
        if (_link is not { } link || Destination is not { } target || _job != null) return;
        var command = Command;
        var packet = command.Build();
        if (packet.Bytes.Length == 0) { Message(packet.Error ?? "请输入发送内容。"); return; }
        bool repeat = Repeat.IsChecked == true;
        _sending = true;
        _work = RunAsync(async token =>
        {
            var writer = link.Writer(target, _profile.NoResponse, _profile.GapMs, _profile.HexSend ? null : _profile.Send);
            Message(repeat ? $"正在定时发送，间隔 {_profile.RepeatMs} ms。" : "正在写入…");
            if (repeat)
            {
                Remember?.Invoke(command);
                await Transmissions.RepeatAsync(writer, packet.Bytes, _profile.RepeatMs, token);
            }
            else
            {
                await writer.SendAsync(packet.Bytes, token);
                Remember?.Invoke(command);
                Message($"已写入 {packet.Bytes.Length:N0} B。" + (_subscriptions.Count == 0 ? "尚未订阅接收特征。" : ""));
            }
        }, 0);
    }

    private async void OptionsClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            var gap = new NumberBox { Header = "分包间隔 (ms，0–60000)", Minimum = 0, Maximum = 60000, Value = _profile.GapMs };
            var repeat = new NumberBox { Header = "定时发送间隔 (ms，10–3600000)", Minimum = 10, Maximum = 3600000, Value = _profile.RepeatMs };
            var body = new StackPanel { Width = 340, Spacing = 12, Children =
            {
                new TextBlock { Text = $"按当前 ATT MTU 自动分包，每包最多 {BleWriter.PayloadLimit(_link?.Mtu ?? 0)} B。设备需支持分包接收。", TextWrapping = TextWrapping.Wrap },
                gap, repeat
            }};
            if (!await ShowDialogAsync(Dialog("发送设置", body, "应用"))) return;
            if (!double.IsInteger(gap.Value) || !double.IsInteger(repeat.Value)) { Message("间隔须填写整数。"); return; }
            _profile = _profile with { GapMs = (int)gap.Value, RepeatMs = (int)repeat.Value };
            Message($"分包间隔 {_profile.GapMs} ms  ·  定时发送间隔 {_profile.RepeatMs} ms");
            Persist();
            UpdateControls();
        }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async void QuickClicked(object sender, RoutedEventArgs args) => await PickCommand(false);
    private async void HistoryClicked(object sender, RoutedEventArgs args) => await PickCommand(true);
    private async void SaveClicked(object sender, RoutedEventArgs args)
    {
        try { if (SaveCommand != null) await SaveCommand(Command); }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async Task PickCommand(bool history)
    {
        try
        {
            var commands = Library(history).ToArray();
            if (commands.Length == 0) { Message(history ? "本会话还没有发送记录。" : "指令库为空，可保存当前输入。"); return; }
            var list = new ListView
            {
                Width = 395, MaxHeight = 320, SelectionMode = ListViewSelectionMode.Single,
                ItemsSource = commands.Select(c => $"{c.Group}  ·  {c.Name}   {c.Payload[..Math.Min(40, c.Payload.Length)].ReplaceLineEndings(" ")}").ToArray(),
                SelectedIndex = 0
            };
            if (!await ShowDialogAsync(Dialog(history ? "发送历史" : "快捷指令", list, "填入发送区")) || list.SelectedIndex < 0) return;
            var command = commands[list.SelectedIndex];
            bool raw = command.Format == WireFormat.Hex || command.Escapes || command.Check != Checksum.None;
            _loading = true;
            TxMode.SelectedItem = TxMode.Items[raw ? 1 : 0];
            _profile = _profile with { Send = command.Encoding };
            Ending.SelectedIndex = raw ? 0 : (int)command.Ending;
            Draft.Text = raw ? Packet.FormatHex(command.Build().Bytes) : command.Payload;
            _loading = false;
            ChangeOptions(false);
            Message("已填入指令，请核对写入通道后发送。");
        }
        catch (Exception ex) { _loading = false; Message(ex.Message); }
    }

    private void TogglePause(object sender, RoutedEventArgs args)
    {
        _paused = !_paused;
        PauseIcon.Glyph = _paused ? "\uE768" : "\uE769";
        string text = _paused ? "继续显示" : "暂停显示";
        Paused.Visibility = Show(_paused);
        ToolTipService.SetToolTip(Pause, text);
        AutomationProperties.SetName(Pause, text);
    }

    private void ClearLog(object sender, RoutedEventArgs args)
    {
        _log.Clear(resetCounters: true);
        _lastEntry = -1;
        if (_paused) TogglePause(this, new());
        _nextPaint = 0;
        Tick();
    }

    internal void Tick()
    {
        if (_closing || Environment.TickCount64 < _nextPaint) return;
        _nextPaint = Environment.TickCount64 + 150;
        UpdateMtu();
        var state = _log.State;
        if (state.LastId == _lastEntry) return;
        TxCount.Text = $"↗ TX {state.Tx:N0} B";
        RxCount.Text = $"↙ RX {state.Rx:N0} B";
        Total.Text = $"保留 {state.Count:N0} 条" + (state.Count > 500 ? "  ·  显示最近 500 条" : "") +
            (state.Evicted == 0 ? "" : $"  ·  已淘汰 {state.Evicted:N0} 条");
        ToolTipService.SetToolTip(Total, Total.Text);
        Export.IsEnabled = !_exporting && state.Count > 0;
        if (_paused) return;
        var slice = _log.Read(limit: 500);
        _lastEntry = slice.State.LastId;
        var fmt = new BleLogFormatter(_profile.HexReceive ? WireFormat.Hex : WireFormat.Text, _profile.Receive);
        var sources = slice.Entries.Select(r => r.Channel!).Distinct()
            .GroupBy(BleChannel.Label)
            .SelectMany(group => group.Select(key => (Key: key, Name: group.Count() == 1 ? group.Key : $"{group.Key} {key[^4..]}")))
            .ToDictionary(item => item.Key, item => item.Name);
        var items = slice.Entries.Select(r =>
        {
            bool tx = r.Direction == Direction.TX;
            return new BleRow(r.Time.ToString("HH:mm:ss.fff"), tx ? "↗ TX" : "↙ RX", sources[r.Channel!],
                r.Channel, fmt.Format(r), $"{r.Bytes.Length} B", tx ? _tx : _rx);
        }).ToArray();
        LogList.ItemsSource = items;
        Empty.Visibility = Show(items.Length == 0);
        if (items.Length > 0) LogList.ScrollIntoView(items[^1]);
    }

    private async void ExportClicked(object sender, RoutedEventArgs args)
    {
        if (_exporting || _closing) return;
        _exporting = true;
        Export.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = $"BLE-{DateTime.Now:yyyyMMdd-HHmmss}" };
            picker.FileTypeChoices.Add("蓝牙日志（文本与 HEX）", new[] { ".txt" });
            InitializeWithWindow.Initialize(picker, WindowHandle());
            var file = await picker.PickSaveFileAsync();
            if (file == null || _closing) return;
            var snapshot = _log.Read();
            var charset = _profile.Receive;
            string path = file.Path;
            await Task.Run(async () =>
            {
                await using var stream = File.Create(path);
                await BleLogFormatter.ExportAsync(stream, snapshot.Entries, charset);
            });
            Message($"已导出 {snapshot.State.Count:N0} 条记录到 {path}");
        }
        catch (Exception ex) { Message("导出失败。" + ex.Message); }
        finally
        {
            _exporting = false;
            if (!_closing) Export.IsEnabled = _log.State.Count > 0;
        }
    }
}
