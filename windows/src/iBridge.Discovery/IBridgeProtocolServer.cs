using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using iBridge.Core.Models;
using iBridge.Protocol;
using iBridge.Protocol.Security;

namespace iBridge.Discovery;

public interface IDeviceCatalogProvider
{
    DeviceInfoResponse GetDeviceInfo();
    IReadOnlyList<CategorySummary> GetCategories();
    ListItemsResponse ListItems(ListItemsRequest request);
    Task<Stream> OpenItemStreamAsync(string itemId, CancellationToken ct);
    Task<string> ComputeItemSha256Async(string itemId, CancellationToken ct);
}

public sealed class IBridgeProtocolServer : IAsyncDisposable
{
    private readonly X509Certificate2 _serverCertificate;
    private readonly IDeviceCatalogProvider _catalogProvider;
    private readonly Func<string> _pinProvider;
    private readonly ConcurrentDictionary<string, string> _trustedClients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string Pin, byte[] ClientNonce, byte[] ServerNonce, string ClientSpki, DateTimeOffset Expires, int FailedAttempts)> _challenges = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _activeSessions = new();
    private readonly TcpListener _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public int ListeningPort { get; }
    public string ServerSpkiSha256 { get; }

    public IBridgeProtocolServer(
        X509Certificate2 serverCertificate,
        IDeviceCatalogProvider catalogProvider,
        Func<string> pinProvider,
        int port = 0)
    {
        _serverCertificate = serverCertificate;
        _catalogProvider = catalogProvider;
        _pinProvider = pinProvider;
        ServerSpkiSha256 = PairingCrypto.ComputeSpkiSha256(serverCertificate);
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using var _ = tcp;
        string? clientSpki = null;

        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, cert, _, _) =>
            {
                if (cert is null) return false;
                using var x509 = cert as X509Certificate2 ?? new X509Certificate2(cert);
                clientSpki = PairingCrypto.ComputeSpkiSha256(x509);
                return true;
            });

        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = _serverCertificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            var frame = await FrameCodec.ReadFrameAsync(ssl, ct).ConfigureAwait(false);
            if (frame is null) break;
            if (frame.Type != FrameType.ControlRequest) continue;

            var req = ProtocolJson.Deserialize<ControlEnvelope>(frame.Payload);
            await DispatchCommandAsync(ssl, req, clientSpki ?? string.Empty, ct).ConfigureAwait(false);
        }
    }

    private async Task DispatchCommandAsync(SslStream ssl, ControlEnvelope req, string clientSpki, CancellationToken ct)
    {
        switch (req.Command)
        {
            case "PAIR_INIT":
            {
                var body = req.Body!.Value.Deserialize<PairInitRequest>(ProtocolJson.Options)!;
                var challengeId = Guid.NewGuid().ToString("N");
                var serverNonce = RandomNumberGenerator.GetBytes(32);
                var expires = DateTimeOffset.UtcNow.AddSeconds(120);
                var pin = _pinProvider();
                _challenges[challengeId] = (pin, Convert.FromBase64String(body.ClientNonceBase64), serverNonce, body.ClientSpkiSha256, expires, 0);

                var info = _catalogProvider.GetDeviceInfo();
                var resp = new PairInitResponse(challengeId, info.DeviceId, ServerSpkiSha256, Convert.ToBase64String(serverNonce), expires);
                await SendOkAsync(ssl, req.RequestId, resp, ct).ConfigureAwait(false);
                break;
            }
            case "PAIR_PROVE":
            {
                var body = req.Body!.Value.Deserialize<PairProveRequest>(ProtocolJson.Options)!;
                if (!_challenges.TryGetValue(body.ChallengeId, out var ch))
                {
                    await SendErrAsync(ssl, req.RequestId, "EXPIRED", "Challenge expired or unknown", ct).ConfigureAwait(false);
                    return;
                }
                if (ch.FailedAttempts >= 5)
                {
                    await SendErrAsync(ssl, req.RequestId, "LOCKED_OUT", "Too many failed pairing attempts", ct).ConfigureAwait(false);
                    return;
                }

                var key = PairingCrypto.DerivePairingKey(ch.Pin, ch.ClientNonce, ch.ServerNonce);
                var proofBytes = Convert.FromBase64String(body.ClientProofBase64);
                if (!PairingCrypto.VerifyPairingProof(key, "client", ch.ClientSpki, ServerSpkiSha256, proofBytes))
                {
                    var nextAttempts = ch.FailedAttempts + 1;
                    _challenges[body.ChallengeId] = ch with { FailedAttempts = nextAttempts };
                    var errCode = nextAttempts >= 5 ? "LOCKED_OUT" : "INVALID_PIN";
                    await SendErrAsync(ssl, req.RequestId, errCode, "Incorrect PIN", ct).ConfigureAwait(false);
                    return;
                }

                _trustedClients[ch.ClientSpki] = ch.ClientSpki;
                _challenges.TryRemove(body.ChallengeId, out _);

                var serverProof = PairingCrypto.ComputePairingProof(key, "server", ServerSpkiSha256, ch.ClientSpki);
                var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var exp = DateTimeOffset.UtcNow.AddHours(12);
                _activeSessions[token] = exp;

                await SendOkAsync(ssl, req.RequestId, new PairCompleteResponse(true, Convert.ToBase64String(serverProof), token, exp), ct).ConfigureAwait(false);
                break;
            }
            case "AUTH_SESSION":
            {
                var body = req.Body!.Value.Deserialize<AuthSessionRequest>(ProtocolJson.Options)!;
                if (!_trustedClients.ContainsKey(clientSpki) || !string.Equals(clientSpki, body.ClientSpkiSha256, StringComparison.OrdinalIgnoreCase))
                {
                    await SendErrAsync(ssl, req.RequestId, "UNAUTHORIZED", "Device is not paired", ct).ConfigureAwait(false);
                    return;
                }

                var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var exp = DateTimeOffset.UtcNow.AddHours(12);
                _activeSessions[token] = exp;
                await SendOkAsync(ssl, req.RequestId, new AuthSessionResponse(true, token, exp), ct).ConfigureAwait(false);
                break;
            }
            default:
            {
                if (string.IsNullOrWhiteSpace(req.SessionToken) ||
                    !_activeSessions.TryGetValue(req.SessionToken, out var exp) ||
                    DateTimeOffset.UtcNow > exp)
                {
                    await SendErrAsync(ssl, req.RequestId, "UNAUTHORIZED", "Missing or expired session token", ct).ConfigureAwait(false);
                    return;
                }

                switch (req.Command)
                {
                    case "GET_DEVICE_INFO":
                        await SendOkAsync(ssl, req.RequestId, _catalogProvider.GetDeviceInfo(), ct).ConfigureAwait(false);
                        break;
                    case "LIST_CATEGORIES":
                        await SendOkAsync(ssl, req.RequestId, new CategoryListResponse(_catalogProvider.GetCategories()), ct).ConfigureAwait(false);
                        break;
                    case "LIST_ITEMS":
                        var listReq = req.Body!.Value.Deserialize<ListItemsRequest>(ProtocolJson.Options)!;
                        await SendOkAsync(ssl, req.RequestId, _catalogProvider.ListItems(listReq), ct).ConfigureAwait(false);
                        break;
                    case "START_TRANSFER":
                        await HandleStartTransferAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    default:
                        await SendErrAsync(ssl, req.RequestId, "UNKNOWN_COMMAND", req.Command, ct).ConfigureAwait(false);
                        break;
                }
                break;
            }
        }
    }

    private async Task HandleStartTransferAsync(SslStream ssl, ControlEnvelope req, CancellationToken ct)
    {
        var start = req.Body!.Value.Deserialize<StartTransferRequest>(ProtocolJson.Options)!;
        await using var source = await _catalogProvider.OpenItemStreamAsync(start.ItemId, ct).ConfigureAwait(false);
        var totalSize = source.Length;
        var fileSha = await _catalogProvider.ComputeItemSha256Async(start.ItemId, ct).ConfigureAwait(false);

        await SendOkAsync(ssl, req.RequestId, new StartTransferResponse(start.TransferId, totalSize, fileSha, start.ChunkSize), ct)
            .ConfigureAwait(false);

        var verifiedSet = new HashSet<int>(start.VerifiedChunkIndices);
        var chunkSize = Math.Clamp(start.ChunkSize, 65536, 4 * 1024 * 1024);
        var buffer = new byte[chunkSize];
        var chunkIndex = 0;
        long offset = 0;
        const uint streamId = 1;

        while (offset < totalSize)
        {
            var toRead = (int)Math.Min(chunkSize, totalSize - offset);
            if (verifiedSet.Contains(chunkIndex))
            {
                offset += toRead;
                chunkIndex++;
                continue;
            }

            source.Position = offset;
            var read = 0;
            while (read < toRead)
            {
                var n = await source.ReadAsync(buffer.AsMemory(read, toRead - read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }

            var chunkMemory = buffer.AsMemory(0, read);
            var chunkSha = Convert.ToHexStringLower(SHA256.HashData(chunkMemory.Span));
            var isFinal = offset + read >= totalSize;

            var hdr = ProtocolJson.Serialize(new ChunkHeaderMessage(
                start.TransferId, chunkIndex, offset, read, chunkSha, totalSize, isFinal ? fileSha : null));

            await FrameCodec.WriteFrameAsync(
                ssl,
                FrameType.ChunkHeader,
                streamId,
                hdr,
                isFinal ? FrameFlags.FinalFrame : FrameFlags.None,
                ct).ConfigureAwait(false);

            await FrameCodec.WriteFrameAsync(ssl, FrameType.ChunkPayload, streamId, chunkMemory, cancellationToken: ct)
                .ConfigureAwait(false);

            var ackFrame = await FrameCodec.ReadFrameAsync(ssl, ct).ConfigureAwait(false);
            if (ackFrame is null || ackFrame.Type != FrameType.ChunkAck) break;
            var ack = ProtocolJson.Deserialize<ChunkAckMessage>(ackFrame.Payload);
            if (!ack.Ok) break;

            offset += read;
            chunkIndex++;
        }

        if (totalSize == 0)
        {
            await SendOkAsync(ssl, req.RequestId, new { Completed = true }, ct).ConfigureAwait(false);
        }
    }

    private static async Task SendOkAsync(SslStream ssl, string reqId, object body, CancellationToken ct)
    {
        var el = JsonSerializer.SerializeToElement(body, ProtocolJson.Options);
        var resp = new ControlResponseEnvelope(reqId, true, el);
        await FrameCodec.WriteFrameAsync(ssl, FrameType.ControlResponse, 0, ProtocolJson.Serialize(resp), cancellationToken: ct)
            .ConfigureAwait(false);
    }

    private static async Task SendErrAsync(SslStream ssl, string reqId, string code, string msg, CancellationToken ct)
    {
        var resp = new ControlResponseEnvelope(reqId, false, null, code, msg);
        await FrameCodec.WriteFrameAsync(ssl, FrameType.ControlResponse, 0, ProtocolJson.Serialize(resp), cancellationToken: ct)
            .ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _listener.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
