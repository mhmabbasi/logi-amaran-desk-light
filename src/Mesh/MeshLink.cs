namespace Loupedeck.DeskLightPlugin.Mesh
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;

    using Windows.Devices.Bluetooth;
    using Windows.Devices.Bluetooth.Advertisement;
    using Windows.Devices.Bluetooth.GenericAttributeProfile;
    using Windows.Security.Cryptography;

    // One Bluetooth LE connection to a light acting as Mesh Proxy (GATT service 0x1828).
    // Every command for any light in the mesh goes through it. Windows-only (WinRT BLE APIs).
    internal sealed class MeshLink : IDisposable
    {
        private static readonly Guid ProxyService = BluetoothUuidHelper.FromShortId(0x1828);
        private static readonly Guid ProxyDataIn = BluetoothUuidHelper.FromShortId(0x2ADD);
        private static readonly Guid ProxyDataOut = BluetoothUuidHelper.FromShortId(0x2ADE);

        public event Action<Int32, TelinkStatus> StatusReceived;   // src address, status
        public event Action<Boolean> ConnectionChanged;

        private readonly MeshConfig _config;
        private readonly MeshKeys _keys;
        private readonly MeshState _state;
        private readonly UInt16 _src;
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly Object _seqLock = new();
        private readonly List<Byte> _sarBuffer = new();

        private BluetoothLEDevice _device;
        private GattSession _session;
        private GattCharacteristic _in;
        private GattCharacteristic _out;
        private Int32 _maxWrite = 20;
        private Int64 _seq;
        private Boolean _ready;
        private TaskCompletionSource<Boolean> _beacon;
        private TaskCompletionSource<Boolean> _filterStatus;

        public MeshLink(MeshConfig config)
        {
            this._config = config;
            this._keys = new MeshKeys(config.NetKey, config.AppKey);
            this._src = (UInt16)config.Src;
            this._state = MeshState.Load() ?? new MeshState { SeqReservedUpTo = config.InitialSeq, IvIndex = 0 };
            this._seq = this._state.SeqReservedUpTo;   // everything below this may have been used
            MeshLog.Write($"Mesh: NID=0x{this._keys.Nid:X2} AID=0x{this._keys.Aid:X2} src=0x{this._src:X4} seq starts at {this._seq} iv={this._state.IvIndex}");
        }

        public Boolean IsReady => this._ready;

        public async Task<Boolean> EnsureConnectedAsync()
        {
            if (this._ready)
            {
                return true;
            }

            await this._connectLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (this._ready)
                {
                    return true;
                }

                this.Teardown();
                var macs = new List<String>();
                if (!String.IsNullOrWhiteSpace(this._config.ProxyMac))
                {
                    macs.Add(this._config.ProxyMac);
                }

                macs.AddRange(this._config.Lights.Select(l => l.Mac).Where(m => !String.IsNullOrWhiteSpace(m)));

                foreach (var mac in macs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (await this.TryConnectAsync(ParseMac(mac)).ConfigureAwait(false))
                    {
                        return true;
                    }
                }

                // Fall back to scanning for any mesh proxy advertiser of a known light.
                var found = await ScanForProxyAsync(macs.Select(ParseMac).ToHashSet(), TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                if (found != 0 && await this.TryConnectAsync(found).ConfigureAwait(false))
                {
                    return true;
                }

                MeshLog.Write("Mesh: could not connect to any light (is it powered, in range, and is amaran Desktop closed?)");
                this.ConnectionChanged?.Invoke(false);
                return false;
            }
            finally
            {
                this._connectLock.Release();
            }
        }

        private async Task<Boolean> TryConnectAsync(UInt64 address)
        {
            try
            {
                MeshLog.Write($"Mesh: connecting to {FormatMac(address)}");
                var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
                if (dev == null)
                {
                    return false;
                }

                // Right after a previous connection closed, the light's GATT table often reads as
                // unreachable for a second or two. Retry, alternating uncached and cached reads.
                GattCharacteristic cin = null, cout = null;
                for (var attempt = 0; attempt < 6 && (cin == null || cout == null); attempt++)
                {
                    if (attempt > 0)
                    {
                        await Task.Delay(700).ConfigureAwait(false);
                    }

                    var mode = attempt % 2 == 0 ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
                    var svcs = await dev.GetGattServicesForUuidAsync(ProxyService, mode);
                    if (svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0)
                    {
                        MeshLog.Write($"Mesh: proxy service not readable yet ({svcs.Status}, {mode})");
                        continue;
                    }

                    var svc = svcs.Services[0];
                    try
                    {
                        var open = await svc.OpenAsync(GattSharingMode.SharedReadAndWrite);
                        if (open != GattOpenStatus.Success && open != GattOpenStatus.AlreadyOpened)
                        {
                            MeshLog.Write($"Mesh: open proxy service: {open}");
                        }
                    }
                    catch (Exception ex)
                    {
                        MeshLog.Write($"Mesh: open proxy service failed: {ex.Message}");
                    }

                    var rin = await svc.GetCharacteristicsForUuidAsync(ProxyDataIn, mode);
                    var rout = await svc.GetCharacteristicsForUuidAsync(ProxyDataOut, mode);
                    cin = rin.Characteristics.FirstOrDefault();
                    cout = rout.Characteristics.FirstOrDefault();
                    if (cin == null || cout == null)
                    {
                        MeshLog.Write($"Mesh: proxy characteristics not readable yet ({rin.Status}/{rout.Status}, {mode})");
                    }
                }

                if (cin == null || cout == null)
                {
                    MeshLog.Write($"Mesh: {FormatMac(address)} mesh proxy unavailable");
                    dev.Dispose();
                    return false;
                }

                this._device = dev;
                this._in = cin;
                this._out = cout;
                dev.ConnectionStatusChanged += this.OnConnectionStatusChanged;

                try
                {
                    this._session = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId);
                    this._session.MaintainConnection = true;
                    // ATT payload = MTU - 3
                    this._maxWrite = Math.Max(20, this._session.MaxPduSize - 3);
                }
                catch (Exception ex)
                {
                    MeshLog.Write($"Mesh: GattSession unavailable ({ex.Message}), using 20-byte writes");
                }

                this._beacon = new TaskCompletionSource<Boolean>(TaskCreationOptions.RunContinuationsAsynchronously);
                cout.ValueChanged += this.OnNotify;
                var cccd = await cout.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
                if (cccd != GattCommunicationStatus.Success)
                {
                    MeshLog.Write($"Mesh: subscribe failed ({cccd})");
                    this.Teardown();
                    return false;
                }

                // The proxy sends a Secure Network Beacon right after subscribe: it carries the IV index.
                await Task.WhenAny(this._beacon.Task, Task.Delay(1500)).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                await this.SetupFilterAsync().ConfigureAwait(false);

                this._ready = true;
                MeshLog.Write($"Mesh: ready via {FormatMac(address)} (write size {this._maxWrite}, iv {this._state.IvIndex})");
                this.ConnectionChanged?.Invoke(true);
                return true;
            }
            catch (Exception ex)
            {
                MeshLog.Write($"Mesh: connect to {FormatMac(address)} failed: {ex.Message}");
                this.Teardown();
                return false;
            }
        }

        // Proxy filter: whitelist our address, the "all" groups and every light, so status replies reach us.
        private async Task SetupFilterAsync()
        {
            this._filterStatus = new TaskCompletionSource<Boolean>(TaskCreationOptions.RunContinuationsAsynchronously);
            await this.WriteRawAsync(MeshCrypto.BuildProxyConfigPdu(this._keys, this.NextSeq(), this._src, this._state.IvIndex, 0x00, new Byte[] { 0x00 })).ConfigureAwait(false);
            await Task.WhenAny(this._filterStatus.Task, Task.Delay(1500)).ConfigureAwait(false);

            var addrs = new List<Int32> { this._src, 0x0001, 0xFFFF, 0xC000 };
            addrs.AddRange(this._config.Lights.Select(l => l.Address));
            var buf = addrs.Distinct().SelectMany(a => new[] { (Byte)(a >> 8), (Byte)a }).ToArray();
            await this.WriteRawAsync(MeshCrypto.BuildProxyConfigPdu(this._keys, this.NextSeq(), this._src, this._state.IvIndex, 0x01, buf)).ConfigureAwait(false);
            await Task.Delay(200).ConfigureAwait(false);
        }

        // Sends a Telink 0x26 command. repeats: the mesh is unacknowledged, so important commands are sent more than once.
        public async Task<Boolean> SendTelinkAsync(Int32 dst, Byte[] payload, Int32 repeats = 2)
        {
            if (!await this.EnsureConnectedAsync().ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                for (var i = 0; i < repeats; i++)
                {
                    var pdu = MeshCrypto.BuildAccessProxyPdu(this._keys, this.NextSeq(), this._src, (UInt16)dst, this._state.IvIndex, Telink.Opcode, payload);
                    await this.WriteRawAsync(pdu).ConfigureAwait(false);
                    if (i + 1 < repeats)
                    {
                        await Task.Delay(40).ConfigureAwait(false);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                MeshLog.Write($"Mesh: send failed: {ex.Message}");
                this._ready = false;
                this.ConnectionChanged?.Invoke(false);
                return false;
            }
        }

        public Task<Boolean> RequestStatusAsync(Int32 dst) => this.SendTelinkAsync(dst, Telink.StatusRequest(), 1);

        // Writes a proxy PDU, splitting it with proxy SAR if it exceeds one ATT write.
        private async Task WriteRawAsync(Byte[] pdu)
        {
            await this._writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (pdu.Length <= this._maxWrite)
                {
                    await this.WriteChunkAsync(pdu).ConfigureAwait(false);
                    return;
                }

                var type = (Byte)(pdu[0] & 0x3f);
                var body = pdu.AsSpan(1).ToArray();
                var chunk = this._maxWrite - 1;
                for (var off = 0; off < body.Length; off += chunk)
                {
                    var len = Math.Min(chunk, body.Length - off);
                    var sar = off == 0 ? 0x40 : (off + len >= body.Length ? 0xC0 : 0x80);
                    var seg = new Byte[len + 1];
                    seg[0] = (Byte)(sar | type);
                    Array.Copy(body, off, seg, 1, len);
                    await this.WriteChunkAsync(seg).ConfigureAwait(false);
                }
            }
            finally
            {
                this._writeLock.Release();
            }
        }

        private async Task WriteChunkAsync(Byte[] data)
        {
            var status = await this._in.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(data), GattWriteOption.WriteWithoutResponse);
            if (status != GattCommunicationStatus.Success)
            {
                throw new InvalidOperationException($"GATT write {status}");
            }
        }

        private UInt32 NextSeq()
        {
            lock (this._seqLock)
            {
                this._seq++;
                if (this._seq >= this._state.SeqReservedUpTo)
                {
                    this._state.SeqReservedUpTo = this._seq + 256;
                    this.SaveState();
                }

                return (UInt32)(this._seq & 0xFFFFFF);
            }
        }

        private void SaveState()
        {
            try
            {
                this._state.Save();
            }
            catch (Exception ex)
            {
                MeshLog.Write($"Mesh: could not save state: {ex.Message}");
            }
        }

        private void OnNotify(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out var data);
                if (data == null || data.Length < 1)
                {
                    return;
                }

                var sar = data[0] & 0xC0;
                var type = data[0] & 0x3f;
                Byte[] pdu;
                if (sar == 0x00)
                {
                    pdu = data.AsSpan(1).ToArray();
                }
                else
                {
                    if (sar == 0x40)
                    {
                        this._sarBuffer.Clear();
                    }

                    this._sarBuffer.AddRange(data.Skip(1));
                    if (sar != 0xC0)
                    {
                        return;
                    }

                    pdu = this._sarBuffer.ToArray();
                    this._sarBuffer.Clear();
                }

                this.HandlePdu(type, pdu);
            }
            catch (Exception ex)
            {
                MeshLog.Write($"Mesh: notify handling failed: {ex.Message}");
            }
        }

        private void HandlePdu(Int32 type, Byte[] pdu)
        {
            switch (type)
            {
                case MeshCrypto.ProxyTypeBeacon:
                    // Secure Network Beacon: [0x01, flags, networkId(8), ivIndex(4), auth(8)]
                    if (pdu.Length >= 14 && pdu[0] == 0x01)
                    {
                        var iv = (UInt32)((pdu[10] << 24) | (pdu[11] << 16) | (pdu[12] << 8) | pdu[13]);
                        if (iv != this._state.IvIndex)
                        {
                            MeshLog.Write($"Mesh: IV index {iv}");
                            this._state.IvIndex = iv;
                            this.SaveState();
                        }

                        this._beacon?.TrySetResult(true);
                    }

                    break;

                case MeshCrypto.ProxyTypeConfig:
                    this._filterStatus?.TrySetResult(true);
                    break;

                case MeshCrypto.ProxyTypeNetwork:
                    var access = MeshCrypto.TryDecryptAccess(this._keys, pdu, this._state.IvIndex, out var src, out _);
                    if (access != null && access.Length >= 11 && access[0] == Telink.Opcode)
                    {
                        var st = Telink.Decode(access.AsSpan(1, 10));
                        if (st != null)
                        {
                            this.StatusReceived?.Invoke(src, st);
                        }
                    }

                    break;
            }
        }

        private void OnConnectionStatusChanged(BluetoothLEDevice sender, Object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected && this._ready)
            {
                MeshLog.Write("Mesh: light disconnected; will reconnect on next command");
                this._ready = false;
                this.ConnectionChanged?.Invoke(false);
            }
        }

        public static async Task<UInt64> ScanForProxyAsync(ISet<UInt64> preferred, TimeSpan timeout)
        {
            var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            var tcs = new TaskCompletionSource<UInt64>(TaskCreationOptions.RunContinuationsAsynchronously);
            UInt64 anyProxy = 0;
            watcher.Received += (s, e) =>
            {
                var isProxy = e.Advertisement.ServiceUuids.Contains(ProxyService);
                if (preferred.Contains(e.BluetoothAddress))
                {
                    tcs.TrySetResult(e.BluetoothAddress);
                }
                else if (isProxy && anyProxy == 0)
                {
                    MeshLog.Write($"Mesh: saw mesh proxy {FormatMac(e.BluetoothAddress)} \"{e.Advertisement.LocalName}\"");
                    anyProxy = e.BluetoothAddress;
                }
            };
            watcher.Start();
            await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            watcher.Stop();
            return tcs.Task.IsCompleted ? tcs.Task.Result : anyProxy;
        }

        public static UInt64 ParseMac(String mac) => Convert.ToUInt64(mac.Replace(":", "").Replace("-", "").Trim(), 16);

        public static String FormatMac(UInt64 a) =>
            String.Join(":", Enumerable.Range(0, 6).Select(i => ((a >> (8 * (5 - i))) & 0xff).ToString("X2")));

        private void Teardown()
        {
            this._ready = false;
            try
            {
                if (this._out != null)
                {
                    this._out.ValueChanged -= this.OnNotify;
                }

                if (this._device != null)
                {
                    this._device.ConnectionStatusChanged -= this.OnConnectionStatusChanged;
                }

                this._session?.Dispose();
                this._device?.Dispose();
            }
            catch
            {
            }

            this._session = null;
            this._device = null;
            this._in = null;
            this._out = null;
        }

        public void Dispose()
        {
            this.SaveState();
            this.Teardown();
        }
    }
}
