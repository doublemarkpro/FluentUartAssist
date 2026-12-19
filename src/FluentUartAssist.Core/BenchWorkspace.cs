namespace FluentUartAssist.Core;

// Only explicitly listed connection settings travel with a workspace. No credentials, commands or firmware.
public sealed record BenchConnection(PortOptions Serial, Charset Receive, Charset Send, LineEnding Ending, bool Hex,
    NetworkMode Mode, string Host, int Port, string Bind, int LocalPort, bool Tls, int NetworkFormat, int NetworkEnding);

public sealed record BenchWindow(string Id, int X, int Y, int Width, int Height);

public sealed record BenchWorkspace(BenchConnection Connection, BenchWindow[] Windows, string Active,
    string? Pane, bool Plot, bool IconOnly, int ToolWidth, string? LogFile, BenchAlignment Alignment, bool Link,
    double Start, double End, double Cursor, int Channel, int Format, int Speed,
    string[]? ToolOrder = null, string[]? HiddenTools = null, string? Trace = null)
{
    public void Validate()
    {
        static bool Text(string? s, int length) => s != null && s.Length <= length && !s.Any(char.IsControl);
        var p = Connection;
        if (p?.Serial is not { BaudRate: > 0, DataBits: >= 5 and <= 8 } serial ||
            !Text(serial.PortName, 64) || !Enum.IsDefined(serial.Parity) || !Enum.IsDefined(serial.StopBits) ||
            serial.StopBits == System.IO.Ports.StopBits.None || !Enum.IsDefined(serial.Handshake) ||
            !Enum.IsDefined(p.Receive) || !Enum.IsDefined(p.Send) || !Enum.IsDefined(p.Ending) ||
            !Enum.IsDefined(p.Mode) || !Text(p.Host, 255) || !Text(p.Bind, 64) ||
            p.Port is < 0 or > 65535 || p.LocalPort is < 0 or > 65535 || p.NetworkFormat is < 0 or > 2 ||
            p.NetworkEnding is < 0 or > 3 || !Text(Active, 64) || Pane != null && !Text(Pane, 64) ||
            Windows is not { Length: <= 24 } || Windows.Any(w => w == null || !Text(w.Id, 64) ||
                w.Width is < 1 or > 100000 || w.Height is < 1 or > 100000 ||
                Math.Abs((long)w.X) > 1000000 || Math.Abs((long)w.Y) > 1000000) ||
            Windows.DistinctBy(w => w.Id).Count() != Windows.Length ||
            Format is < 0 or > 2 || Speed is < 0 or > 5 || Channel is < -1 or > 255 ||
            !(End > Start) || !double.IsFinite(End - Start) || !double.IsFinite(Cursor) ||
            Math.Abs(Start) > 1e13 || Math.Abs(End) > 1e13 || Math.Abs(Cursor) > 1e13 ||
            ToolOrder is { Length: > 16 } || HiddenTools is { Length: > 16 } ||
            Alignment == null || ToolWidth is < 380 or > 720)
            throw new InvalidDataException("工程的连接参数、窗口位置或回放范围无效。");
        Alignment.Validate();
    }
}
