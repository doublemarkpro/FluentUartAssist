namespace FluentUartAssist.Core;

public sealed partial class LyLinkClient
{
    /// <summary>Explicit reset only. Never clear existing UART or RTT records.</summary>
    public void ResetTarget() => Read([0x80, 0x69, 0], 2);
}

public sealed record LyLinkSectorResult(int Index, int Address, int CheckedBytes, int RetainedBytes);

public enum LyLinkFlashPhase { Prepare, Erase, Program, Verify, Complete }

public sealed record LyLinkFlashProgress(LyLinkFlashPhase Phase, int Address, int Sector,
    int Percent, int VerifiedBytes, string Message);

internal interface ILyLinkFlashTarget : IDisposable
{
    string Identify();
    void CheckProtection(IReadOnlyList<LyLinkFlashSector> sectors);
    void Begin();
    void Erase(LyLinkFlashSector sector);
    void Program(int address, byte[] data, CancellationToken token);
    void Read(int address, Span<byte> buffer, CancellationToken token);
    void Finish();
}

/// <summary>A single operation bound to a private copy of the preview and an identified board.
/// Opening a session never authorizes erasing. Run must be called after user confirmation.</summary>
public sealed class LyLinkFlashSession : IDisposable
{
    private readonly ILyLinkFlashTarget _target;
    private readonly LyLinkFlashPlan _plan;
    private readonly bool _verifyOnly;
    private readonly string _identity;
    private int _consumed;
    private bool _disposed, _completed;
    private readonly List<LyLinkSectorResult> _results = [];
    public IReadOnlyList<LyLinkSectorResult> Results => _results.AsReadOnly();

