using FluentUartAssist.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace FluentUartAssist;

internal sealed partial class LyLinkPanel
{
    bool fatEverywhere, fatScanning;
    LyLinkNameHint[] fileHints = [];

    async Task OpenFatBytes(byte[] bytes, string source, int? offset)
    {
        try
        {
            var image = await Task.Run(() => LyLinkFatImage.Parse(bytes, offset));
            if (disposed) return;
            FatUse(image, source);
            Log("文件", $"已打开 {Path.GetFileName(source)} · FAT{image.FatBits} · {image.FileCount:N0} 个文件");
        }
        catch (InvalidDataException)
        {
            var hints = await Task.Run(() => LyLinkNameHint.Find(bytes, offset ?? 0));
            if (hints.Length == 0) throw;
            if (disposed) return;
            FatUse(null, source);
            fileHints = hints;
            fatStatus = $"{Path.GetFileName(source)}  ·  找到 LittleFS 标记。仅列出可能的文件名和邻近字节，最多 64 项。";
        }
    }

    async void FatScan()
    {
        if (!FatIdle || session is not { } c || PortBusy || listening || Tracing || FlashRunning || Meter?.Tripped == true)
        { Warn("请连接本地 LY-Link，并停止串口、监听、追踪和烧录。"); return; }
        if (!await Dialog("只读扫描外部存储芯片", Sized(V(10, T($"LY-Link   ·   {c.Hid.Serial}", 15, true),
            Wrap("SPI 模式 0 · 1 MHz。CLK 接 CLK，DIO 接 DI，RX 接 DO，TX 接 CS。请核对电平、供电并断开其他主机。", 13, Gold),
            Wrap($"将读取整个 W25Q16 / 32 / 64 / 128。卷起点为 {(fatOffset == "" ? "自动识别" : fatOffset)}。完成后在内存里浏览，不改写芯片。")), 395), "读取并扫描")
            || !FatIdle || c != session || PortBusy || listening || Tracing || FlashRunning) return;
        if (!MainWindow.FlashLease.Wait(0)) { Warn("其他会话正在使用调试器。"); return; }
        using var stop = new CancellationTokenSource();
        fatScanning = true; norStop = stop; norTotal = norProgress = 0;
        busy = true; fatStatus = "正在识别芯片…"; error = "";
        try
        {
            Render(); await polling;
            if (disposed || c != session) return;
            InvalidateDebug("已使用 SPI，请重新识别开发板。");
            int? offset = fatOffset.Length == 0 ? null : FirmwareFile.ParseAddress(fatOffset);
            var snapshot = await Task.Run(() =>
            {
                long nextCheck = 0;
                var chip = new LyLinkNor(cmd =>
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (disposed || session != c) throw new IOException("连接已变化。");
                    if (Environment.TickCount64 >= nextCheck)
                    {
                        var radioState = c.Client.ReadWireless();
                        if (LyLinkRoute.From(radioState) is not { CanSend: true, Mac: null } ||
                            radioState.PeerTarget || radioState.Peers.Any(x => x.Connected))
                            throw new IOException("请断开无线链路后再扫描。");
                        if (c.HasMeter && c.Client.ReadMeter().Tripped) throw new IOException("过流保护已触发。");
                        nextCheck = Environment.TickCount64 + 500;
                    }
                    return c.Client.SpiTransfer(cmd);
                });
                var part = chip.Identify();
                Volatile.Write(ref norTotal, part.Capacity);
                return chip.Read(part, 0, part.Capacity, stop.Token, n => Volatile.Write(ref norProgress, n));
            }, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (disposed || c != session) return;
            fatStatus = "读取完成，检查文件目录…";
            await OpenFatBytes(snapshot, $"芯片快照  ·  {c.Hid.Serial}  ·  {FatSize(snapshot.Length)}  ·  {DateTime.Now:HH:mm:ss}", offset);
        }
        catch (OperationCanceledException) { fatStatus = "已停止，未替换原文件列表。"; }
        catch (Exception e) { fatStatus = ""; error = "扫描未完成，原文件列表未变。" + e.Message; }
        finally
        {
            MainWindow.FlashLease.Release();
            fatScanning = false; busy = false; norStop = null; nextRadio = nextMeter = 0;
            if (!disposed) Render();
        }
    }

    async void PreviewFatImage(LyLinkFatImage image, LyLinkFatEntry entry, StackPanel output)
    {
        if (entry.Length is <= 0 or > 4194304) return;
        try
        {
            var bytes = image.ReadFile(entry);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth > 4096 || decoder.PixelHeight > 4096 || (long)decoder.PixelWidth * decoder.PixelHeight > 8_000_000)
                throw new InvalidDataException();
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = (int)Math.Min(decoder.PixelWidth, 360u) };
            await bitmap.SetSourceAsync(stream);
            if (fatImage == image && !disposed)
                output.Children.Add(new Image { Source = bitmap, MaxHeight = 138, MaxWidth = 360 });
        }
        catch (Exception)
        {
            if (!disposed && image == fatImage) output.Children.Add(Small("图片过大或无法解码，仍可查看原始字节。"));
        }
    }
}
