using FluentUartAssist.Core;
using Microsoft.UI.Xaml.Controls;

namespace FluentUartAssist;

public sealed partial class MainWindow
{
    private SamplingSettings? _savedSampling;
    private DecoderSettings? _savedDecoders;

    private SamplingSettings? SamplingPreferences()
    {
        if (_samplePins.Count != 16 || _loadingSamples) return _savedSampling;
        var options = new SamplingSettings(_sampleProfile.Channels, _timing.Settings(), EnabledPins().ToArray(),
            CustomLength.Value, CustomUnit.SelectedIndex, SampleVth.Value, SampleRepeatMode.SelectedIndex == 1,
            (int)SampleRepeats.Value, (int)SamplePosition.Value, SampleCombine.SelectedIndex == 1);
        if (options.ValidProfile() != null) _savedSampling = options;
        return _savedSampling;
    }

    private void RestoreSampling()
    {
        if (_savedSampling is not { } options || options.ValidProfile() is not { } profile) return;
        _sampleProfile = profile;
        _timing = AcquisitionTiming.Restore(options.Timing, profile);
        CustomLength.Value = options.CustomLength;
        CustomUnit.SelectedIndex = options.CustomUnit;
        SampleVth.Value = options.Voltage;
        SampleRepeats.Value = options.Repeats;
        SampleRepeatMode.SelectedIndex = options.Repeat ? 1 : 0;
        SamplePosition.Value = options.Position;
        SampleCombine.SelectedIndex = options.Any ? 1 : 0;
    }

    private void RememberDecoders(LogicReport report)
    {
        _savedDecoders = DecoderSettings.From(report, _profileIndex == 2 ? _protocolPath : null);
        SavePreferences();
    }

    private LogicReport RestoreDecoders(LogicCapture capture, LogicReport original)
    {
        // Explicit project settings and file-provided decoder lists take precedence.
        if (_projectBusy || !original.Pending || original.Plan.Buses.Length != 0 ||
            _savedDecoders is not { } options) return original;
        var buses = options.Compatible(capture);
        if (buses.Length == 0) return original;
        FrameSpec? protocol = null;
        try
        {
            if (options.ProtocolFile is { } path) protocol = WirePackage.Read(path);
            else if (options.SessionRule) protocol = SessionProtocol();
        }
        catch (Exception ex)
        {
            Notify("已恢复总线解码器，请重新选择协议规则。" + ex.Message, InfoBarSeverity.Warning);
        }
        try
        {
            var report = options.Prepare(capture, buses, protocol);
            _profileIndex = report.Plan.Protocol != null ? options.ProtocolFile != null ? 2 : 1 :
                report.Field != null ? 3 : 0;
            if (_profileIndex == 2)
            {
                _importedLogic = protocol;
                _protocolPath = options.ProtocolFile;
            }
            return report;
        }
        catch (ArgumentException ex)
        {
            Notify("上次的字段设置无效。" + ex.Message, InfoBarSeverity.Warning);
            return original;
        }
    }
}
