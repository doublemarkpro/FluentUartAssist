using System.Buffers.Binary;
using System.Text;

namespace FluentUartAssist.Core;

public enum BusResult { Success, Timeout, Crc, Lrc, Exception, Protocol, Transport, Cancelled }

public sealed record BusFrame(DateTime Time, Guid GroupId, string Group, string Endpoint, ModbusRequest Command,
    byte[] Tx, byte[] Rx, long Duration, BusResult Result, string Error, byte? ExceptionCode)
{
    internal static InvalidDataException InvalidChecksum(BusResult result) =>
        new(result == BusResult.Crc ? "CRC 错误。" : "LRC 错误。") { Data = { [typeof(BusResult)] = result } };

    public static BusFrame Capture(Guid id, string group, string endpoint, ModbusRequest cmd,
        ModbusClient client, long ms, Exception? error)
    {
        var result = error switch
        {
            null => BusResult.Success,
            TimeoutException => BusResult.Timeout,
            DeviceException => BusResult.Exception,
            InvalidDataException ex => ex.Data[typeof(BusResult)] is BusResult kind ? kind : BusResult.Protocol,
            OperationCanceledException => BusResult.Cancelled,
            _ => BusResult.Transport
        };
        return new(DateTime.Now, id, group, endpoint, cmd, client.LastTx.ToArray(), client.LastRx.ToArray(), ms,
            result, error?.Message ?? "", (error as DeviceException)?.Code);
    }

    public string State => Result switch
    {
        BusResult.Success => "成功", BusResult.Timeout => "超时", BusResult.Crc => "CRC 错误", BusResult.Lrc => "LRC 错误",
        BusResult.Exception => $"从站异常 0x{ExceptionCode:X2}", BusResult.Protocol => "协议错误",
        BusResult.Cancelled => "已取消", _ => "连接错误"
    };

    public string Title => $"{Time:HH:mm:ss.fff}    站 {Command.Unit}   FC {Command.Function:X2}    {Duration} ms";
    public string Summary => $"{State}   ·   {Group}";
    private string Operation => Command.Function switch
    {
        1 => "读线圈", 2 => "读离散输入", 3 => "读保持寄存器", 4 => "读输入寄存器",
        5 => "写单线圈", 6 => "写单寄存器", 15 => "写多线圈", 16 => "写多寄存器", 8 => "回送诊断", 17 => "报告服务器 ID",
        22 => "掩码写", 23 => "读写多个寄存器", 43 => "设备标识", _ => "未知功能"
    };

    public string Detail()
    {
        var text = new StringBuilder();
        text.AppendLine($"{Time:yyyy-MM-dd HH:mm:ss.fff}   ·   {Duration} ms   ·   {State}");
        text.AppendLine($"{Endpoint}   ·   {Group}");
        if (Error.Length > 0) text.AppendLine(Error);
        text.AppendLine($"\nTX   {Command.Mode.ToString().ToUpperInvariant()}   ·   {Tx.Length} B");
        text.AppendLine($"站 {Command.Unit}   ·   FC {Command.Function:X2} {Operation}   ·   零基地址 {Command.Address}");
        text.AppendLine((Command.Function is 8 or 17 or 22 or 23 or 43 ? "参数 " : Command.Write ? "写入值 " : "数量 ") + Command.Argument);
        Describe(Tx, false);
        text.AppendLine($"\nRX   ·   {Rx.Length} B");
        Describe(Rx, true);
        return text.ToString().TrimEnd();

        void Describe(byte[] bytes, bool response)
        {
            if (bytes.Length == 0) { text.AppendLine("—"); return; }
            text.AppendLine(Packet.FormatHex(bytes));
            ReadOnlySpan<byte> body;
            if (Command.Mode == ModbusMode.Tcp)
            {
                if (bytes.Length < 6) return;
                text.AppendLine($"事务 {Word(bytes)}   ·   协议 {Word(bytes.AsSpan(2))}   ·   长度 {Word(bytes.AsSpan(4))}");
                body = bytes.AsSpan(6);
            }
            else if (Command.Mode == ModbusMode.Ascii)
            {
                if (bytes.Length < 5 || bytes[0] != ':' || bytes[^2] != '\r' || bytes[^1] != '\n') return;
                string line = Encoding.ASCII.GetString(bytes, 1, bytes.Length - 3);
                byte[] data;
                try { data = Convert.FromHexString(line); } catch (FormatException) { return; }
                text.AppendLine($":{line}   ·   LRC {data[^1]:X2}");
                body = data.AsSpan(0, data.Length - 1);
            }
            else
            {
                if (bytes.Length < 5) return;
                text.AppendLine($"CRC {bytes[^2]:X2} {bytes[^1]:X2} （线序）");
                body = bytes.AsSpan(0, bytes.Length - 2);
            }

            if (!response || body.Length < 2) return;
            text.AppendLine($"站 {body[0]}   ·   FC {body[1]:X2}");
            if (Result != BusResult.Success) return;
            if (Command.Function is 8 or 17 or 43)
                text.AppendLine(ModbusIdentity.Describe(Command.Function, body[(Command.Function == 43 ? 2 : Command.Function == 8 ? 4 : 3)..].ToArray()));
            else if (Command.Function == 22)
                text.AppendLine($"掩码确认   AND 0x{Word(body[4..]):X4}   OR 0x{Word(body[6..]):X4}");
            else if (Command.Write && Command.Function != 23 && body.Length >= 6)
                text.AppendLine($"已确认地址 {Word(body[2..])}   ·   " +
                    (Command.Function is 5 or 6 ? $"值 0x{Word(body[4..]):X4}" : $"数量 {Word(body[4..])}"));
            else if (body.Length >= 3)
                text.AppendLine($"Payload   {body[2]} B\n{Packet.FormatHex(body[3..].ToArray())}");
        }
        static ushort Word(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
    }
}

public sealed class BusStatistics
{
    private readonly long[] _counts = new long[Enum.GetValues<BusResult>().Length];
    private readonly Dictionary<byte, long> _exceptions = [];
    private readonly Queue<long> _times = [];
    private long _successTime;
    private long _totalTime;
    public long Requests { get; private set; }
    public long Count(BusResult kind) => _counts[(int)kind];
    public long Good => Count(BusResult.Success);
    public long Bad => Requests - Good;
    public double SuccessRate => Requests == 0 ? 0 : Good * 100d / Requests;
    public long Peak { get; private set; }
    public double Average => Good == 0 ? 0 : (double)_successTime / Good;
    public long P95 => _times.Count == 0 ? 0 : _times.Order().ElementAt((_times.Count * 95 - 1) / 100);
    public double Busy(long elapsedMs) => elapsedMs <= 0 ? 0 : Math.Min(100, _totalTime * 100d / elapsedMs);

    public void Add(BusFrame frame)
    {
        Requests++;
        _counts[(int)frame.Result]++;
        _totalTime += frame.Duration;
        if (frame.ExceptionCode is byte code) _exceptions[code] = _exceptions.GetValueOrDefault(code) + 1;
        if (frame.Result != BusResult.Success) return;
        _successTime += frame.Duration;
        Peak = Math.Max(Peak, frame.Duration);
        if (_times.Count == 256) _times.Dequeue();
        _times.Enqueue(frame.Duration);
    }

    public string Latency => Good == 0 ? "暂无有效响应" : $"平均 {Average:F1} ms   ·   P95 {P95} ms   ·   最大 {Peak} ms";
    public string Breakdown =>
        $"超时 {Count(BusResult.Timeout)}   ·   CRC {Count(BusResult.Crc)}   ·   LRC {Count(BusResult.Lrc)}   ·   从站异常 {Count(BusResult.Exception)}   ·   协议 {Count(BusResult.Protocol)}   ·   连接 {Count(BusResult.Transport)}   ·   取消 {Count(BusResult.Cancelled)}";
    public string Report() => $"请求 {Requests}   ·   成功 {Good}   ·   失败 {Bad}   ·   成功率 {SuccessRate:F1}%\n{Latency}\n{Breakdown}" +
        string.Concat(_exceptions.OrderBy(x => x.Key).Select(x => $"\n{new DeviceException(x.Key).Message}   × {x.Value}"));
}
