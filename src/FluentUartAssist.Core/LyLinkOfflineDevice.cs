using System.Globalization;
using System.Text.RegularExpressions;

namespace FluentUartAssist.Core;

public sealed record LyLinkOfflineProgress(string Status, string Message, string Model,
    bool? Busy, bool? Pending, uint? Size, uint? Done)
{
    public bool Idle => Busy == false && Pending == false;
    public string Description => Status + (Message.Length == 0 ? "" : $"  ·  {Message}") +
        (Done is uint n ? $"  ·  {n:N0}" + (Size is uint total ? $" / {total:N0}" : "") + " B" : "");

    internal static LyLinkOfflineProgress Parse(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var markers = Regex.Matches(text, @"(?:^|\s)([a-z_]+)=");
        for (int i = 0; i < markers.Count; i++)
        {
            var m = markers[i];
            int end = i + 1 < markers.Count ? markers[i + 1].Index : text.Length;
            if (!fields.TryAdd(m.Groups[1].Value, text[(m.Index + m.Length)..end].Trim()))
                throw new InvalidDataException("离线进度回复含重复字段。");
        }
        bool? Flag(string key) => fields.GetValueOrDefault(key) switch
        {
            null => null, "0" => false, "1" => true,
            _ => throw new InvalidDataException($"离线进度 {key} 状态无效。")
        };
        uint? Count(string key)
        {
            if (!fields.TryGetValue(key, out var value)) return null;
            if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint n))
                throw new InvalidDataException($"离线进度 {key} 字节数无效。");
            return n;
        }
        if (!fields.TryGetValue("target_status", out string? status) || status.Length == 0)
            throw new InvalidDataException("未收到离线任务状态。");
        return new(status, fields.GetValueOrDefault("target_msg", ""), fields.GetValueOrDefault("target_model", ""),
            Flag("busy"), Flag("pending"), Count("size"), Count("done"));
    }
}

public enum LyLinkOfflineOutcome { Waiting, Completed, Failed, Unknown }

/// <summary>Only a fresh terminal report can conclude the pending submission. A queue ACK is not a result.</summary>
public sealed class LyLinkOfflineRun(LyLinkOfflineProgress previous)
{
    private bool _started;
    public LyLinkOfflineOutcome Outcome { get; private set; } = LyLinkOfflineOutcome.Waiting;
    public LyLinkOfflineOutcome Observe(LyLinkOfflineProgress current)
    {
        if (Outcome != LyLinkOfflineOutcome.Waiting) return Outcome;
        if (current.Busy == true) _started = true;
        if (!current.Idle) return Outcome;
        // A stale "done" can persist through queueing. Seeing pending alone cannot establish a new run.
        if (!_started && previous.Status == current.Status) return Outcome;
        return Outcome = current.Status switch
        {
            "done" when current.Size > 0 && current.Done.HasValue && current.Size != current.Done =>
                LyLinkOfflineOutcome.Unknown,
            "done" => LyLinkOfflineOutcome.Completed,
            "error" or "fail" or "failed" => LyLinkOfflineOutcome.Failed,
            _ => LyLinkOfflineOutcome.Waiting
        };
    }
}

public sealed partial class LyLinkClient
{
    public LyLinkOfflineProgress ReadOfflineProgress() => LyLinkOfflineProgress.Parse(OfflineText(0x62));

    public LyLinkMaintenanceSnapshot ReadLocalOffline(string serial)
    {
        var route = OfflineLocalRoute();
        var snapshot = ReadMaintenance(serial);
        if (route != OfflineLocalRoute()) throw new InvalidOperationException("读取时调试器链路已发生变化。");
        return snapshot;
    }

    internal LyLinkRoute OfflineLocalRoute()
    {
        var radio = ReadWireless();
        var route = LyLinkRoute.From(radio);
        if (route is not { CanSend: true, Mac: null } || radio.Peers.Any(p => p.Connected) || radio.PeerTarget)
            throw new InvalidOperationException("离线任务仅支持本地有线调试器，请断开无线链路后重新核对。");
        return route;
    }

    // Private to the one-shot operation below. Never repeat on lost acknowledgements.
    internal bool QueueOfflineJob() => Read([0x80, 0x61], 3)[2] != 0;
}

