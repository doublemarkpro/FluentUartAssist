using System.Globalization;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record N6705Module(int Channel, string Model, string Options)
{
    public bool Smu => Model is "N6781A" or "N6782A" or "N6784A" or "N6785A" or "N6786A";
    public bool CanSource => Smu || Regex.IsMatch(Model, @"^N67(?:[34][1-6]B|[56][1-6]A|7[3-7]A)$");
    public bool Simultaneous => Smu || Model.StartsWith("N676", StringComparison.Ordinal) ||
        Model is "N6783A-BAT" or "N6783A-MFG" or "N6791A" or "N6792A";
    public bool AutoRange => Smu && (Model != "N6784A" || Options.Contains("SMR", StringComparison.OrdinalIgnoreCase));
    public bool TenMicroamps => Model is "N6781A" or "N6782A" or "N6784A";
    public override string ToString() => $"CH{Channel} · {Model}";
}

public sealed record N6705Output(bool Enabled, double? Voltage, double? Limit)
{
    public bool Editable => Voltage.HasValue && Limit.HasValue;

    public static bool ValidSetpoints(double volts, double amps) =>
        double.IsFinite(volts) && volts >= 0 && double.IsFinite(amps) && amps > 0;

    // The editor is compared with the instrument readback before enabling output.
    // Pad ordinary values, but never round away a smaller limit or an extra digit.
    public static string FormatSetpoint(double? value)
    {
        if (value is not double n || !double.IsFinite(n)) return "";
        var culture = CultureInfo.CurrentCulture;
        string text = n.ToString("0.000######", culture);
        return double.TryParse(text, NumberStyles.Float, culture, out double parsed) && n == parsed
            ? text : n.ToString("G", culture);
    }
}

public sealed partial class N6705 : IDisposable
{
    private readonly N6705Transport _io;
    private readonly Lock _gate = new();
    private bool _disposed;
    public string Model { get; }
    public string Serial { get; }
    public bool LoggerAvailable { get; }
    public IReadOnlyList<N6705Module> Channels { get; }

    public static N6705 Lan(string host, int port = 5025) => new(new N6705Socket(host, port));
    public static string[] FindUsb() => N6705Visa.Find();
    public static N6705 Usb(string resource) => new(new N6705Visa(resource));

    internal N6705(N6705Transport transport)
    {
        _io = transport;
        try
        {
            var id = Ask("*IDN?").Split(',', StringSplitOptions.TrimEntries);
            if (id.Length < 3 || id[1].ToUpperInvariant() is not ("N6705A" or "N6705B" or "N6705C"))
                throw new InvalidDataException("设备未识别为 N6705A/B/C，请核对地址或 USB 资源。");
            Model = id[1].ToUpperInvariant();
            Serial = id[2];
            LoggerAvailable = !Regex.IsMatch(Ask("*OPT?"), @"\b055\b");
            // *RDT? reports the instrument's channel numbers, including gaps between modules.
            var list = new List<N6705Module>();
            foreach (var description in Ask("*RDT?").Trim('"').Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                // Both separators appear in Keysight's A/B and C programming references.
                var m = Regex.Match(description.Trim().Trim('"').ToUpperInvariant(), @"^CHAN(?:NEL)?\s*([1-4])\s*[:,]\s*""?([A-Z0-9_/-]*)""?$");
                if (!m.Success) throw new InvalidDataException("无法识别通道描述。" + description);
                int channel = m.Groups[1].Value[0] - '0';
                string model = m.Groups[2].Value;
                if (model is "" or "0" or "NONE" or "EMPTY" or "N/A") continue;
                if (list.Any(x => x.Channel == channel)) throw new InvalidDataException("仪器返回了重复通道。");
                string options = model == "N6784A" ? Ask($"SYST:CHAN:OPT? (@{channel})").Trim('"') : "";
                list.Add(new(channel, model, options));
            }
            if (list.Count == 0) throw new InvalidDataException("6705 未报告已安装的模块。");
            Channels = list.AsReadOnly();
        }
        catch { Dispose(); throw; }
    }

