using System.Globalization;
using System.Text;

namespace FluentUartAssist.Core;

public enum LyLinkRtosState { Running, Ready, Blocked, Suspended, Deleted, Unknown }
public sealed record LyLinkRtosTask(uint Id, string Name, LyLinkRtosState State, uint Priority, uint StackBytes);
public sealed record LyLinkRtosSnapshot(uint Batch, uint TargetDropped, IReadOnlyList<LyLinkRtosTask> Tasks, long ReceivedMs);
public enum LyLinkRtosGap { None, Sequence, Transport, Invalid, Restart, Unrecorded }
public readonly record struct LyLinkRtosInterval(long Segment, uint Sequence, long StartUs, long EndUs,
    uint TaskId, string Name, LyLinkRtosGap Gap, uint Missing)
{
    public long DurationUs => EndUs - StartUs;
    public bool IsGap => Gap != LyLinkRtosGap.None;
}

/// <summary>One single-core @LY1 stream. A partial packet never changes the displayed snapshot.</summary>
public sealed partial class LyLinkRtos(bool trace = true)
{
    public const int MaxTasks = 256;
    public const int Capacity = 20000;
    readonly byte[] buffer = new byte[160];
    readonly Dictionary<uint, LyLinkRtosTask> candidates = [];
    readonly Queue<LyLinkRtosInterval> history = new(Capacity);
    readonly Dictionary<uint, string> names = [];
    int used;
    bool skip;
    uint expected, batch, dropped;
    uint lastTime, lastSequence, lastTask;
    string lastName = "";
    bool started;
    long elapsed, segment = 1;
    LyLinkRtosGap pendingGap;

    public LyLinkRtosSnapshot? Snapshot { get; private set; }
    public long SnapshotCount { get; private set; }
    public long Incomplete { get; private set; }
    public long Invalid { get; private set; }
    public long DroppedBytes { get; private set; }
    public long CapacityWarnings { get; private set; }
    public bool CapacityExceeded { get; private set; }
    public int Pending => candidates.Count;
    public int Expected => (int)expected;
    public long Total { get; private set; }
    public long Gaps { get; private set; }
    public int Count => history.Count;
    public long Segment => segment;
    public bool IsArchive { get; private set; }

    void AbandonBatch()
    {
        if (expected > 0) Incomplete++;
        expected = 0;
        candidates.Clear();
    }

    public void Discontinuity(uint droppedBytes = 0)
    {
        used = 0;
        skip = true;
        DroppedBytes += droppedBytes;
        AbandonBatch();
        if (started) pendingGap = LyLinkRtosGap.Transport;
    }

    public void Push(ReadOnlySpan<byte> data, long receivedMs)
    {
        if (IsArchive) throw new InvalidOperationException("导入的 Trace 不能追加实时记录。");
        foreach (byte b in data)
        {
            if (b == '\n')
            {
                if (!skip && used > 0)
                {
                    int size = used - (buffer[used - 1] == '\r' ? 1 : 0);
                    var row = buffer.AsSpan(0, size);
                    if (row.Length >= 6 && row.StartsWith("@LY1,"u8))
                    {
                        char kind = (char)row[5];
                        if ((kind is 'B' or 'T' || kind == 'E' && trace) &&
                            (row.ContainsAnyExceptInRange((byte)32, (byte)126) || !Process(Encoding.ASCII.GetString(row), receivedMs)))
                            Reject(kind);
                    }
                }
                used = 0;
                skip = false;
            }
            else if (!skip)
            {
                if (used < buffer.Length) buffer[used++] = b;
                else
                {
                    if (buffer.AsSpan().StartsWith("@LY1,"u8)) Reject((char)buffer[5]);
                    skip = true;
                }
            }
        }
    }

    void Reject(char kind)
    {
        if (kind is 'B' or 'T') AbandonBatch();
        else if (kind == 'E' && trace)
        {
            if (started && pendingGap == LyLinkRtosGap.None) pendingGap = LyLinkRtosGap.Invalid;
        }
        else return;
        Invalid++;
    }

