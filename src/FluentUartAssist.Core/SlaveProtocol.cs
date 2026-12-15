using System.Buffers.Binary;

namespace FluentUartAssist.Core;

public sealed record SlaveReply(byte[] Body, int Delay, string Status, byte ExceptionCode = 0, bool Corrupt = false)
{
    public bool Silent => Body.Length == 0;
}

public sealed partial class SlaveStations
{
    // Unit + PDU in both directions. FC17 must apply its write and read under the same lock.
    public SlaveReply Process(byte[] request, bool serial)
    {
        if (request.Length is < 2 or > 254) return new([], 0, "帧长度错误");
        byte unit = request[0], fn = request[1];
        lock (_gate)
        {
            if (serial && unit == 0)
            {
                if (fn is not (5 or 6 or 15 or 16 or 22)) return new([], 0, "忽略非写入广播");
                int written = 0;
                foreach (var target in _stations.Values)
                    if (target.Online && Respond(target, request, serial).ExceptionCode == 0) written++;
                return new([], 0, $"广播写入 {written} 站 · 不应答");
            }
            if (!_stations.TryGetValue(unit, out var station) || !station.Online)
                return new([], 0, "站号不存在或已离线");
            long sequence = ++_requests[unit];
            if (station.DropEvery > 0 && sequence % station.DropEvery == 0) return new([], 0, "模拟间歇离线");
            var reply = Respond(station, request, serial);
            return serial && station.CorruptEvery > 0 && sequence % station.CorruptEvery == 0
                ? reply with { Corrupt = true, Status = reply.Status + " · 模拟校验错误" } : reply;
        }
    }

    private static SlaveReply Respond(SlaveStation station, byte[] b, bool serial)
    {
        byte unit = b[0], fn = b[1];
        int Word(int i) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));
        SlaveReply Error(byte code) => new([unit, (byte)(fn | 0x80), code], station.Delay, new DeviceException(code).Message, code);
        SlaveReply Reply(byte[] body, string message) => new(body, station.Delay, message);
        if (station.ExceptionCode != 0) return Error(station.ExceptionCode);
        if (fn == 8 && serial)
        {
            if (b.Length != 6 || Word(2) != 0) return Error(3);
            return Reply(b[..], "回送诊断");
        }
        if (fn == 17 && serial)
            return b.Length == 2 ? Reply([unit, fn, 2, unit, 255], "报告服务器 ID") : Error(3);
        if (fn == 43)
        {
            if (b.Length != 5 || b[3] is < 1 or > 4) return Error(3);
            if (b[2] != 14) return Error(1);
            if (b[3] == 4 && b[4] > 2) return Error(2);
            int first = b[4] > 2 ? 0 : b[4], end = b[3] == 4 ? first + 1 : 3;
            string[] names = [station.Vendor, station.Product, station.Revision];
            List<byte> data = [unit, fn, 14, b[3], 0x81, 0, 0, (byte)(end - first)];
            for (int i = first; i < end; i++)
            {
                data.Add((byte)i);
                data.Add((byte)names[i].Length);
                data.AddRange(System.Text.Encoding.ASCII.GetBytes(names[i]));
            }
            return Reply(data.ToArray(), "读取设备标识");
        }
        if (fn is not (1 or 2 or 3 or 4 or 5 or 6 or 15 or 16 or 22 or 23)) return Error(1);
        if (b.Length < 6) return Error(3);
        int address = Word(2), arg = Word(4);
        var coils = station.Areas[0];
        var holding = station.Areas[2];
        SlaveReply Read(SlaveArea block, bool bits, string prefix = "")
        {
            int length = bits ? (arg + 7) / 8 : arg * 2;
            byte[] result = new byte[3 + length];
            result[0] = unit;
            result[1] = fn;
            result[2] = (byte)length;
            for (int i = 0; i < arg; i++)
            {
                ushort value = block.Get(address + i);
                if (bits) result[3 + i / 8] |= (byte)(value << (i % 8));
                else BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(3 + i * 2), value);
            }
            return Reply(result, $"{prefix}读 {address} × {arg}");
        }
        switch (fn)
        {
            case 1 or 2 or 3 or 4:
                if (b.Length != 6 || arg < 1 || arg > (fn <= 2 ? 2000 : 125)) return Error(3);
                var block = station.Areas[fn - 1];
                if (!block.Contains(address, arg)) return Error(2);
                return Read(block, fn <= 2);
            case 5 or 6:
                if (b.Length != 6 || fn == 5 && arg is not (0 or 0xff00)) return Error(3);
                var single = fn == 5 ? coils : holding;
                if (!single.Contains(address, 1)) return Error(2);
                single.Set(address, (ushort)(fn == 5 ? arg >> 15 : arg));
                return Reply(b[..], $"写 {address} = {single.Get(address)}");
            case 15 or 16:
                bool bits = fn == 15;
                if (b.Length < 7 || arg < 1 || arg > (bits ? 1968 : 123) ||
                    b[6] != (bits ? (arg + 7) / 8 : arg * 2) || b.Length != 7 + b[6]) return Error(3);
                var dest = bits ? coils : holding;
                if (!dest.Contains(address, arg)) return Error(2);
                for (int i = 0; i < arg; i++)
                    dest.Set(address + i, (ushort)(bits ? (b[7 + i / 8] >> (i % 8)) & 1 : Word(7 + 2 * i)));
                return Reply(b[..6], $"写 {address} × {arg}");
            case 22:
                if (b.Length != 8) return Error(3);
                if (!holding.Contains(address, 1)) return Error(2);
                holding.Set(address, (ushort)((holding.Get(address) & arg) | (Word(6) & ~arg)));
                return Reply(b[..], $"掩码写 {address} = {holding.Get(address)}");
            default: // 0x17, read/write multiple holding registers
                if (b.Length < 11 || arg is < 1 or > 125) return Error(3);
                int start = Word(6), count = Word(8);
                if (count is < 1 or > 121 || b[10] != 2 * count || b.Length != 11 + b[10]) return Error(3);
                if (!holding.Contains(start, count) || !holding.Contains(address, arg)) return Error(2);
                for (int i = 0; i < count; i++) holding.Set(start + i, (ushort)Word(11 + 2 * i));
                return Read(holding, false, $"写 {start} × {count} · ");
        }
    }
}
