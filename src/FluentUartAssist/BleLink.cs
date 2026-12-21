using FluentUartAssist.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace FluentUartAssist;

internal sealed record BlePeer(ulong Address, BluetoothAddressType Type, string Name, short Rssi)
{
    public string Mac => string.Join(":", Address.ToString("X12").Chunk(2).Select(c => new string(c)));
    public string Label => string.IsNullOrWhiteSpace(Name) ? Mac : Name;
    public string ProfilePath => LocalFiles.PathFor($"Bluetooth/{Address:X12}-{(int)Type}.json");
}

internal sealed record BleService(Guid Id, ushort Handle, BleChannel[] Channels, string? Error);

// All GATT requests are serialized by the owning workspace. Only notifications and loss events run off the UI thread.
internal sealed class BleLink(BlePeer peer, TrafficLog log) : IDisposable
{
    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private readonly List<GattDeviceService> _services = [];
    private readonly Dictionary<string, GattCharacteristic> _attributes = [];
    private readonly Dictionary<ushort, BleChannel> _channels = [];
    private readonly HashSet<ushort> _listening = [];
    private readonly Lock _gate = new();
    private bool _disposed;
    public List<BleService> Services { get; } = [];
    public BleChannel[] Channels => _channels.Values.ToArray();
    public int Mtu => _session?.MaxPduSize ?? 0;
    public bool Connected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public event Action<BleLink>? Disconnected;

    public async Task DiscoverAsync(CancellationToken token)
    {
        _device = await BluetoothLEDevice.FromBluetoothAddressAsync(peer.Address, peer.Type).AsTask(token)
            ?? throw new IOException("无法访问设备。请重新扫描，检查蓝牙权限或先在 Windows 中配对。");
        token.ThrowIfCancellationRequested();
        var found = await _device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(token);
        Check(found.Status, found.ProtocolError);
        _services.AddRange(found.Services);
        if (_services.Count == 0) throw new IOException("设备未提供可用的 GATT 服务。");
        try { _session = await GattSession.FromDeviceIdAsync(_device.BluetoothDeviceId).AsTask(token); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // Some adapters expose GATT but not the negotiated MTU. Use the ATT minimum in this case.
            _session = null;
        }
        foreach (var service in _services)
        {
            token.ThrowIfCancellationRequested();
            var rows = new List<BleChannel>();
            string? error = null;
            try
            {
                var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token);
                Check(chars.Status, chars.ProtocolError);
                foreach (var item in chars.Characteristics)
                {
                    var flags = item.CharacteristicProperties;
                    BleAccess access = BleAccess.None;
                    if (flags.HasFlag(GattCharacteristicProperties.Read)) access |= BleAccess.Read;
                    if (flags.HasFlag(GattCharacteristicProperties.Write)) access |= BleAccess.Write;
                    if (flags.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) access |= BleAccess.WriteNoResponse;
                    if (flags.HasFlag(GattCharacteristicProperties.Notify)) access |= BleAccess.Notify;
                    if (flags.HasFlag(GattCharacteristicProperties.Indicate)) access |= BleAccess.Indicate;
                    var channel = new BleChannel(service.Uuid, item.Uuid, item.AttributeHandle, access);
                    _attributes.Add(channel.Key, item);
                    _channels.Add(channel.Handle, channel);
                    rows.Add(channel);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OperationCanceledException)
            {
                // Windows can reserve a system service while the vendor's other services remain available.
                error = ex.Message;
            }
            Services.Add(new(service.Uuid, service.AttributeHandle, [.. rows], error));
        }
        token.ThrowIfCancellationRequested();
        _device.ConnectionStatusChanged += StatusChanged;
        if (!Connected) throw new IOException("设备已断开，请确认设备仍在附近。");
        log.BeginSession();
    }

    private void StatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected) Disconnected?.Invoke(this);
    }

    private static void Check(GattCommunicationStatus status, byte? code)
    {
        if (status == GattCommunicationStatus.Success) return;
        throw new IOException(status switch
        {
            GattCommunicationStatus.AccessDenied => "访问被拒绝，请检查权限或先在 Windows 中配对。",
            GattCommunicationStatus.Unreachable => "设备不可达，请重新扫描连接。",
            GattCommunicationStatus.ProtocolError => $"ATT 错误 0x{code:X2}，请检查配对和特征权限。",
            _ => status.ToString()
        });
    }

    private static byte[] Bytes(IBuffer buffer)
    {
        using var reader = DataReader.FromBuffer(buffer);
        var bytes = new byte[buffer.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    public async Task ReadAsync(BleChannel channel, CancellationToken token)
    {
        var result = await _attributes[channel.Key].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
        Check(result.Status, result.ProtocolError);
        log.Append(Direction.RX, Bytes(result.Value), channel.Key);
    }

    public IPacketSender Writer(BleChannel target, bool noResponse, int gap, Charset? encoding)
    {
        if (!target.Supports(noResponse ? BleAccess.WriteNoResponse : BleAccess.Write))
            throw new InvalidOperationException("该特征不支持所选写入方式。");
        var option = noResponse ? GattWriteOption.WriteWithoutResponse : GattWriteOption.WriteWithResponse;
        var item = _attributes[target.Key];
        return new BleWriter(() => Mtu, gap, async (part, token) =>
        {
            using var writer = new DataWriter();
            writer.WriteBytes(part);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var result = await item.WriteValueWithResultAsync(writer.DetachBuffer(), option).AsTask(timeout.Token).ConfigureAwait(false);
            Check(result.Status, result.ProtocolError);
            log.Append(Direction.TX, part, target.Key, encoding);
        });
    }

    private void ValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        lock (_gate)
        {
            if (_disposed || !_listening.Contains(sender.AttributeHandle)) return;
            log.Append(Direction.RX, Bytes(args.CharacteristicValue), _channels[sender.AttributeHandle].Key);
        }
    }

    public async Task SubscribeAsync(BleChannel channel, bool? indicate, CancellationToken token)
    {
        var item = _attributes[channel.Key];
        var config = indicate switch
        {
            true => GattClientCharacteristicConfigurationDescriptorValue.Indicate,
            false => GattClientCharacteristicConfigurationDescriptorValue.Notify,
            null => GattClientCharacteristicConfigurationDescriptorValue.None
        };
        // Register first so the first notification cannot race the CCCD response.
        bool added = false;
        try
        {
            if (indicate != null)
            {
                lock (_gate) added = _listening.Add(channel.Handle);
                if (added) item.ValueChanged += ValueChanged;
            }
            var result = await item.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(config).AsTask(token);
            Check(result.Status, result.ProtocolError);
        }
        catch
        {
            if (added) Detach(item, channel.Handle);
            throw;
        }
        if (indicate == null) Detach(item, channel.Handle);
    }

    private void Detach(GattCharacteristic item, ushort handle)
    {
        lock (_gate) _listening.Remove(handle);
        item.ValueChanged -= ValueChanged;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (_device != null) _device.ConnectionStatusChanged -= StatusChanged;
        foreach (var handle in _listening.ToArray()) Detach(_attributes[_channels[handle].Key], handle);
        foreach (var service in _services) service.Dispose();
        _session?.Dispose();
        _device?.Dispose();
    }
}
