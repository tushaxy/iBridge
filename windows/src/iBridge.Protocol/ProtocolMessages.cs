using System.Text.Json;
using System.Text.Json.Serialization;
using iBridge.Core.Models;

namespace iBridge.Protocol;

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Deserialize<T>(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<T>(utf8, Options)
        ?? throw new InvalidDataException($"Failed to deserialize {typeof(T).Name}.");
}

public sealed record ControlEnvelope(
    string Command,
    string RequestId,
    JsonElement? Body = null,
    string? SessionToken = null);

public sealed record ControlResponseEnvelope(
    string RequestId,
    bool Ok,
    JsonElement? Body = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record HelloRequest(
    string ClientName,
    string ClientVersion,
    int MaxChunkSize,
    string[] SupportedCodecs);

public sealed record HelloResponse(
    string DeviceId,
    string DeviceName,
    string ModelName,
    string OsVersion,
    string ProtocolVersion,
    int MaxChunkSize,
    string[] SupportedCodecs);

public sealed record PairInitRequest(
    string ClientDeviceId,
    string ClientName,
    string ClientSpkiSha256,
    string ClientNonceBase64);

public sealed record PairInitResponse(
    string ChallengeId,
    string ServerDeviceId,
    string ServerSpkiSha256,
    string ServerNonceBase64,
    DateTimeOffset ExpiresAtUtc);

public sealed record PairProveRequest(
    string ChallengeId,
    string ClientProofBase64);

public sealed record PairCompleteResponse(
    bool Paired,
    string ServerProofBase64,
    string SessionToken,
    DateTimeOffset SessionExpiresUtc,
    string? ErrorCode = null);

public sealed record AuthSessionRequest(
    string ClientDeviceId,
    string ClientSpkiSha256,
    string NonceBase64,
    string SignatureBase64);

public sealed record AuthSessionResponse(
    bool Authenticated,
    string SessionToken,
    DateTimeOffset ExpiresAtUtc);

public sealed record DeviceInfoResponse(
    string DeviceId,
    string DeviceName,
    string ModelName,
    string OsVersion,
    long? TotalStorageBytes,
    long? AvailableStorageBytes,
    DeviceCapabilities Capabilities);

public sealed record CategoryListResponse(
    IReadOnlyList<CategorySummary> Categories);

public sealed record ListItemsRequest(
    DataCategory Category,
    int Offset = 0,
    int Limit = 200,
    string? Search = null,
    DateTimeOffset? SinceUtc = null);

public sealed record ListItemsResponse(
    DataCategory Category,
    int TotalCount,
    IReadOnlyList<RemoteFileItem> Items);

public sealed record StartTransferRequest(
    string TransferId,
    string ItemId,
    int ChunkSize,
    long ResumeFromOffset,
    int[] VerifiedChunkIndices);

public sealed record StartTransferResponse(
    string TransferId,
    long FileTotalSize,
    string FileSha256,
    int ChunkSize);

public sealed record ChunkHeaderMessage(
    string TransferId,
    int ChunkIndex,
    long Offset,
    int Length,
    string ChunkSha256,
    long FileTotalSize,
    string? FileSha256 = null);

public sealed record ChunkAckMessage(
    string TransferId,
    int ChunkIndex,
    bool Ok,
    string? Error = null);
