using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using iBridge.Core.Errors;
using iBridge.Protocol;
using iBridge.Protocol.Security;

namespace iBridge.Discovery;

public sealed class TlsTransportConnection : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;
    public SslStream SslStream { get; }
    public string PeerSpkiSha256 { get; }

    internal TlsTransportConnection(TcpClient tcpClient, SslStream sslStream, string peerSpkiSha256)
    {
        _tcpClient = tcpClient;
        SslStream = sslStream;
        PeerSpkiSha256 = peerSpkiSha256;
    }

    public async Task<ControlResponseEnvelope> SendControlAsync(
        string command,
        object? body = null,
        string? sessionToken = null,
        CancellationToken cancellationToken = default)
    {
        var reqId = Guid.NewGuid().ToString("N");
        var bodyElement = body is null
            ? (System.Text.Json.JsonElement?)null
            : System.Text.Json.JsonSerializer.SerializeToElement(body, ProtocolJson.Options);

        var envelope = new ControlEnvelope(command, reqId, bodyElement, sessionToken);
        var bytes = ProtocolJson.Serialize(envelope);

        await FrameCodec.WriteFrameAsync(
            SslStream,
            FrameType.ControlRequest,
            streamId: 0,
            bytes,
            bytes.Length > 1024 ? FrameFlags.ZstdCompressed : FrameFlags.None,
            cancellationToken).ConfigureAwait(false);

        var frame = await FrameCodec.ReadFrameAsync(SslStream, cancellationToken).ConfigureAwait(false)
            ?? throw new IBridgeException(IBridgeErrorCode.TransferInterrupted, "Connection closed before control response.");

        if (frame.Type == FrameType.Error)
        {
            var err = ProtocolJson.Deserialize<ControlResponseEnvelope>(frame.Payload);
            throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, err.ErrorMessage ?? err.ErrorCode);
        }

        if (frame.Type != FrameType.ControlResponse)
        {
            throw new InvalidDataException($"Expected ControlResponse frame, got {frame.Type}.");
        }

        return ProtocolJson.Deserialize<ControlResponseEnvelope>(frame.Payload);
    }

    public async ValueTask DisposeAsync()
    {
        await SslStream.DisposeAsync().ConfigureAwait(false);
        _tcpClient.Dispose();
    }
}

public static class TlsTransportClient
{
    public static async Task<TlsTransportConnection> ConnectAsync(
        string host,
        int port,
        X509Certificate2 clientCertificate,
        string? expectedPeerSpkiSha256,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));

        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            tcp.NoDelay = true;

            string? capturedPeerSpki = null;
            var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    using var x509 = cert as X509Certificate2 ?? new X509Certificate2(cert);
                    capturedPeerSpki = PairingCrypto.ComputeSpkiSha256(x509);

                    if (!string.IsNullOrWhiteSpace(expectedPeerSpkiSha256))
                    {
                        return string.Equals(
                            capturedPeerSpki,
                            expectedPeerSpkiSha256,
                            StringComparison.OrdinalIgnoreCase);
                    }

                    // Pairing mode: leaf SPKI is captured and subsequently bound to PIN HMAC.
                    return true;
                });

            var clientAuthOptions = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                ClientCertificates = new X509CertificateCollection { clientCertificate },
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            await ssl.AuthenticateAsClientAsync(clientAuthOptions, timeoutCts.Token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(capturedPeerSpki))
            {
                throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "Peer presented no certificate.");
            }

            return new TlsTransportConnection(tcp, ssl, capturedPeerSpki);
        }
        catch (AuthenticationException ex)
        {
            tcp.Dispose();
            throw new IBridgeException(IBridgeErrorCode.UnauthorizedDevice, "TLS peer verification failed", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new IBridgeException(IBridgeErrorCode.ConnectionTimeout, $"{host}:{port}", ex);
        }
        catch (SocketException ex)
        {
            tcp.Dispose();
            throw new IBridgeException(IBridgeErrorCode.ConnectionTimeout, ex.Message, ex);
        }
    }
}