    public void CheckCompletedTarget(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_completed || _verifyOnly || _results.Count != _plan.Sectors.Length)
            throw new InvalidOperationException("整片烧录任务尚未通过全部校验。");
        CheckTarget(token);
    }
    public bool HaltRequested { get; private set; }
    public bool EraseRequested { get; private set; }

    internal LyLinkFlashSession(LyLinkFlashPlan plan, ILyLinkFlashTarget target, bool verifyOnly)
    {
        _target = target;
        _verifyOnly = verifyOnly;
        try
        {
            _plan = plan.Image.Plan(plan.Chip);
            if (!_plan.Sectors.SequenceEqual(plan.Sectors))
                throw new InvalidDataException("预览与实际擦除范围不一致。");
            _identity = target.Identify();
            if (string.IsNullOrWhiteSpace(_identity)) throw new InvalidDataException("无法确认芯片身份。");
            if (!verifyOnly) target.CheckProtection(_plan.Sectors);
        }
        catch { target.Dispose(); throw; }
    }

    public static LyLinkFlashSession Open(LyLinkFlashPlan plan, bool verifyOnly, LyLinkDapUsb usb,
        LyLinkTargetInfo info, int frequency, Action checkLink, CancellationToken token)
    {
        var hardware = new Hardware(plan.Chip, usb, info, frequency, checkLink, token);
        return new(plan, hardware, verifyOnly);
    }

    public static LyLinkFlashSession Simulate(LyLinkFlashPlan plan, LyLinkSimFlash memory, bool verifyOnly)
    {
        if (memory.Chip != plan.Chip) throw new InvalidOperationException("模拟器型号与镜像不一致。");
        return new(plan, memory, verifyOnly);
    }

    private void CheckTarget(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_target.Identify() != _identity)
            throw new InvalidOperationException("芯片身份已变化，停止操作。");
        token.ThrowIfCancellationRequested();
    }

    public void Run(CancellationToken token, Action<LyLinkFlashProgress> report)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(report);
        if (Interlocked.Exchange(ref _consumed, 1) != 0) throw new InvalidOperationException("任务已执行，请重新确认。");
        if (_verifyOnly)
        {
            VerifyImage(token, report);
            return;
        }

        int total = _plan.EraseBytes, done = 0, verified = 0;
        CheckTarget(token);
        _target.CheckProtection(_plan.Sectors);
        token.ThrowIfCancellationRequested();
        HaltRequested = true;
        _target.Begin();

        // Complete and compare one page at a time so a failure leaves later pages untouched.
        foreach (var s in _plan.Sectors)
        {
            CheckTarget(token);
            void Report(LyLinkFlashPhase phase, int offset, double fraction, string message)
            {
                int percent = Math.Min(99, (int)(100 * (done + fraction * s.Size) / total));
                report(new(phase, s.Address + offset, s.Index, percent, verified, message));
            }

            var expected = new byte[s.Size];
            Report(LyLinkFlashPhase.Prepare, 0, 0, "正在读取并保留原始数据");
            _target.Read(s.Address, expected, token);
            foreach (var block in _plan.Image.Blocks)
            {
                int start = Math.Max(block.Address, s.Address), end = Math.Min(block.End, s.End);
                if (start >= end) continue;
                var data = block.Data.AsSpan(start - block.Address, end - start);
                var slice = expected.AsSpan(start - s.Address, data.Length);
                data.CopyTo(slice);
            }

            CheckTarget(token);
            Report(LyLinkFlashPhase.Erase, 0, .10, "正在擦除");
            token.ThrowIfCancellationRequested();
            EraseRequested = true;
            _target.Erase(s);
            // A user cancellation takes effect at the next sector boundary. Once erased,
            // restore and verify this sector first, including all data outside the image.
            // Transport, protection and controller errors still stop immediately.
            for (int offset = 0; offset < s.Size; offset += 256)
            {
                int n = Math.Min(256, s.Size - offset);
                Report(LyLinkFlashPhase.Program, offset, .20 + .65 * offset / s.Size, "正在写入");
                var chunk = expected.AsSpan(offset, n);
                if (chunk.ContainsAnyExcept((byte)0xff))
                    _target.Program(s.Address + offset, chunk.ToArray(), CancellationToken.None);
            }
            CheckTarget(CancellationToken.None);
            var buffer = new byte[1024];
            for (int offset = 0; offset < s.Size; offset += buffer.Length)
            {
                int n = Math.Min(buffer.Length, s.Size - offset);
                Report(LyLinkFlashPhase.Verify, offset, .85 + .15 * offset / s.Size, "正在回读校验");
                _target.Read(s.Address + offset, buffer.AsSpan(0, n), CancellationToken.None);
                Compare(expected.AsSpan(offset, n), buffer.AsSpan(0, n), s.Address + offset);
            }
            _results.Add(new(s.Index, s.Address, s.Size, s.Size - _plan.Image.Blocks.Sum(b =>
                Math.Max(0, Math.Min(b.End, s.End) - Math.Max(b.Address, s.Address)))));
            verified += s.Size;
            done += s.Size;
            Report(LyLinkFlashPhase.Verify, 0, 0, "校验通过");
        }
        CheckTarget(CancellationToken.None);
        _target.Finish();
        _completed = true;
        report(new(LyLinkFlashPhase.Complete, _plan.Sectors[^1].End - 1, _plan.Sectors[^1].Index,
            100, verified, "写入完成，整区回读一致"));
    }

    // Read only the words covering file data, including unaligned BIN ends. Never arm the
    // controller. A sparse image may occupy just a few words in a 128 KiB erase unit.
    private void VerifyImage(CancellationToken token, Action<LyLinkFlashProgress> report)
    {
        int total = _plan.DataBytes, verified = 0, blockIndex = 0;
        var buffer = new byte[1024];
        var blocks = _plan.Image.Blocks;
        foreach (var sector in _plan.Sectors)
        {
            CheckTarget(token);
            int prior = verified;
            while (blockIndex < blocks.Length && blocks[blockIndex].Address < sector.End)
            {
                var block = blocks[blockIndex];
                int cursor = Math.Max(block.Address, sector.Address);
                int end = Math.Min(block.End, sector.End);
                while (cursor < end)
                {
                    int aligned = cursor & ~3, skip = cursor - aligned;
                    int count = Math.Min(end - cursor, buffer.Length - skip);
                    int length = (skip + count + 3) & ~3;
                    report(new(LyLinkFlashPhase.Verify, cursor, sector.Index, 100 * verified / total,
                        verified, "正在比对镜像数据"));
                    token.ThrowIfCancellationRequested();
                    _target.Read(aligned, buffer.AsSpan(0, length), token);
                    Compare(block.Data.AsSpan(cursor - block.Address, count), buffer.AsSpan(skip, count), cursor);
                    cursor += count;
                    verified += count;
                }
                if (block.End > sector.End) break;
                blockIndex++;
            }
            _results.Add(new(sector.Index, sector.Address, verified - prior, 0));
        }
        CheckTarget(token);
        if (verified != total) throw new InvalidDataException("回读范围未覆盖全部镜像数据。");
        report(new(LyLinkFlashPhase.Complete, blocks[^1].End - 1, _plan.Sectors[^1].Index,
            100, verified, "镜像数据全部一致"));
    }

    private static void Compare(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, int address)
    {
        int same = expected.CommonPrefixLength(actual);
        if (same < expected.Length)
            throw new InvalidDataException($"校验失败 · 0x{address + same:X8} 应为 {expected[same]:X2}，读到 {actual[same]:X2}。");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _target.Dispose();
    }

    private sealed class Hardware : ILyLinkFlashTarget
    {
        private readonly LyLinkSwd _swd;
        private readonly LyLinkSwd.FlashBus _bus;
        private readonly LyLinkStmFlash _controller;
        private readonly Action _check;
        private long _next;
        private bool _lost;
        private string? _uid;

        public Hardware(LyLinkFlashChip chip, LyLinkDapUsb usb, LyLinkTargetInfo info, int frequency,
            Action checkLink, CancellationToken token)
        {
            _check = checkLink;
            _swd = new(usb.Exchange, usb.PacketSize);
            _bus = new(_swd, chip, () => Guard(false));
            _controller = new(_bus, chip);
            try
            {
                Guard(true);
                _swd.Attach(info, frequency, token);
            }
            catch { _swd.Dispose(); throw; }
        }

        private void Guard(bool force)
        {
            if (_lost) throw new IOException("调试链路已失效。");
            if (!force && Environment.TickCount64 < _next) return;
            try { _check(); }
            catch { _lost = true; _bus.Armed = false; throw; }
            _next = Environment.TickCount64 + 250;
        }

        public string Identify()
        {
            Guard(true);
            try
            {
                string uid = _controller.Identify();
                if (_uid != null && _uid != uid)
                    throw new IOException("目标已更换，停止后续命令。");
                return _uid = uid;
            }
            catch { _lost = true; _bus.Armed = false; throw; }
        }

        public void CheckProtection(IReadOnlyList<LyLinkFlashSector> sectors) => _controller.CheckProtection(sectors);
        public void Begin() { _bus.Armed = true; _controller.Begin(); }
        public void Erase(LyLinkFlashSector sector) { _bus.Current = sector; _controller.Erase(sector); }
        public void Program(int address, byte[] data, CancellationToken token) => _controller.Program(address, data, token);
        public void Read(int address, Span<byte> buffer, CancellationToken token)
        {
            while (!buffer.IsEmpty)
            {
                Guard(false);
                int n = Math.Min(1024, buffer.Length);
                _swd.ReadWords((uint)address, buffer[..n], token);
                address += n;
                buffer = buffer[n..];
            }
        }
        public void Finish() { _controller.Finish(); _bus.Armed = false; }
        public void Dispose()
        {
            try { _controller.Dispose(); }
            finally { _bus.Armed = false; _swd.Dispose(); }
        }
    }
}
