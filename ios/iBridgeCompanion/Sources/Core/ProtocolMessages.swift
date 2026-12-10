import Foundation

public struct ControlEnvelope: Codable {
    public let command: String
    public let request_id: String
    public let body: AnyCodableValue?
    public let session_token: String?
}

public struct ControlResponseEnvelope: Codable {
    public let request_id: String
    public let ok: Bool
    public let body: AnyCodableValue?
    public let error_code: String?
    public let error_message: String?
}

public struct PairInitRequest: Codable {
    public let client_device_id: String
    public let client_name: String
    public let client_spki_sha256: String
    public let client_nonce_base64: String
}

public struct PairInitResponse: Codable {
    public let challenge_id: String
    public let server_device_id: String
    public let server_spki_sha256: String
    public let server_nonce_base64: String
    public let expires_at_utc: String
}

public struct PairProveRequest: Codable {
    public let challenge_id: String
    public let client_proof_base64: String
}

public struct PairCompleteResponse: Codable {
    public let paired: Bool
    public let server_proof_base64: String
    public let session_token: String
    public let session_expires_utc: String
    public let error_code: String?
}

public struct RemoteFileItemDTO: Codable, Sendable {
    public let item_id: String
    public let device_id: String
    public let category: String
    public let file_name: String
    public let relative_path: String
    public let source_app: String
    public let mime_type: String
    public let size_bytes: Int64
    public let created_utc: String
    public let modified_utc: String
    public let sha256: String?
    public let width: Int?
    public let height: Int?
    public let duration_seconds: Double?
}

public struct ChunkHeaderMessage: Codable {
    public let transfer_id: String
    public let chunk_index: Int
    public let offset: Int64
    public let length: Int
    public let chunk_sha256: String
    public let file_total_size: Int64
    public let file_sha256: String?
}

public struct ChunkAckMessage: Codable {
    public let transfer_id: String
    public let chunk_index: Int
    public let ok: Bool
    public let error: String?
}

public enum AnyCodableValue: Codable, Sendable {
    case string(String)
    case int(Int64)
    case double(Double)
    case bool(Bool)
    case array([AnyCodableValue])
    case object([String: AnyCodableValue])
    case null

    public init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { self = .null }
        else if let b = try? container.decode(Bool.self) { self = .bool(b) }
        else if let i = try? container.decode(Int64.self) { self = .int(i) }
        else if let d = try? container.decode(Double.self) { self = .double(d) }
        else if let s = try? container.decode(String.self) { self = .string(s) }
        else if let a = try? container.decode([AnyCodableValue].self) { self = .array(a) }
        else if let o = try? container.decode([String: AnyCodableValue].self) { self = .object(o) }
        else { throw DecodingError.dataCorruptedError(in: container, debugDescription: "Unsupported JSON value") }
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .string(let s): try container.encode(s)
        case .int(let i): try container.encode(i)
        case .double(let d): try container.encode(d)
        case .bool(let b): try container.encode(b)
        case .array(let a): try container.encode(a)
        case .object(let o): try container.encode(o)
        case .null: try container.encodeNil()
        }
    }
}
