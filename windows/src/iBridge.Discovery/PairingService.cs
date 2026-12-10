using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Data.Repositories;
using iBridge.Protocol;
using iBridge.Protocol.Security;

namespace iBridge.Discovery;

public sealed class PairingService : IPairingService
{
    private readonly DeviceRepository _deviceRepository;
    private readonly X509Certificate2 _clientCertificate;
    private readonly string _clientDeviceId;
    private readonly string _clientName;
    private readonly ConcurrentDictionary<string, PendingPairState> _pending = new();

    private sealed record PendingPairState(
        DiscoveredDevice Device,
        TlsTransportConnection Connection,
        byte[] ClientNonce,
        byte[] ServerNonce,
        string ServerSpkiSha256,
        DateTimeOffset ExpiresAtUtc);

    public PairingService(
        DeviceRepository deviceRepository,
        X509Certificate2 clientCertificate,
        string clientDeviceId,
        string? clientName = null)
    {
        _deviceRepository = deviceRepository;
        _clientCertificate = clientCertificate;
        _clientDeviceId = clientDeviceId;
        _clientName = clientName ?? Environment.MachineName;
    }

    public async Task<PairingSessionResult> BeginPairingAsync(
        DiscoveredDevice device,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(device.IpAddress) || device.Port is null or <= 0)
        {
            throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected, device.DeviceName);
        }

        var conn = await TlsTransportClient.ConnectAsync(
            device.IpAddress,
            device.Port.Value,
            _clientCertificate,
            expectedPeerSpkiSha256: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        try
        {
            var clientNonce = RandomNumberGenerator.GetBytes(32);
            var clientSpki = PairingCrypto.ComputeSpkiSha256(_clientCertificate);
            var req = new PairInitRequest(
                _clientDeviceId,
                _clientName,
                clientSpki,
                Convert.ToBase64String(clientNonce));

            var resp = await conn.SendControlAsync("PAIR_INIT", req, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!resp.Ok || resp.Body is null)
            {
                throw new IBridgeException(IBridgeErrorCode.IncorrectPairing, resp.ErrorMessage);
            }

            var init = resp.Body.Value.Deserialize<PairInitResponse>(ProtocolJson.Options)
                ?? throw new InvalidDataException("Invalid PAIR_INIT response.");

            if (!string.Equals(init.ServerSpkiSha256, conn.PeerSpkiSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "SPKI mismatch during PAIR_INIT");
            }

            var serverNonce = Convert.FromBase64String(init.ServerNonceBase64);
            _pending[init.ChallengeId] = new PendingPairState(
                device,
                conn,
                clientNonce,
                serverNonce,
                conn.PeerSpkiSha256,
                init.ExpiresAtUtc);

            return new PairingSessionResult(
                init.ChallengeId,
                device.DeviceId,
                conn.PeerSpkiSha256,
                init.ExpiresAtUtc);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<PairedDeviceRecord> CompletePairingAsync(
        DiscoveredDevice device,
        string pin,
        string sessionChallengeId,
        CancellationToken cancellationToken = default)
    {
        if (!_pending.TryGetValue(sessionChallengeId, out var state))
        {
            throw new IBridgeException(IBridgeErrorCode.PairingExpired, "Challenge not found.");
        }

        if (DateTimeOffset.UtcNow > state.ExpiresAtUtc)
        {
            _pending.TryRemove(sessionChallengeId, out _);
            await state.Connection.DisposeAsync().ConfigureAwait(false);
            throw new IBridgeException(IBridgeErrorCode.PairingExpired);
        }

        var clientSpki = PairingCrypto.ComputeSpkiSha256(_clientCertificate);
        var key = PairingCrypto.DerivePairingKey(pin.Trim(), state.ClientNonce, state.ServerNonce);
        var clientProof = PairingCrypto.ComputePairingProof(key, "client", clientSpki, state.ServerSpkiSha256);

        var resp = await state.Connection.SendControlAsync(
            "PAIR_PROVE",
            new PairProveRequest(sessionChallengeId, Convert.ToBase64String(clientProof)),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!resp.Ok || resp.Body is null)
        {
            if (string.Equals(resp.ErrorCode, "LOCKED_OUT", StringComparison.OrdinalIgnoreCase))
            {
                _pending.TryRemove(sessionChallengeId, out _);
                await state.Connection.DisposeAsync().ConfigureAwait(false);
                throw new IBridgeException(IBridgeErrorCode.PairingLockedOut, resp.ErrorMessage);
            }
            throw new IBridgeException(IBridgeErrorCode.IncorrectPairing, resp.ErrorMessage);
        }

        var complete = resp.Body.Value.Deserialize<PairCompleteResponse>(ProtocolJson.Options)
            ?? throw new InvalidDataException("Invalid PAIR_COMPLETE response.");

        if (!complete.Paired)
        {
            throw new IBridgeException(IBridgeErrorCode.IncorrectPairing, complete.ErrorCode);
        }

        var serverProof = Convert.FromBase64String(complete.ServerProofBase64);
        if (!PairingCrypto.VerifyPairingProof(key, "server", state.ServerSpkiSha256, clientSpki, serverProof))
        {
            throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "Invalid server pairing proof.");
        }

        var record = new PairedDeviceRecord
        {
            DeviceId = device.DeviceId,
            DeviceName = device.DeviceName,
            ModelName = device.ModelName,
            OsVersion = device.OsVersion,
            PeerSpkiSha256 = state.ServerSpkiSha256,
            UsbSerial = device.UsbSerial,
            PairedAtUtc = DateTimeOffset.UtcNow,
            LastConnectedUtc = DateTimeOffset.UtcNow,
            IsTrusted = true
        };

        var protectedToken = Convert.ToBase64String(PairingCrypto.ProtectSecretString(complete.SessionToken));
        _deviceRepository.SavePairedDevice(record, protectedToken);

        _pending.TryRemove(sessionChallengeId, out _);
        await state.Connection.DisposeAsync().ConfigureAwait(false);
        return record;
    }

    public Task<bool> UnpairAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_deviceRepository.RemovePairedDevice(deviceId));
    }
}
