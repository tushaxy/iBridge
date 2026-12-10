using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Data.Repositories;

namespace iBridge.Discovery;

public sealed class MdnsDiscoveryService : IDeviceDiscoveryService, IAsyncDisposable
{
    private static readonly IPEndPoint MdnsMulticastEndpoint = new(IPAddress.Parse("224.0.0.251"), 5353);
    private readonly DeviceRepository _deviceRepository;
    private readonly ConcurrentDictionary<string, (DiscoveredDevice Device, DateTimeOffset ExpiresUtc)> _devices = new();
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _probeTask;
    private UdpClient? _udpClient;

    public event EventHandler<IReadOnlyList<DiscoveredDevice>>? DevicesChanged;

    public MdnsDiscoveryService(DeviceRepository deviceRepository)
    {
        _deviceRepository = deviceRepository;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is not null) return Task.CompletedTask;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _udpClient = new UdpClient(AddressFamily.InterNetwork);
        _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
        _udpClient.JoinMulticastGroup(MdnsMulticastEndpoint.Address);

        _listenTask = Task.Run(() => ListenLoopAsync(_udpClient, _cts.Token), _cts.Token);
        _probeTask = Task.Run(() => ProbeAndPruneLoopAsync(_udpClient, _cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is null) return;
        _cts.Cancel();
        _udpClient?.Dispose();

        try
        {
            if (_listenTask is not null) await _listenTask.ConfigureAwait(false);
            if (_probeTask is not null) await _probeTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _udpClient = null;
        }
    }

    public IReadOnlyList<DiscoveredDevice> GetCurrentDevices() =>
        _devices.Values.Select(v => v.Device).OrderBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();

    public void IngestAnnouncement(ReadOnlySpan<byte> packet, IPAddress senderAddress)
    {
        var parsed = MdnsPacketCodec.TryParseAnnouncement(packet);
        if (parsed is null) return;

        var deviceId = parsed.TxtProperties.TryGetValue("device_id", out var id) && !string.IsNullOrWhiteSpace(id)
            ? id
            : parsed.ServiceInstanceName;

        var displayName = parsed.TxtProperties.TryGetValue("name", out var nm) && !string.IsNullOrWhiteSpace(nm)
            ? nm
            : parsed.ServiceInstanceName.Split('.')[0];

        var model = parsed.TxtProperties.GetValueOrDefault("model", "iPhone");
        var osVer = parsed.TxtProperties.GetValueOrDefault("ios_ver", string.Empty);
        var fpPrefix = parsed.TxtProperties.GetValueOrDefault("fp_prefix");

        var paired = _deviceRepository.GetPairedDevice(deviceId);
        var device = new DiscoveredDevice
        {
            DeviceId = deviceId,
            DeviceName = displayName,
            ModelName = model,
            OsVersion = osVer,
            ConnectionMode = ConnectionMode.WirelessWifi,
            ConnectionState = paired is { IsTrusted: true } ? DeviceConnectionState.Discovered : DeviceConnectionState.PairingRequired,
            IpAddress = (parsed.Address ?? senderAddress).ToString(),
            Port = parsed.Port,
            CertificateFingerprintPrefix = fpPrefix,
            IsPaired = paired is { IsTrusted: true },
            LastSeenUtc = DateTimeOffset.UtcNow,
            LastSuccessfulConnectionUtc = paired?.LastConnectedUtc,
            Capabilities = new DeviceCapabilities { SupportsWifiTransfer = true }
        };

        var ttl = parsed.Ttl > TimeSpan.FromSeconds(15) ? parsed.Ttl : TimeSpan.FromSeconds(90);
        _devices[deviceId] = (device, DateTimeOffset.UtcNow + ttl);
        _deviceRepository.UpsertDiscoveredDevice(device);
        DevicesChanged?.Invoke(this, GetCurrentDevices());
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                IngestAnnouncement(result.Buffer, result.RemoteEndPoint.Address);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ProbeAndPruneLoopAsync(UdpClient udp, CancellationToken ct)
    {
        var query = MdnsPacketCodec.BuildPtrQuery();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await udp.SendAsync(query, MdnsMulticastEndpoint, ct).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                var removedAny = false;
                foreach (var kv in _devices.ToArray())
                {
                    if (kv.Value.ExpiresUtc < now && _devices.TryRemove(kv.Key, out _))
                    {
                        removedAny = true;
                    }
                }
                if (removedAny)
                {
                    DevicesChanged?.Invoke(this, GetCurrentDevices());
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
