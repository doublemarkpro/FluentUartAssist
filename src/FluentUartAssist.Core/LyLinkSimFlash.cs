namespace FluentUartAssist.Core;

/// <summary>Memory-only flash model. It has no transport, USB or SWD dependency.</summary>
public sealed class LyLinkSimFlash : ILyLinkFlashTarget
{
    public LyLinkFlashChip Chip { get; }
    private readonly byte[] _bytes;
    private LyLinkFlashSector? _writable;
    private bool _active;
    private const int Base = LyLinkFlashImage.FlashBase;

    public LyLinkSimFlash(LyLinkFlashChip chip)
    {
        Chip = chip;
        _bytes = new byte[LyLinkFlashPlan.CapacityOf(chip)];
        // Non-blank factory data makes preservation of sparse gaps observable.
        for (int i = 0; i < _bytes.Length; i++) _bytes[i] = (byte)(0xA5 ^ i);
    }

    internal Span<byte> Bytes => _bytes;
    string ILyLinkFlashTarget.Identify() => "SIM-" + Chip;
    void ILyLinkFlashTarget.CheckProtection(IReadOnlyList<LyLinkFlashSector> sectors) { }
    void ILyLinkFlashTarget.Begin() => _active = true;

    void ILyLinkFlashTarget.Erase(LyLinkFlashSector sector)
    {
        if (!_active) throw new InvalidOperationException("模拟 Flash 未就绪。");
        _bytes.AsSpan(sector.Address - Base, sector.Size).Fill(0xFF);
        _writable = sector;
    }

    void ILyLinkFlashTarget.Program(int address, byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_active || _writable == null || address < _writable.Address || address > _writable.End - data.Length)
            throw new InvalidOperationException("模拟写入超出已擦除范围。");
        var span = _bytes.AsSpan(address - Base, data.Length);
        for (int i = 0; i < span.Length; i++)
        {
            if ((span[i] & data[i]) != data[i]) throw new InvalidOperationException("模拟 Flash 需要先擦除。");
            span[i] &= data[i];
        }
    }

    void ILyLinkFlashTarget.Read(int address, Span<byte> buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _bytes.AsSpan(address - Base, buffer.Length).CopyTo(buffer);
    }

    void ILyLinkFlashTarget.Finish() => _active = false;
    void IDisposable.Dispose() { _active = false; _writable = null; }
}
