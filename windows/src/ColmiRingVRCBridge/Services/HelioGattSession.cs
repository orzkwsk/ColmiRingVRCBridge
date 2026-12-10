using System.IO;
using System.Threading.Channels;
using ColmiRingVRCBridge.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace ColmiRingVRCBridge.Services;

internal sealed class HelioGattSession(BluetoothLEDevice device, Action<int> heartRate, Action<BatteryState> battery,
    Action<string> warning, Action disconnected) : IAsyncDisposable
{
    private static Guid Standard(string id) => Guid.Parse($"0000{id}-0000-1000-8000-00805f9b34fb");
    private static Guid Huami(string id) => Guid.Parse($"0000{id}-0000-3512-2118-0009af100700");
    private readonly HelioProtocol _protocol = new(HelioKeys.Load(device.BluetoothAddress));
    private readonly CancellationTokenSource _ending = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Channel<byte[]> _incoming = Channel.CreateBounded<byte[]>(128);
    private GattDeviceService? _controlService, _heartService;
    private GattCharacteristic? _tx, _rx, _hrs;
    private Task _receiver = Task.CompletedTask, _keepAlive = Task.CompletedTask;
    private bool _controlSubscribed, _heartSubscribed;
    private volatile bool _startRequested, _linkLost;
    private readonly object _statsGate = new();
    private BleTelemetryDiagnostics _stats = BleTelemetryDiagnostics.Empty;
    internal BleTelemetryDiagnostics Diagnostics { get { lock (_statsGate) return _stats; } }

    internal async Task DiscoverServices(CancellationToken token)
    {
        _controlService = await Service(Standard("fee0"), token).ConfigureAwait(false);
        _heartService = await Service(Standard("180d"), token).ConfigureAwait(false);
    }

    private async Task<GattDeviceService> Service(Guid id, CancellationToken token)
    {
        var result = await BoundedBleOperation.AwaitAsync(device.GetGattServicesForUuidAsync(id, BluetoothCacheMode.Uncached)
            .AsTask(token), token, late => { foreach (var item in late.Services) item.Dispose(); }).ConfigureAwait(false);
        if (result.Status != GattCommunicationStatus.Success || result.Services.Count == 0)
        {
            foreach (var item in result.Services) item.Dispose();
            throw new IOException($"Helio GATT service {id} unavailable ({result.Status}).");
        }
        foreach (var unused in result.Services.Skip(1)) unused.Dispose();
        return result.Services[0];
    }

    internal async Task DiscoverCharacteristics(CancellationToken token)
    {
        _tx = await Characteristic(_controlService!, Huami("0016"), token).ConfigureAwait(false);
        _rx = await Characteristic(_controlService!, Huami("0017"), token).ConfigureAwait(false);
        _hrs = await Characteristic(_heartService!, Standard("2a37"), token).ConfigureAwait(false);
    }

    private static async Task<GattCharacteristic> Characteristic(GattDeviceService service, Guid id, CancellationToken token)
    {
        var r = await BoundedBleOperation.AwaitAsync(service.GetCharacteristicsForUuidAsync(id, BluetoothCacheMode.Uncached)
            .AsTask(token), token).ConfigureAwait(false);
        if (r.Status != GattCommunicationStatus.Success || r.Characteristics.Count == 0)
            throw new IOException($"Helio characteristic {id} unavailable ({r.Status}).");
        return r.Characteristics[0];
    }

    private static async Task Notify(GattCharacteristic c, bool enable, CancellationToken token)
    {
        if (enable && (c.CharacteristicProperties & (GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate)) == 0)
            throw new IOException($"Helio characteristic {c.Uuid} does not support notifications.");
        var value = !enable ? GattClientCharacteristicConfigurationDescriptorValue.None :
            c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify) ?
            GattClientCharacteristicConfigurationDescriptorValue.Notify : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
        var result = await BoundedBleOperation.AwaitAsync(c.WriteClientCharacteristicConfigurationDescriptorAsync(value)
            .AsTask(token), token).ConfigureAwait(false);
        if (result != GattCommunicationStatus.Success) throw new IOException($"Helio notification {c.Uuid}: {result}.");
    }

    internal async Task Subscribe(CancellationToken token)
    {
        _rx!.ValueChanged += OnControl;
        _controlSubscribed = true;
        await Notify(_rx, true, token).ConfigureAwait(false);
    }

    private static byte[] Bytes(GattValueChangedEventArgs args)
    {
        using var reader = DataReader.FromBuffer(args.CharacteristicValue);
        var data = new byte[(int)reader.UnconsumedBufferLength];
        reader.ReadBytes(data);
        return data;
    }

    private void OnControl(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (!_ending.IsCancellationRequested && !_incoming.Writer.TryWrite(Bytes(args)))
            _incoming.Writer.TryComplete(new IOException("Helio notification queue overflow."));
    }

    private void OnHeart(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (!_startRequested || _ending.IsCancellationRequested) return;
        var value = HelioProtocol.HeartRate(Bytes(args));
        var now = DateTimeOffset.UtcNow;
        lock (_statsGate)
        {
            _stats = _stats with { RawNotificationCount = _stats.RawNotificationCount + 1, LastRawNotificationAt = now };
            if (value > 0)
                _stats = _stats with { LastValidHeartRateAt = now, LastValidPacketAt = now,
                    HeartRatePacketCount = _stats.HeartRatePacketCount + 1, ValidPacketCount = _stats.ValidPacketCount + 1 };
        }
        if (value > 0) heartRate(value);
    }

    private static async Task Write(GattCharacteristic c, byte[] data, CancellationToken token)
    {
        var mode = c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) ?
            GattWriteOption.WriteWithoutResponse : GattWriteOption.WriteWithResponse;
        using var writer = new DataWriter();
        writer.WriteBytes(data);
        var result = await BoundedBleOperation.AwaitAsync(c.WriteValueAsync(writer.DetachBuffer(), mode).AsTask(token), token)
            .ConfigureAwait(false);
        if (result != GattCommunicationStatus.Success) throw new IOException($"Helio GATT write {c.Uuid}: {result}.");
    }

    private async Task Send(ushort endpoint, byte[] payload, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await _writes.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            foreach (var frame in _protocol.Encode(endpoint, payload))
                await Write(_tx!, frame, deadline.Token).ConfigureAwait(false);
        }
        finally { _writes.Release(); }
    }

    // Only the handshake or the running receiver reads this channel, never both.
    private async Task<HelioProtocol.Message> Next(CancellationToken token)
    {
        while (true)
        {
            var frame = await _incoming.Reader.ReadAsync(token).ConfigureAwait(false);
            var msg = _protocol.Receive(frame);
            if (msg is null) continue;
            if (msg.Ack is { } ack && (_rx!.CharacteristicProperties &
                (GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse)) != 0)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await _writes.WaitAsync(timeout.Token).ConfigureAwait(false);
                try { await Write(_rx, ack, timeout.Token).ConfigureAwait(false); }
                finally { _writes.Release(); }
            }
            return msg;
        }
    }

    private async Task<byte[]> Reply(ushort endpoint, byte opcode, CancellationToken token, byte? subcommand = null)
    {
        while (true)
        {
            var msg = await Next(token).ConfigureAwait(false);
            if (msg.Endpoint == endpoint && msg.Payload.Length > 0 && msg.Payload[0] == opcode &&
                (subcommand is null || (msg.Payload.Length > 1 && msg.Payload[1] == subcommand))) return msg.Payload;
            await Dispatch(msg, token).ConfigureAwait(false);
        }
    }

    internal async Task Start(CancellationToken attempt)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(attempt, _ending.Token);
        var token = setup.Token;
        await Send(HelioProtocol.Auth, _protocol.BeginAuth(), token).ConfigureAwait(false);
        var challenge = await Reply(HelioProtocol.Auth, 0x10, token, 4).ConfigureAwait(false);
        await Send(HelioProtocol.Auth, _protocol.Answer(challenge), token).ConfigureAwait(false);
        var status = await Reply(HelioProtocol.Auth, 0x10, token, 5).ConfigureAwait(false);
        if (status.Length < 3) throw new InvalidDataException("Helio 認証応答が不正です。");
        if (status[2] != 1)
            throw new HelioKeyException($"Helio 認証失敗 (0x{status[2]:X2})。選択したリングの AuthKey を確認してください。");
        await Send(HelioProtocol.Services, [3], token).ConfigureAwait(false);
        _protocol.SetEndpoints(await Reply(HelioProtocol.Services, 4, token).ConfigureAwait(false));
        _hrs!.ValueChanged += OnHeart;
        _heartSubscribed = true;
        await Notify(_hrs, true, token).ConfigureAwait(false);
        _startRequested = true;
        await Send(HelioProtocol.Heart, [4, 1], token).ConfigureAwait(false);
        lock (_statsGate) _stats = _stats with { HeartRateSessionStarted = true };
        _receiver = Run(ReceiveLoop);
        _keepAlive = Run(Poll);
    }

    private async Task Run(Func<CancellationToken, Task> loop)
    {
        try { await loop(_ending.Token).ConfigureAwait(false); }
        catch (Exception) when (_ending.IsCancellationRequested) { }
        catch (Exception ex)
        {
            warning($"Helio 通信エラー: {ex.Message}");
            MarkLinkLost();
            disconnected();
        }
    }

    private async Task ReceiveLoop(CancellationToken token)
    {
        while (true) await Dispatch(await Next(token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    private async Task Dispatch(HelioProtocol.Message msg, CancellationToken token)
    {
        var p = msg.Payload;
        if (msg.Endpoint == HelioProtocol.Connection && p is [3] && _protocol.Endpoints.ContainsKey(HelioProtocol.Connection))
            await Send(HelioProtocol.Connection, [4], token).ConfigureAwait(false);
        if (msg.Endpoint == HelioProtocol.Heart && p is [5, > 0])
            warning($"Helio 心拍制御応答 0x{p[1]:X2}");
        if (msg.Endpoint == HelioProtocol.Battery && p.Length == 21 && p[0] == 4 && p[2] <= 100 && p[3] <= 1)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_statsGate) _stats = _stats with { LastBatteryPacketAt = now, LastValidPacketAt = now,
                LastRawNotificationAt = now, RawNotificationCount = _stats.RawNotificationCount + 1,
                ValidPacketCount = _stats.ValidPacketCount + 1, BatteryPacketCount = _stats.BatteryPacketCount + 1 };
            battery(new BatteryState(p[2], p[3] == 1));
        }
    }

    private async Task Poll(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        int ticks = 0;
        do
        {
            if (ticks % 60 == 0 && _protocol.Endpoints.ContainsKey(HelioProtocol.Battery))
            {
                await Send(HelioProtocol.Battery, [3], token).ConfigureAwait(false);
                lock (_statsGate) _stats = _stats with { LastBatteryPollAt = DateTimeOffset.UtcNow,
                    BatteryPollTxCount = _stats.BatteryPollTxCount + 1 };
            }
            if (ticks++ > 0)
            {
                await Send(HelioProtocol.Heart, [4, 2], token).ConfigureAwait(false);
                lock (_statsGate) _stats = _stats with { HeartRatePollTxCount = _stats.HeartRatePollTxCount + 1 };
            }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    internal void MarkLinkLost() { _linkLost = true; _ending.Cancel(); }

    public async ValueTask DisposeAsync()
    {
        _ending.Cancel();
        _incoming.Writer.TryComplete();
        await Task.WhenAll(_receiver, _keepAlive).ConfigureAwait(false);
        if (_controlSubscribed) _rx!.ValueChanged -= OnControl;
        if (_heartSubscribed) _hrs!.ValueChanged -= OnHeart;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!_linkLost && _startRequested) await Send(HelioProtocol.Heart, [4, 0], deadline.Token).ConfigureAwait(false);
            if (!_linkLost && _heartSubscribed) await Notify(_hrs!, false, deadline.Token).ConfigureAwait(false);
            if (!_linkLost && _controlSubscribed) await Notify(_rx!, false, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* The adapter can disappear during disconnect. */ }
        finally
        {
            _startRequested = false;
            _heartService?.Dispose();
            _controlService?.Dispose();
        }
    }
}
