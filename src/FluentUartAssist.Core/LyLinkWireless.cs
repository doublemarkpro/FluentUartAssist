using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkWirelessState : byte { Disabled, Unpaired, Pairing, PairedIdle, Connected }
public enum LyLinkWirelessRole : byte { None, Host, Remote }
public enum LyLinkWirelessAction { Pair, Cancel, Select, Disconnect, Rename, Remove }

public sealed record LyLinkPeer(int Index, string Mac, string Alias, bool Active, bool Connected, bool RandomAddress);

public sealed record LyLinkWireless(LyLinkWirelessState State, LyLinkWirelessRole Role, int? ActiveIndex,
    bool PeerTarget, bool PeerUsb, bool PeerRtt, LyLinkPeer[] Peers);

public sealed partial class LyLinkClient
{
    public string ReadWirelessDiagnostics()
    {
        var r = Read([0x80, 0x65], 3);
        if (r[2] > r.Length - 3) throw new InvalidDataException("无线诊断信息不完整。");
        return Encoding.UTF8.GetString(r, 3, r[2]).TrimEnd('\0').Trim();
    }

    public LyLinkWireless ReadWireless()
    {
        var r = Read([0x80, 0x66, 5], 2);
        if (r.Length < 3 || r[2] != 5) throw new NotSupportedException("此固件不支持无线多设备列表。");
        const int header = 8, stride = 25;
        if (r.Length < header || r.Length < header + stride * r[3])
            throw new InvalidDataException("无线配对列表不完整。");

        var peers = new LyLinkPeer[r[3]];
        var indexes = new HashSet<byte>();
        var addresses = new HashSet<string>();
        for (int i = 0, pos = header; i < peers.Length; i++, pos += stride)
        {
            byte index = r[pos], flags = r[pos + 1];
            string mac = BitConverter.ToString(r, pos + 2, 6).Replace('-', ':');
            if (index == 0xff || !indexes.Add(index) || !addresses.Add(mac))
                throw new InvalidDataException("无线节点编号或地址冲突。");
            var alias = r.AsSpan(pos + 8, 16);
            int end = alias.IndexOf((byte)0);
            string name = Encoding.UTF8.GetString(end >= 0 ? alias[..end] : alias).Trim();
            peers[i] = new(index, mac, name, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
        }

        return new((LyLinkWirelessState)r[5], (LyLinkWirelessRole)r[6], r[4] == 0xff ? null : r[4],
            (r[7] & 1) != 0, (r[7] & 2) != 0, (r[7] & 4) != 0, peers);
    }

    // 0x66/07 takes a byte count, not a character count. Never truncate a UTF-8 character.
    private static byte[] RenamePeer(int index, string? alias)
    {
        string name = alias?.Trim() ?? "";
        if (name.Length == 0 || name.Any(char.IsControl))
            throw new ArgumentException("请输入不含控制字符的无线节点名称。");
        byte[] raw = new UTF8Encoding(false, true).GetBytes(name);
        if (raw.Length > 15) throw new ArgumentException("无线节点名称最多为 15 个 UTF-8 字节。");
        return [0x80, 0x66, 7, (byte)index, (byte)raw.Length, .. raw];
    }

    /// <summary>Refresh the user's snapshot, send one non-forcing action and verify the resulting list.
    /// A selection confirms the active address; the BLE connection may still be pending.</summary>
    public LyLinkWireless ApplyWireless(LyLinkWirelessAction action, LyLinkWireless expected,
        LyLinkPeer? peer = null, string? alias = null)
    {
        bool targeted = action is LyLinkWirelessAction.Select or LyLinkWirelessAction.Rename or LyLinkWirelessAction.Remove;
        if (targeted != (peer != null) || peer != null && !expected.Peers.Contains(peer) ||
            action != LyLinkWirelessAction.Rename && alias != null)
            throw new ArgumentException("请核对操作和所选无线节点。");
        if (!Enum.IsDefined(expected.State) || !Enum.IsDefined(expected.Role) ||
            expected.State == LyLinkWirelessState.Disabled ||
            (expected.State == LyLinkWirelessState.Pairing) != (action == LyLinkWirelessAction.Cancel))
            throw new InvalidOperationException("当前无线状态不允许此操作，请刷新后重试。");

        // Use the address command for selection. Remove and rename only have index-based commands.
        byte[] command = action switch
        {
            LyLinkWirelessAction.Pair when expected.Peers.Length < 8 => [0x80, 0x66, 1],
            LyLinkWirelessAction.Cancel => [0x80, 0x66, 2],
            LyLinkWirelessAction.Select when peer is { Connected: false } &&
                expected.State is LyLinkWirelessState.PairedIdle or LyLinkWirelessState.Connected =>
                [0x80, 0x66, 9, .. Convert.FromHexString(peer.Mac.Replace(":", "")), 0],
            LyLinkWirelessAction.Disconnect when expected.State == LyLinkWirelessState.Connected &&
                expected.Peers.Any(p => p.Index == expected.ActiveIndex && p.Connected) => [0x80, 0x66, 8, 0],
            LyLinkWirelessAction.Rename => RenamePeer(peer!.Index, alias),
            LyLinkWirelessAction.Remove when peer is { Connected: false } &&
                (expected.State != LyLinkWirelessState.Connected || peer.Index != expected.ActiveIndex) =>
                [0x80, 0x66, 6, (byte)peer.Index],
            _ => throw new InvalidOperationException("当前无线节点不允许此操作，请检查连接状态和配对数量。")
        };

        var before = ReadWireless();
        if (before.State != expected.State || before.Role != expected.Role || before.ActiveIndex != expected.ActiveIndex ||
            before.PeerTarget != expected.PeerTarget || before.PeerUsb != expected.PeerUsb || before.PeerRtt != expected.PeerRtt ||
            !before.Peers.SequenceEqual(expected.Peers) || peer != null && !before.Peers.Contains(peer))
            throw new InvalidOperationException("无线节点或连接状态已变化，未发送命令。请刷新后重试。");

        var ack = Read(command, 2);
        var after = ReadWireless();
        bool confirmed = action switch
        {
            LyLinkWirelessAction.Pair => after.State == LyLinkWirelessState.Pairing ||
                after.Peers.Any(p => !before.Peers.Any(previous => previous.Mac == p.Mac)),
            LyLinkWirelessAction.Cancel => after.State != LyLinkWirelessState.Pairing &&
                after.Peers.Select(p => p.Mac).SequenceEqual(before.Peers.Select(p => p.Mac)),
            LyLinkWirelessAction.Select => peer != null && (ack.Length < 4 || ack[3] == peer.Index) &&
                after.ActiveIndex == peer.Index && after.Peers.Any(p => p.Index == peer.Index && p.Mac == peer.Mac),
            LyLinkWirelessAction.Disconnect => after.State != LyLinkWirelessState.Connected && !after.Peers.Any(p => p.Connected),
            LyLinkWirelessAction.Rename => after.Peers.Any(p => p.Index == peer!.Index &&
                p.Mac == peer.Mac && p.Alias == alias!.Trim()),
            LyLinkWirelessAction.Remove => after.Peers.Length == before.Peers.Length - 1 &&
                before.Peers.Where(p => p.Mac != peer!.Mac).All(p => after.Peers.Any(a => a.Mac == p.Mac)),
            _ => false
        };
        if (!confirmed) throw new InvalidOperationException("尚未从调试器确认无线操作结果，请刷新状态。");
        return after;
    }
}