/// <summary>A one-shot preview bound to the physical probe and the complete reported job inventory.</summary>
public sealed partial class LyLinkOfflineDevice
{
    private readonly LyLinkClient _client;
    private readonly LyLinkRoute _route;
    private readonly bool? _powered;
    private int _used;
    public LyLinkMaintenanceSnapshot Snapshot { get; }
    public LyLinkOfflineProgress Progress { get; }
    public LyLinkTargetInfo? Target { get; }
    public bool Attempted { get; private set; }

    private LyLinkOfflineDevice(LyLinkClient client, string serial, bool execute, bool hasMeter)
    {
        _client = client;
        _route = client.OfflineLocalRoute();
        Snapshot = client.ReadMaintenance(serial);
        if (string.IsNullOrWhiteSpace(Snapshot.Product) || string.IsNullOrWhiteSpace(Snapshot.Firmware))
            throw new InvalidOperationException("未能读取调试器产品或固件版本。");
        Progress = client.ReadOfflineProgress();
        if (!Progress.Idle)
            throw new InvalidOperationException("调试器仍在执行、排队或未报告完整的空闲状态，请稍后查询。");
        if (hasMeter)
        {
            var meter = client.ReadMeter();
            if (!meter.Present || meter.Tripped) throw new InvalidOperationException("请先核对目标供电和过流保护状态。");
            _powered = meter.Powered;
        }
        if (!execute) return;
        Target = client.ReadTargetInfo();
        if (Target == null || Target.Model == "Cortex-M" || Target.DpId is 0 or uint.MaxValue || Target.CpuId is 0 or uint.MaxValue)
            throw new InvalidOperationException("未能通过 SWD 识别本地目标型号，请核对板卡及接线。");
    }

    public static LyLinkOfflineDevice Prepare(LyLinkClient client, string serial, bool execute, bool hasMeter) =>
        new(client, serial, execute, hasMeter);

    private void CheckCurrent(bool execute)
    {
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new InvalidOperationException("本次确认已使用，请重新核对。");
        if (execute != (Target != null)) throw new InvalidOperationException("请重新确认操作类型。");
        var next = Prepare(_client, Snapshot.Serial, execute, _powered.HasValue);
        if (_route != next._route || _powered != next._powered || Target != next.Target || Progress != next.Progress ||
            Snapshot.Firmware != next.Snapshot.Firmware || Snapshot.Product != next.Snapshot.Product ||
            Snapshot.Compare(next.Snapshot).Count != 0 || _client.OfflineLocalRoute() != _route)
            throw new InvalidOperationException("任务、计数、目标或调试器状态已变化，未提交。请重新核对。");
    }

    // The example publishes no fixed field schema. Allow only explicit, unambiguous name labels.
    // Unknown layouts remain readable. Neither model nor an arbitrary counter is a job identity.
    public static string? TaskName(LyLinkMaintenanceSnapshot snapshot)
    {
        var names = snapshot.Fields.Where(p => Key(p.Key) is
                "jobname" or "taskname" or "projectname" or "job" or "task" or "任务名称" or "任务名" or "工程名称" or "工程名")
            .Select(p => p.Value).Distinct(StringComparer.Ordinal).ToArray();
        return names is [var name] && !string.IsNullOrWhiteSpace(name) &&
            name.ToLowerInvariant() is not ("-" or "none" or "empty" or "null" or "n/a" or "未知" or "无任务") &&
            !name.All(char.IsAsciiDigit) ? name : null;
    }

    private static string Key(string key) => key.Replace("_", "").Replace(" ", "").ToLowerInvariant();
    public bool HasTaskName(string name) => !string.IsNullOrWhiteSpace(name) && name == TaskName(Snapshot);

    public LyLinkOfflineProgress Poll()
    {
        _client.CheckOfflineSerial(Snapshot.Serial);
        if (_client.OfflineLocalRoute() != _route)
            throw new InvalidOperationException("调试器链路发生变化，无法确定本次结果。");
        return _client.ReadOfflineProgress();
    }

    public bool Execute(string confirmedTaskName)
    {
        if (!HasTaskName(confirmedTaskName))
            throw new InvalidOperationException("任务名与设备回读不一致，无法提交。");
        if (Snapshot.Fields.Any(p => Key(p.Key) is "remaining" or "runsleft" or "remainingruns" or "剩余次数" &&
            uint.TryParse(p.Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint n) && n == 0))
            throw new InvalidOperationException("设备显示剩余次数为零，无法提交。");
        CheckCurrent(true);
        Attempted = true;
        return _client.QueueOfflineJob();
    }
}
