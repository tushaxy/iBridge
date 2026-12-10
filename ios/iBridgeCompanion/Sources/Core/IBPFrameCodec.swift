import Foundation
import CryptoKit

public enum IBPFrameType: UInt8, Sendable {
    case controlRequest = 0x01
    case controlResponse = 0x02
    case chunkHeader = 0x03
    case chunkPayload = 0x04
    case chunkAck = 0x05
    case heartbeat = 0x06
    case error = 0x7F
}

public struct IBPFrameFlags: OptionSet, Sendable {
    public let rawValue: UInt16
    public init(rawValue: UInt16) { self.rawValue = rawValue }

    public static let zstdCompressed = IBPFrameFlags(rawValue: 1 << 0)
    public static let finalFrame = IBPFrameFlags(rawValue: 1 << 1)
}

public struct IBPFrame: Sendable {
    public let type: IBPFrameType
    public let flags: IBPFrameFlags
    public let streamId: UInt32
    public let payload: Data

    public init(type: IBPFrameType, flags: IBPFrameFlags = [], streamId: UInt32 = 0, payload: Data) {
        self.type = type
        self.flags = flags
        self.streamId = streamId
        self.payload = payload
    }
}

public enum IBPCodecError: Error {
    case invalidHeaderLength
    case invalidMagic
    case unsupportedVersion(UInt8)
    case unknownFrameType(UInt8)
    case payloadTooLarge(UInt32)
    case incompletePayload
}

public enum IBPFrameCodec {
    public static let headerSize = 16
    public static let protocolVersion: UInt8 = 0x01
    public static let maxPayloadBytes: UInt32 = 16 * 1024 * 1024
    private static let magic: [UInt8] = [0x49, 0x42, 0x52, 0x31] // "IBR1"

    public static func encode(_ frame: IBPFrame) throws -> Data {
        guard frame.payload.count <= Int(maxPayloadBytes) else {
            throw IBPCodecError.payloadTooLarge(UInt32(frame.payload.count))
        }

        var data = Data(capacity: headerSize + frame.payload.count)
        data.append(contentsOf: magic)
        data.append(protocolVersion)
        data.append(frame.type.rawValue)

        var flagsBE = frame.flags.rawValue.bigEndian
        data.append(Data(bytes: &flagsBE, count: 2))

        var streamBE = frame.streamId.bigEndian
        data.append(Data(bytes: &streamBE, count: 4))

        var lenBE = UInt32(frame.payload.count).bigEndian
        data.append(Data(bytes: &lenBE, count: 4))

        data.append(frame.payload)
        return data
    }

    public static func decode(from buffer: inout Data) throws -> IBPFrame? {
        guard buffer.count >= headerSize else { return nil }

        let header = buffer.prefix(headerSize)
        guard Array(header.prefix(4)) == magic else {
            throw IBPCodecError.invalidMagic
        }

        let version = header[header.startIndex + 4]
        guard version == protocolVersion else {
            throw IBPCodecError.unsupportedVersion(version)
        }

        let rawType = header[header.startIndex + 5]
        guard let frameType = IBPFrameType(rawValue: rawType) else {
            throw IBPCodecError.unknownFrameType(rawType)
        }

        let rawFlags = UInt16(header[header.startIndex + 6]) << 8 | UInt16(header[header.startIndex + 7])
        let streamId = (UInt32(header[header.startIndex + 8]) << 24)
            | (UInt32(header[header.startIndex + 9]) << 16)
            | (UInt32(header[header.startIndex + 10]) << 8)
            | UInt32(header[header.startIndex + 11])
        let payloadLength = (UInt32(header[header.startIndex + 12]) << 24)
            | (UInt32(header[header.startIndex + 13]) << 16)
            | (UInt32(header[header.startIndex + 14]) << 8)
            | UInt32(header[header.startIndex + 15])

        guard payloadLength <= maxPayloadBytes else {
            throw IBPCodecError.payloadTooLarge(payloadLength)
        }

        let totalSize = headerSize + Int(payloadLength)
        guard buffer.count >= totalSize else { return nil }

        let payloadStart = buffer.index(buffer.startIndex, offsetBy: headerSize)
        let payloadEnd = buffer.index(payloadStart, offsetBy: Int(payloadLength))
        let payload = Data(buffer[payloadStart..<payloadEnd])
        buffer.removeSubrange(buffer.startIndex..<payloadEnd)

        return IBPFrame(
            type: frameType,
            flags: IBPFrameFlags(rawValue: rawFlags),
            streamId: streamId,
            payload: payload
        )
    }
}