    private string Ask(string command) => _io.Query(command);
    private void Check(string action)
    {
        string error = Ask("SYST:ERR?");
        if (!int.TryParse(error.Split(',')[0], CultureInfo.InvariantCulture, out int code) || code != 0)
            throw new InvalidOperationException($"{action} · 仪器报告 {error}");
    }
    private double Number(string command)
    {
        if (!double.TryParse(Ask(command), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) || Math.Abs(value) > 1e6)
            throw new InvalidDataException($"仪器返回的数值无效 ({command})。");
        return value;
    }
    private bool Flag(string command) => Ask(command).ToUpperInvariant() switch
    {
        "1" or "+1" or "ON" => true, "0" or "+0" or "OFF" => false,
        _ => throw new InvalidDataException($"仪器返回的状态无效 ({command})。")
    };
    private static string Scalar(double value) => value.ToString("G12", CultureInfo.InvariantCulture);

    private T Access<T>(N6705Module module, Func<string, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Channels.Contains(module)) throw new ArgumentException("通道不属于当前设备。");
            try { return action($"(@{module.Channel})"); }
            catch (IOException) { Dispose(); throw; }
            catch (InvalidDataException) { Dispose(); throw; }
        }
    }

    private static string LimitCommand(N6705Module module) => module.Smu ? "CURR:LIM" : "CURR";

    private N6705Output ReadOutput(N6705Module module, string ch)
    {
        bool on = Flag($"OUTP? {ch}");
        if (!module.CanSource || module.Smu && !Ask($"FUNC? {ch}").StartsWith("VOLT", StringComparison.OrdinalIgnoreCase))
            return new(on, null, null);
        return new(on, Number($"VOLT? {ch}"), Number($"{LimitCommand(module)}? {ch}"));
    }

    public N6705Output Output(N6705Module module) => Access(module, ch => ReadOutput(module, ch));

    public N6705Output Apply(N6705Module module, double volts, double amps) => Access(module, ch =>
    {
        if (!N6705Output.ValidSetpoints(volts, amps))
            throw new ArgumentException("电压须非负，限流须大于零。");
        var current = ReadOutput(module, ch);
        if (!current.Editable || current.Enabled) throw new InvalidOperationException("请先关闭输出，并确认模块处于电压优先模式。");
        string limit = LimitCommand(module);
        foreach (var (command, value, unit) in new[] { ("VOLT", volts, "V"), (limit, amps, "A") })
        {
            double min = Number($"{command}? MIN,{ch}"), max = Number($"{command}? MAX,{ch}");
            if (value < min || value > max) throw new ArgumentException($"超出仪器允许范围 {min:G6}–{max:G6} {unit}。");
        }
        Check("检查设定范围");
        // Reduce current first when moving to a higher voltage / lower current operating region.
        void Set(string cmd, double v)
        {
            _io.Write($"{cmd} {Scalar(v)},{ch}");
            Check("写入 " + cmd);
        }
        if (amps < current.Limit) Set(limit, amps);
        Set("VOLT", volts);
        if (amps >= current.Limit) Set(limit, amps);
        return ReadOutput(module, ch);
    });

    public N6705Output Switch(N6705Module module, bool enable, N6705Output expected, CancellationToken token = default) => Access(module, ch =>
    {
        if (!module.CanSource) throw new InvalidOperationException("该模块仅供测量。");
        if (enable)
        {
            var actual = ReadOutput(module, ch);
            if (actual.Enabled || actual != expected || !(actual.Voltage >= 0 && actual.Limit > 0))
                throw new InvalidOperationException("仪器设定已变化或不可用，请刷新并重新确认。");
            if (!Ask($"VOLT:MODE? {ch}").StartsWith("FIX", StringComparison.OrdinalIgnoreCase) ||
                !module.Smu && !Ask($"CURR:MODE? {ch}").StartsWith("FIX", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请先在仪器上将输出设为固定模式。");
        }
        var coupled = Ask("OUTP:COUP:CHAN?").Trim('(', '@', ')', '"').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (coupled.Any(s => !int.TryParse(s, out int id) || id == module.Channel))
            throw new InvalidOperationException("检测到通道联动或无法确认联动状态，请在仪器上操作输出。");
        Check("检查输出联动");
        token.ThrowIfCancellationRequested();
        _io.Write($"OUTP {(enable ? "ON" : "OFF")},{ch}");
        Check("切换输出");
        var result = ReadOutput(module, ch);
        if (result.Enabled != enable) throw new InvalidOperationException("输出状态与请求不符，请检查仪器保护状态和输出延迟。");
        return result;
    });

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _io.Dispose();
        }
    }
}
