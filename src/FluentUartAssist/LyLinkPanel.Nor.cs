using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Diagnostics;
using System.Security.Cryptography;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    enum NorAction { Identify, Read, Verify, Program, Erase, Status }
    static readonly int[] NorRates = [100, 250, 500, 1000, 2000, 4000];
    int norRate = 3;
    string norState = "";

    async void NorJump()
    {
        if (!NorIdle || norData == null) return;
        var input = McuAddressInput("目标地址 · HEX", norStart + norView);
        if (!await Dialog("跳转到地址所在页", Sized(input, 310), "定位")) return;
        try
        {
            int index = FirmwareFile.ParseAddress(input.Text) - norStart;
            if (index < 0 || index >= norData.Length) throw new InvalidDataException("该地址不在快照中。");
            norView = index & ~255; error = ""; Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    async void NorChanges()
    {
        if (!NorIdle || norData is not { } data || norStart != NorFirst || data.Length != NorEnd - NorFirst) return;
        int offset = norOffset, start = norStart, count = norLength;
        byte[]? file = norImage;
        modal = true;
        (int Address, int Count)[] diff;
        try { diff = await Task.Run(() => LyLinkNorDelta.Compare(data, start, offset, count, file)); }
        catch (Exception e) { Warn(e.Message); return; }
        finally { modal = false; }
        if (disposed || norData != data || norImage != file || norOffset != offset || norLength != count) return;
        var rows = V(6, Wrap(file != null ? "按当前文件预演写入。" : "未选择文件，按选区填入 FF 预演擦除。"),
            T($"{diff.Length} 个扇区将变化   ·   {diff.Sum(x => x.Count):N0} B", 14, true));
        if (diff.Length == 0) { await Dialog("数据一致", Sized(rows, 355)); return; }
        int selected = 0;
        var list = Select("各扇区首个差异", diff.Select(d => $"0x{d.Address:X6}  ·  {d.Count:N0} B 不同").ToArray(), 0, i => selected = i, 340);
        rows.Children.Add(list);
        rows.Children.Add(Wrap("地址为该扇区首个差异。只对比内存快照，不会访问芯片。"));
        if (await Dialog("预览变更", Sized(rows, 355), "定位差异") && norData == data)
        {
            norView = (diff[selected].Address - start) & ~255; Render();
        }
    }
    readonly LyLinkNorSample norSample = new();
    LyLinkNorPart? norPart;
    Connection? norConnection;
    CancellationTokenSource? norStop;
    bool norReal;
    string norNote = "先识别芯片，再读取数据。", norFile = "", norPath = "", norHash = "";
    byte[]? norData, norImage;
    int norOffset, norLength = 4096, norStart, norProgress, norTotal, norView;
    bool NorRunning => norStop != null;
    bool NorIdle => !disposed && !busy && !modal && !NorRunning && page == 17;
    bool NorReady => norPart != null && (!norReal || norConnection != null && norConnection == session);
    int NorFirst => norOffset & -4096;
    int NorEnd => (norOffset + norLength + 4095) & -4096;
    bool NorBackedUp => norStart == NorFirst && norData?.Length == NorEnd - NorFirst && (!norReal || norPath.Length > 0);
    string NorBounds => $"0x{norOffset:X6} — 0x{norOffset + norLength - 1:X6}";
    string NorAffected => $"0x{NorFirst:X6} — 0x{NorEnd - 1:X6}   ·   {(NorEnd - NorFirst) / 4096} 扇区";

    void NorClear()
    {
        norData = null; norPath = norHash = ""; norView = 0;
    }

    async void NorSwitch(int index)
    {
        if (!NorIdle || norReal == (index == 1)) return;
        if (norData != null && norPath.Length == 0 && !await Dialog("切换数据源", Wrap("切换后清除当前读取的快照和输入文件。"), "切换")) return;
        norState = "";
        norReal = index == 1;
        norPart = null; norConnection = null; norLength = 4096; norOffset = 0;
        norImage = null; norFile = ""; NorClear(); norNote = "请先识别芯片。"; error = ""; Render();
    }

    async void NorRange()
    {
        if (!NorIdle || !NorReady) return;
        var addr = new TextBox { Header = "起始地址 · HEX", Text = $"0x{norOffset:X6}" };
        var length = new TextBox { Header = "数据长度 · 字节", Text = norLength.ToString(), IsReadOnly = norImage != null };
        if (!await Dialog("读写范围", Sized(V(10, addr, length, Wrap(norImage == null ? "读取会向两侧扩展到完整的 4 KiB 扇区。" :
            "数据长度跟随 BIN 文件。清除文件后可自由选择长度。")), 360), "应用")) return;
        try
        {
            int offset = FirmwareFile.ParseAddress(addr.Text), count = int.Parse(length.Text);
            norPart!.Validate(offset, count);
            norOffset = offset; norLength = count; error = ""; Render();
        }
        catch (Exception e) { Warn(e.Message); }
    }

    async void NorFile(bool save)
    {
        if (!NorIdle || !NorReady || XamlRoot == null) return;
        modal = true;
        try
        {
            var window = XamlRoot.ContentIslandEnvironment.AppWindowId;
            if (save && norData is { } snapshot)
            {
                var picker = new FileSavePicker(window)
                {
                    SuggestedFileName = $"SPI-{(norReal ? "Flash" : "SIM")}-{norStart:X6}-{DateTime.Now:yyyyMMdd-HHmmss}",
                    DefaultFileExtension = ".bin"
                };
                picker.FileTypeChoices.Add("完整扇区 BIN", [".bin"]);
                if (await picker.PickSaveFileAsync() is not { Path: string path } || disposed) return;
                if (!path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择新的 .bin 文件。");
                await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    await file.WriteAsync(snapshot);
                if (!(await File.ReadAllBytesAsync(path)).SequenceEqual(snapshot)) throw new IOException("磁盘回读不一致。");
                norPath = path;
                norNote = "已保存并核对 " + Path.GetFileName(path);
            }
            else if (!save)
            {
                var picker = new FileOpenPicker(window);
                picker.FileTypeFilter.Add(".bin");
                if (await picker.PickSingleFileAsync() is not { Path: string path } || disposed) return;
                var image = await Task.Run(() => FirmwareFile.ReadLimited(path, 16 * 1024 * 1024));
                norPart!.Validate(norOffset, image.Length);
                norFile = Path.GetFileName(path); norImage = image; norLength = image.Length;
                norNote = "已载入输入文件，请重新核对范围。";
            }
            error = "";
        }
        catch (Exception e) { Warn(e.Message); }
        finally { modal = false; Render(); }
    }

    async void NorRun(NorAction action)
    {
        if (!NorIdle || action != NorAction.Identify && !NorReady) return;
        var c = norReal ? session : null;
        bool modify = action is NorAction.Erase or NorAction.Program;
        if (norReal && (c == null || PortBusy || listening || Tracing || FlashRunning || Meter?.Tripped == true))
        { Warn("请连接本地 LY-Link，检查供电并结束串口、监听、追踪与烧录。"); return; }
        if (modify && !NorBackedUp) { Warn("请先读取并保存涉及的完整扇区。"); return; }
        if (action is NorAction.Verify or NorAction.Program && norImage == null) return;
        string label = action switch
        {
            NorAction.Status => "读取状态寄存器", NorAction.Read => "读取扇区", NorAction.Verify => "独立校验", NorAction.Program => "擦写并校验",
            NorAction.Erase => "擦除选区", _ => "识别芯片"
        };
        if (norReal)
        {
            var body = V(9, T($"本地 LY-Link   ·   {c!.Hid.Serial}", 15, true),
                Wrap($"SPI 模式 0 · {NorRates[norRate]} kHz。CLK 时钟，DIO 接 DI，RX 接 DO，TX 接 CS。请断开其他主机、调试器及串口，核对供电与共地。"));
            if (action != NorAction.Identify)
            {
                body.Children.Add(Wrap($"{norPart}\n选区 {NorBounds}\n完整扇区 {NorAffected}", 14, Ink));
                if (action is NorAction.Program or NorAction.Verify)
                    body.Children.Add(Wrap($"{norFile}\nSHA-256  {Convert.ToHexString(SHA256.HashData(norImage!))}", 12));
            }
            if (modify)
                body.Children.Add(Wrap((action == NorAction.Erase ? "选区将填为 FF。" : "将用 BIN 覆盖选区。") +
                    $"需先擦除有变化的整扇区，再回填其余字节。中断可能损坏整扇区。请勿拔线。\n备份  {norPath}", 14, Gold));
            else if (action is NorAction.Read or NorAction.Identify && norData != null && norPath == "")
                body.Children.Add(Wrap("当前未保存的快照将被替换。", 13, Gold));
            if (!await Dialog(label, Sized(body, 418), label) || session != c || !NorIdle || PortBusy || listening || Tracing || FlashRunning) return;
        }
        if (norReal && !MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用调试器。"); return; }
        busy = true;
        using var stop = new CancellationTokenSource();
        norStop = stop; norNote = label; error = ""; norProgress = 0;
        norTotal = action is NorAction.Identify or NorAction.Status ? 0 : action == NorAction.Verify ? norLength : NorEnd - NorFirst;
        var elapsed = Stopwatch.StartNew();
        try
        {
            Render(); await polling;
            if (disposed || c != null && (session != c || Meter?.Tripped == true)) return;
            if (c != null) InvalidateDebug("已使用 SPI，请重新识别目标。");
            int khz = NorRates[norRate];
            var flash = new LyLinkNor(c == null ? norSample.Exchange : cmd => c.Client.SpiTransfer(cmd, 0, khz));
            byte[]? registers = null;
            norState = "";
            var device = norPart;
            byte[]? snapshot = null;
            int erased = 0;
            void Update(int n) => Volatile.Write(ref norProgress, n);
            await Task.Run(() =>
            {
                if (c != null)
                {
                    var state = c.Client.ReadWireless();
                    if (LyLinkRoute.From(state) is not { CanSend: true, Mac: null } || state.PeerTarget || state.Peers.Any(p => p.Connected))
                        throw new InvalidOperationException("请断开无线链路，使用本地 LY-Link。");
                }
                stop.Token.ThrowIfCancellationRequested();
                switch (action)
                {
                    case NorAction.Status: registers = flash.Status(device!); break;
                    case NorAction.Identify: device = flash.Identify(); break;
                    case NorAction.Read:
                        snapshot = flash.Read(device!, NorFirst, norTotal, stop.Token, Update);
                        break;
                    case NorAction.Verify:
                        LyLinkNor.Compare(norOffset, norImage!, flash.Read(device!, norOffset, norLength, stop.Token, Update));
                        break;
                    default:
                        if (c != null && !FirmwareFile.ReadLimited(norPath, 16 * 1024 * 1024).SequenceEqual(norData!))
                            throw new IOException("磁盘备份已变化，操作已取消。");
                        var targetData = action == NorAction.Program ? norImage! : new byte[norLength];
                        if (action == NorAction.Erase) targetData.AsSpan().Fill(255);
                        erased = flash.Program(device!, norOffset, targetData, norStart, norData!, stop.Token, Update);
                        break;
                }
            }, stop.Token);
            if (action == NorAction.Identify)
            {
                NorClear(); norPart = device; norConnection = c;
                if (norOffset + norLength > device!.Capacity) { norOffset = 0; norLength = 4096; norImage = null; norFile = ""; }
            }
            if (registers != null)
                norState = $"SR1  {registers[0]:X2}    SR2  {registers[1]:X2}    SR3  {registers[2]:X2}    ·    {((registers[0] & 1) == 0 ? "空闲" : "忙")}    ·    {DateTime.Now:HH:mm:ss}";
            if (snapshot != null)
            {
                NorClear(); norData = snapshot; norStart = NorFirst; norHash = Convert.ToHexString(SHA256.HashData(snapshot));
            }
            norNote = (norReal ? "实机" : "模拟") + $" · {label}完成" + (modify ? $"，擦除 {erased} 扇区，整区校验通过" : "") +
                $"  ·  {elapsed.Elapsed.TotalSeconds:F2} s";
            Log("SPI Flash", norNote);
        }
        catch (OperationCanceledException) { norNote = "操作已停止。已完成的扇区保持更改，请重新读取。"; }
        catch (Exception e) { norNote = label + "未完成"; error = e.Message; Log("SPI Flash", error); if (c != null) norConnection = null; }
        finally
        {
            if (modify) NorClear();
            if (norReal) MainWindow.FlashLease.Release();
            busy = false; norStop = null; nextRadio = nextMeter = 0; Render();
        }
    }
}
