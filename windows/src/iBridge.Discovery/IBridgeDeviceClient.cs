using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data.Repositories;
using iBridge.Protocol;
using iBridge.Protocol.Security;

namespace iBridge.Discovery;

public sealed class IBridgeDeviceClient : IAsyncDisposable
{
    private readonly TlsTransportConnection _connection;
    private readonly string _sessionToken;

    private IBridgeDeviceClient(TlsTransportConnection connection, string sessionToken)
    {
        _connection = connection;
        _sessionToken = sessionToken;
    }

    public static async Task<IBridgeDeviceClient> ConnectAuthenticatedAsync(
        DiscoveredDevice device,
        DeviceRepository deviceRepository,
        X509Certificate2 clientCertificate,
        CancellationToken cancellationToken = default)
    {
        var paired = deviceRepository.GetPairedDevice(device.DeviceId)
            ?? throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "Device is not paired.");

        if (!paired.IsTrusted)
        {
            throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "Device trust was revoked.");
        }

        if (string.IsNullOrWhiteSpace(device.IpAddress) || device.Port is null or <= 0)
        {
            throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected, device.DeviceName);
        }

        var conn = await TlsTransportClient.ConnectAsync(
            device.IpAddress,
            device.Port.Value,
            clientCertificate,
            paired.PeerSpkiSha256,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        try
        {
            var nonce = RandomNumberGenerator.GetBytes(32);
            using var ecdsa = clientCertificate.GetECDsaPrivateKey()
                ?? throw new InvalidOperationException("Client certificate missing ECDSA private key.");
            var sig = ecdsa.SignData(nonce, HashAlgorithmName.SHA256);

            var authReq = new AuthSessionRequest(
                device.DeviceId,
                PairingCrypto.ComputeSpkiSha256(clientCertificate),
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(sig));

            var resp = await conn.SendControlAsync("AUTH_SESSION", authReq, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!resp.Ok || resp.Body is null)
            {
                throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, resp.ErrorMessage);
            }

            var auth = resp.Body.Value.Deserialize<AuthSessionResponse>(ProtocolJson.Options)
                ?? throw new InvalidDataException("Invalid AUTH_SESSION response.");

            if (!auth.Authenticated || string.IsNullOrWhiteSpace(auth.SessionToken))
            {
                throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "Session rejected.");
            }

            return new IBridgeDeviceClient(conn, auth.SessionToken);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<DeviceInfoResponse> GetDeviceInfoAsync(CancellationToken ct = default)
    {
        var resp = await _connection.SendControlAsync("GET_DEVICE_INFO", sessionToken: _sessionToken, cancellationToken: ct)
            .ConfigureAwait(false);
        if (!resp.Ok || resp.Body is null)
            throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, resp.ErrorMessage);
        return resp.Body.Value.Deserialize<DeviceInfoResponse>(ProtocolJson.Options)!;
    }

    public async Task<IReadOnlyList<CategorySummary>> ListCategoriesAsync(CancellationToken ct = default)
    {
        var resp = await _connection.SendControlAsync("LIST_CATEGORIES", sessionToken: _sessionToken, cancellationToken: ct)
            .ConfigureAwait(false);
        if (!resp.Ok || resp.Body is null)
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, resp.ErrorMessage);
        return resp.Body.Value.Deserialize<CategoryListResponse>(ProtocolJson.Options)!.Categories;
    }

    public async Task<ListItemsResponse> ListItemsAsync(ListItemsRequest req, CancellationToken ct = default)
    {
        var resp = await _connection.SendControlAsync("LIST_ITEMS", req, _sessionToken, ct)
            .ConfigureAwait(false);
        if (!resp.Ok || resp.Body is null)
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, resp.ErrorMessage);
        return resp.Body.Value.Deserialize<ListItemsResponse>(ProtocolJson.Options)!;
    }

    public async Task<StartTransferResponse> StartAndStreamFileAsync(
        StartTransferRequest req,
        Func<ChunkHeaderMessage, ReadOnlyMemory<byte>, Task> onChunkVerified,
        CancellationToken ct = default)
    {
        var resp = await _connection.SendControlAsync("START_TRANSFER", req, _sessionToken, ct)
            .ConfigureAwait(false);
        if (!resp.Ok || resp.Body is null)
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, resp.ErrorMessage);

        var startResp = resp.Body.Value.Deserialize<StartTransferResponse>(ProtocolJson.Options)!;

        while (true)
        {
            var hdrFrame = await FrameCodec.ReadFrameAsync(_connection.SslStream, ct).ConfigureAwait(false)
                ?? throw new IBridgeException(IBridgeErrorCode.TransferInterrupted);

            if (hdrFrame.Type == FrameType.ControlResponse)
            {
                // Transfer completion sentinel
                break;
            }

            if (hdrFrame.Type != FrameType.ChunkHeader)
            {
                throw new InvalidDataException($"Expected ChunkHeader, received {hdrFrame.Type}");
            }

            var header = ProtocolJson.Deserialize<ChunkHeaderMessage>(hdrFrame.Payload);
            var payloadFrame = await FrameCodec.ReadFrameAsync(_connection.SslStream, ct).ConfigureAwait(false)
                ?? throw new IBridgeException(IBridgeErrorCode.TransferInterrupted);

            if (payloadFrame.Type != FrameType.ChunkPayload)
            {
                throw new InvalidDataException($"Expected ChunkPayload, received {payloadFrame.Type}");
            }

            var actualChunkSha = Convert.ToHexStringLower(SHA256.HashData(payloadFrame.Payload));
            if (!string.Equals(actualChunkSha, header.ChunkSha256, StringComparison.OrdinalIgnoreCase))
            {
                var nack = ProtocolJson.Serialize(new ChunkAckMessage(header.TransferId, header.ChunkIndex, false, "Chunk SHA-256 mismatch"));
                await FrameCodec.WriteFrameAsync(_connection.SslStream, FrameType.ChunkAck, hdrFrame.StreamId, nack, cancellationToken: ct)
                    .ConfigureAwait(false);
                throw new IBridgeException(IBridgeErrorCode.IntegrityVerificationFailed, $"Chunk {header.ChunkIndex}");
            }

            await onChunkVerified(header, payloadFrame.Payload).ConfigureAwait(false);

            var ack = ProtocolJson.Serialize(new ChunkAckMessage(header.TransferId, header.ChunkIndex, true));
            await FrameCodec.WriteFrameAsync(_connection.SslStream, FrameType.ChunkAck, hdrFrame.StreamId, ack, cancellationToken: ct)
                .ConfigureAwait(false);

            if ((hdrFrame.Flags & FrameFlags.FinalFrame) != 0)
            {
                break;
            }
        }

        return startResp;
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