    static bool Number(string text, out uint n) => uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out n);
    static bool ValidName(string name) => name.Length <= 31 && name.All(c => c is >= ' ' and <= '~' and not ',');

    bool Process(string line, long receivedMs)
    {
        var fields = line.Split(',');
        if (fields.Length < 3 || fields[1].Length != 1 || !Number(fields[2], out uint id)) return false;
        switch (fields[1])
        {
            case "B":
                AbandonBatch();
                if (fields.Length != 5 || !Number(fields[3], out var count) || !Number(fields[4], out dropped)) return false;
                CapacityExceeded = count is 0 or > MaxTasks;
                if (CapacityExceeded) { CapacityWarnings++; return true; }
                batch = id;
                expected = count;
                return true;
            case "T":
                if (expected == 0) return true;
                if (fields.Length != 8 || id != batch || !Number(fields[3], out var task) ||
                    !Number(fields[4], out var state) || state > 5 || !Number(fields[5], out var priority) ||
                    !Number(fields[6], out var stack) || !ValidName(fields[7]) ||
                    !candidates.TryAdd(task, new(task, fields[7], (LyLinkRtosState)state, priority, stack))) return false;
                if (candidates.Count == expected)
                {
                    Snapshot = new(batch, dropped, candidates.Values.OrderBy(t => t.Id).ToList().AsReadOnly(), receivedMs);
                    SnapshotCount++;
                    if (!trace)
                    {
                        if (batches.Count == 16) batches.Dequeue();
                        batches.Enqueue(Snapshot);
                    }
                    expected = 0;
                    candidates.Clear();
                    names.Clear();
                    foreach (var row in Snapshot.Tasks) names.Add(row.Id, row.Name);
                    if (lastName.Length == 0) lastName = NameOf(lastTask);
                }
                return true;
            case "E":
                if (fields.Length is not (5 or 7 or 9 or 11)) return false;
                Span<uint> values = stackalloc uint[8];
                // Validate the complete line before applying any of its compressed switches.
                for (int i = 3; i < fields.Length; i++)
                    if (!Number(fields[i], out values[i - 3])) return false;
                uint time = values[0];
                for (int i = 0; i < fields.Length - 3; i += 2)
                {
                    if (i != 0) time = unchecked(time + values[i]);
                    Switch(unchecked(id + (uint)(i / 2)), time, values[i + 1]);
                }
                return true;
            default: return false;
        }
    }

    string NameOf(uint taskId) => names.GetValueOrDefault(taskId, "");

    void Switch(uint sequence, uint timestamp, uint task)
    {
        if (started)
        {
            uint delta = unchecked(timestamp - lastTime);
            uint missing = unchecked(sequence - lastSequence - 1);
            if (delta > int.MaxValue || missing > int.MaxValue)
            {
                // Unknown wall-clock separation. Start a new axis instead of fabricating a duration.
                Add(new(segment, lastSequence, elapsed, elapsed, 0, "", LyLinkRtosGap.Restart, 0));
                segment++;
                elapsed = 0;
                names.Clear();
                AbandonBatch();
            }
            else
            {
                var gap = pendingGap != LyLinkRtosGap.None ? pendingGap : missing > 0 ? LyLinkRtosGap.Sequence : LyLinkRtosGap.None;
                Add(new(segment, lastSequence, elapsed, elapsed + delta,
                    gap == LyLinkRtosGap.None ? lastTask : 0, gap == LyLinkRtosGap.None ? lastName : "", gap, missing));
                elapsed += delta;
            }
        }
        started = true;
        pendingGap = LyLinkRtosGap.None;
        lastSequence = sequence;
        lastTime = timestamp;
        lastTask = task;
        lastName = NameOf(task);
    }

    void Add(LyLinkRtosInterval interval)
    {
        if (history.Count >= Capacity) history.Dequeue();
        history.Enqueue(interval);
        Total++;
        if (interval.IsGap) Gaps++;
    }

    public LyLinkRtosInterval[] Intervals()
    {
        var result = history.ToArray();
        if (names.Count > 0)
        {
            // Trace can arrive before the first snapshot. Only fill unknown names in the current segment.
            for (int i = result.Length - 1; i >= 0 && result[i].Segment == segment; i--)
                if (!result[i].IsGap && result[i].Name.Length == 0)
                    result[i] = result[i] with { Name = NameOf(result[i].TaskId) };
        }
        return result;
    }
}
