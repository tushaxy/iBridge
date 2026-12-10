import Foundation
import CryptoKit
import Network
import Security
import UIKit

public protocol IBPCatalogDataSource: Sendable {
    func deviceInfo(deviceId: String) -> [String: AnyCodableValue]
    func categories() -> [[String: AnyCodableValue]]
    func listItems(category: String, offset: Int, limit: Int) -> (total: Int, items: [RemoteFileItemDTO])
    func streamItemChunks(itemId: String, chunkSize: Int, onChunk: @escaping (Data) async throws -> Void) async throws
    func computeItemSha256(itemId: String) async throws -> String
}

public final class IBPServer: @unchecked Sendable {
    private final class ReceiveBufferState: @unchecked Sendable {
        private let lock = NSLock()
        private var data = Data()

        func appendAndDecodeFrames(_ chunk: Data) -> [IBPFrame] {
            lock.lock()
            defer { lock.unlock() }
            data.append(chunk)
            var frames: [IBPFrame] = []
            while let frame = try? IBPFrameCodec.decode(from: &data) {
                frames.append(frame)
            }
            return frames
        }
    }

    private let keychain: KeychainStore
    private let deviceId: String
    private let serverSpkiSha256: String
    private let tlsIdentity: SecIdentity?
    private let dataSource: IBPCatalogDataSource
    private let pinProvider: @Sendable () -> String

    private var challenges: [String: (pin: String, clientNonce: Data, serverNonce: Data, clientSpki: String, expires: Date, attempts: Int)] = [:]
    private var trustedClientSpkis: Set<String> = []
    private var activeSessions: [String: Date] = [:]
    private let lock = NSLock()

    public init(
        keychain: KeychainStore = KeychainStore(),
        dataSource: IBPCatalogDataSource,
        pinProvider: @escaping @Sendable () -> String
    ) {
        self.keychain = keychain
        self.dataSource = dataSource
        self.pinProvider = pinProvider

        if let savedId = keychain.getData(forKey: "device_id"),
           let str = String(data: savedId, encoding: .utf8) {
            self.deviceId = str
        } else {
            let newId = UUID().uuidString.lowercased()
            try? keychain.setData(Data(newId.utf8), forKey: "device_id")
            self.deviceId = newId
        }

        if let savedPeers = keychain.getData(forKey: "trusted_peers"),
           let peers = try? JSONDecoder().decode([String].self, from: savedPeers) {
            self.trustedClientSpkis = Set(peers)
        }

        if let idBundle = TlsIdentityStore.loadOrCreateIdentity(keychain: keychain) {
            self.tlsIdentity = idBundle.identity
            self.serverSpkiSha256 = idBundle.spkiSha256
        } else {
            self.tlsIdentity = nil
            let seed = SHA256.hash(data: Data(deviceId.utf8))
            self.serverSpkiSha256 = seed.map { String(format: "%02x", $0) }.joined()
        }
    }

    public var fingerprintPrefix: String { String(serverSpkiSha256.prefix(8)) }
    public var currentDeviceId: String { deviceId }

    public func makeTlsParameters() -> NWParameters {
        let tlsOptions = NWProtocolTLS.Options()
        if let tlsIdentity, let nwIdentity = sec_identity_create(tlsIdentity) {
            sec_protocol_options_set_local_identity(tlsOptions.securityProtocolOptions, nwIdentity)
        }
        sec_protocol_options_set_peer_authentication_required(tlsOptions.securityProtocolOptions, false)
        sec_protocol_options_set_min_tls_protocol_version(tlsOptions.securityProtocolOptions, .TLSv12)
        sec_protocol_options_set_max_tls_protocol_version(tlsOptions.securityProtocolOptions, .TLSv13)
        return NWParameters(tls: tlsOptions, tcp: NWProtocolTCP.Options())
    }

    public func handleConnection(_ connection: NWConnection) {
        connection.start(queue: .global(qos: .userInitiated))
        let state = ReceiveBufferState()
        receiveLoop(connection: connection, state: state)
    }

    private func receiveLoop(connection: NWConnection, state: ReceiveBufferState) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, isComplete, error in
            guard let self else { return }
            if let data, !data.isEmpty {
                let frames = state.appendAndDecodeFrames(data)
                Task {
                    for frame in frames where frame.type == .controlRequest {
                        await self.dispatchControlFrame(frame, on: connection)
                    }
                    if !isComplete && error == nil {
                        self.receiveLoop(connection: connection, state: state)
                    } else {
                        connection.cancel()
                    }
                }
            } else if isComplete || error != nil {
                connection.cancel()
            }
        }
    }

    private func dispatchControlFrame(_ frame: IBPFrame, on connection: NWConnection) async {
        guard let envelope = try? JSONDecoder().decode(ControlEnvelope.self, from: frame.payload) else {
            return
        }

        switch envelope.command {
        case "PAIR_INIT":
            guard case let .object(body)? = envelope.body,
                  case let .string(cNonceB64)? = body["client_nonce_base64"],
                  case let .string(cSpki)? = body["client_spki_sha256"],
                  let cNonce = Data(base64Encoded: cNonceB64) else {
                await sendError(reqId: envelope.request_id, code: "BAD_REQUEST", msg: "Invalid PAIR_INIT", on: connection)
                return
            }

            let challengeId = UUID().uuidString.replacingOccurrences(of: "-", with: "")
            var sNonceBytes = [UInt8](repeating: 0, count: 32)
            _ = SecRandomCopyBytes(kSecRandomDefault, 32, &sNonceBytes)
            let sNonce = Data(sNonceBytes)
            let expires = Date().addingTimeInterval(120)

            lock.withLock {
                challenges[challengeId] = (pinProvider(), cNonce, sNonce, cSpki, expires, 0)
            }

            let iso = ISO8601DateFormatter().string(from: expires)
            let resp = PairInitResponse(
                challenge_id: challengeId,
                server_device_id: deviceId,
                server_spki_sha256: serverSpkiSha256,
                server_nonce_base64: sNonce.base64EncodedString(),
                expires_at_utc: iso
            )
            await sendOk(reqId: envelope.request_id, encodable: resp, on: connection)

        case "PAIR_PROVE":
            guard case let .object(body)? = envelope.body,
                  case let .string(chId)? = body["challenge_id"],
                  case let .string(proofB64)? = body["client_proof_base64"],
                  let proofData = Data(base64Encoded: proofB64) else {
                await sendError(reqId: envelope.request_id, code: "BAD_REQUEST", msg: "Invalid PAIR_PROVE", on: connection)
                return
            }

            let state = lock.withLock { challenges[chId] }
            guard var entry = state, Date() <= entry.expires else {
                await sendError(reqId: envelope.request_id, code: "EXPIRED", msg: "Challenge expired", on: connection)
                return
            }
            if entry.attempts >= 5 {
                await sendError(reqId: envelope.request_id, code: "LOCKED_OUT", msg: "Too many failed attempts", on: connection)
                return
            }

            let key = PairingCryptoSwift.derivePairingKey(pin: entry.pin, clientNonce: entry.clientNonce, serverNonce: entry.serverNonce)
            let valid = PairingCryptoSwift.verifyPairingProof(
                pairingKey: key,
                roleLabel: "client",
                firstFingerprintHex: entry.clientSpki,
                secondFingerprintHex: serverSpkiSha256,
                candidateProof: proofData
            )

            if !valid {
                entry.attempts += 1
                lock.withLock { challenges[chId] = entry }
                let code = entry.attempts >= 5 ? "LOCKED_OUT" : "INVALID_PIN"
                await sendError(reqId: envelope.request_id, code: code, msg: "Incorrect PIN", on: connection)
                return
            }

            let sProof = PairingCryptoSwift.computePairingProof(
                pairingKey: key,
                roleLabel: "server",
                firstFingerprintHex: serverSpkiSha256,
                secondFingerprintHex: entry.clientSpki
            )
            var tokBytes = [UInt8](repeating: 0, count: 32)
            _ = SecRandomCopyBytes(kSecRandomDefault, 32, &tokBytes)
            let token = Data(tokBytes).base64EncodedString()
            let sessExp = Date().addingTimeInterval(12 * 3600)

            lock.withLock {
                challenges.removeValue(forKey: chId)
                trustedClientSpkis.insert(entry.clientSpki.lowercased())
                activeSessions[token] = sessExp
                if let encodedPeers = try? JSONEncoder().encode(Array(trustedClientSpkis)) {
                    try? keychain.setData(encodedPeers, forKey: "trusted_peers")
                }
            }

            let complete = PairCompleteResponse(
                paired: true,
                server_proof_base64: sProof.base64EncodedString(),
                session_token: token,
                session_expires_utc: ISO8601DateFormatter().string(from: sessExp),
                error_code: nil
            )
            await sendOk(reqId: envelope.request_id, encodable: complete, on: connection)

        case "AUTH_SESSION":
            guard case let .object(body)? = envelope.body,
                  case let .string(cSpki)? = body["client_spki_sha256"] else {
                await sendError(reqId: envelope.request_id, code: "UNAUTHORIZED", msg: "Missing SPKI", on: connection)
                return
            }
            let isTrusted = lock.withLock { trustedClientSpkis.contains(cSpki.lowercased()) }
            guard isTrusted else {
                await sendError(reqId: envelope.request_id, code: "UNAUTHORIZED", msg: "Device not paired", on: connection)
                return
            }

            var tokBytes = [UInt8](repeating: 0, count: 32)
            _ = SecRandomCopyBytes(kSecRandomDefault, 32, &tokBytes)
            let token = Data(tokBytes).base64EncodedString()
            let sessExp = Date().addingTimeInterval(12 * 3600)
            lock.withLock { activeSessions[token] = sessExp }

            let authBody: [String: AnyCodableValue] = [
                "authenticated": .bool(true),
                "session_token": .string(token),
                "expires_at_utc": .string(ISO8601DateFormatter().string(from: sessExp))
            ]
            await sendOkValue(reqId: envelope.request_id, value: .object(authBody), on: connection)

        default:
            let validSession = lock.withLock { () -> Bool in
                guard let tok = envelope.session_token, let exp = activeSessions[tok] else { return false }
                return Date() <= exp
            }
            guard validSession else {
                await sendError(reqId: envelope.request_id, code: "UNAUTHORIZED", msg: "Invalid or expired session", on: connection)
                return
            }

            switch envelope.command {
            case "GET_DEVICE_INFO":
                await sendOkValue(reqId: envelope.request_id, value: .object(dataSource.deviceInfo(deviceId: deviceId)), on: connection)

            case "LIST_CATEGORIES":
                let cats = dataSource.categories().map { AnyCodableValue.object($0) }
                await sendOkValue(reqId: envelope.request_id, value: .object(["categories": .array(cats)]), on: connection)

            case "LIST_ITEMS":
                var cat = "photos"
                var offset = 0
                var limit = 500
                if case let .object(o)? = envelope.body {
                    if case let .string(c)? = o["category"] { cat = c }
                    if case let .int(off)? = o["offset"] { offset = max(0, Int(off)) }
                    if case let .int(lim)? = o["limit"] { limit = max(1, min(2000, Int(lim))) }
                }
                let result = dataSource.listItems(category: cat, offset: offset, limit: limit)
                let respObj: [String: AnyCodableValue] = [
                    "category": .string(cat),
                    "total_count": .int(Int64(result.total)),
                    "items": .array(result.items.map { dto in
                        .object([
                            "item_id": .string(dto.item_id),
                            "device_id": .string(dto.device_id),
                            "category": .string(dto.category),
                            "file_name": .string(dto.file_name),
                            "relative_path": .string(dto.relative_path),
                            "source_app": .string(dto.source_app),
                            "mime_type": .string(dto.mime_type),
                            "size_bytes": .int(dto.size_bytes),
                            "created_utc": .string(dto.created_utc),
                            "modified_utc": .string(dto.modified_utc)
                        ])
                    })
                ]
                await sendOkValue(reqId: envelope.request_id, value: .object(respObj), on: connection)

            case "START_TRANSFER":
                guard case let .object(body)? = envelope.body,
                      case let .string(txId)? = body["transfer_id"],
                      case let .string(itemId)? = body["item_id"] else {
                    await sendError(reqId: envelope.request_id, code: "BAD_REQUEST", msg: "Missing item_id", on: connection)
                    return
                }
                var reqChunkSize = 1024 * 1024
                if case let .int(cs)? = body["chunk_size"] {
                    reqChunkSize = max(65536, min(4 * 1024 * 1024, Int(cs)))
                }
                let chunkSize = reqChunkSize

                // Send initial response immediately, then stream with 1-chunk lookahead (<= 2 MB RAM)
                // so large 4K videos never stall or exhaust iPhone memory.
                await sendOkValue(reqId: envelope.request_id, value: .object([
                    "transfer_id": .string(txId),
                    "file_total_size": .int(0),
                    "file_sha256": .string(""),
                    "chunk_size": .int(Int64(chunkSize))
                ]), on: connection)

                var hasher = SHA256()
                var pendingChunk: Data? = nil
                var totalSent: Int64 = 0
                var chunkIndex = 0

                do {
                    try await dataSource.streamItemChunks(itemId: itemId, chunkSize: chunkSize) { chunk in
                        hasher.update(data: chunk)
                        if let ready = pendingChunk {
                            let offset = totalSent
                            totalSent += Int64(ready.count)
                            let chunkSha = SHA256.hash(data: ready).map { String(format: "%02x", $0) }.joined()
                            let hdr = ChunkHeaderMessage(
                                transfer_id: txId,
                                chunk_index: chunkIndex,
                                offset: offset,
                                length: ready.count,
                                chunk_sha256: chunkSha,
                                file_total_size: 0,
                                file_sha256: nil
                            )
                            if let hdrData = try? JSONEncoder().encode(hdr) {
                                await self.sendFrame(IBPFrame(type: .chunkHeader, flags: [], streamId: 1, payload: hdrData), on: connection)
                                await self.sendFrame(IBPFrame(type: .chunkPayload, flags: [], streamId: 1, payload: ready), on: connection)
                            }
                            chunkIndex += 1
                        }
                        pendingChunk = chunk
                    }

                    let fileSha = hasher.finalize().map { String(format: "%02x", $0) }.joined()
                    if let last = pendingChunk {
                        let offset = totalSent
                        totalSent += Int64(last.count)
                        let chunkSha = SHA256.hash(data: last).map { String(format: "%02x", $0) }.joined()
                        let hdr = ChunkHeaderMessage(
                            transfer_id: txId,
                            chunk_index: chunkIndex,
                            offset: offset,
                            length: last.count,
                            chunk_sha256: chunkSha,
                            file_total_size: totalSent,
                            file_sha256: fileSha
                        )
                        if let hdrData = try? JSONEncoder().encode(hdr) {
                            await sendFrame(IBPFrame(type: .chunkHeader, flags: [.finalFrame], streamId: 1, payload: hdrData), on: connection)
                            await sendFrame(IBPFrame(type: .chunkPayload, flags: [], streamId: 1, payload: last), on: connection)
                        }
                    } else {
                        await sendOkValue(reqId: envelope.request_id, value: .object([
                            "completed": .bool(true),
                            "file_sha256": .string(fileSha)
                        ]), on: connection)
                    }
                } catch {
                    await sendError(reqId: envelope.request_id, code: "TRANSFER_FAILED", msg: error.localizedDescription, on: connection)
                }

            default:
                await sendError(reqId: envelope.request_id, code: "UNKNOWN_COMMAND", msg: envelope.command, on: connection)
            }
        }
    }

    private func sendOk<T: Encodable>(reqId: String, encodable: T, on connection: NWConnection) async {
        guard let data = try? JSONEncoder().encode(encodable),
              let val = try? JSONDecoder().decode(AnyCodableValue.self, from: data) else { return }
        await sendOkValue(reqId: reqId, value: val, on: connection)
    }

    private func sendOkValue(reqId: String, value: AnyCodableValue, on connection: NWConnection) async {
        let env = ControlResponseEnvelope(request_id: reqId, ok: true, body: value, error_code: nil, error_message: nil)
        if let payload = try? JSONEncoder().encode(env) {
            await sendFrame(IBPFrame(type: .controlResponse, streamId: 0, payload: payload), on: connection)
        }
    }

    private func sendError(reqId: String, code: String, msg: String, on connection: NWConnection) async {
        let env = ControlResponseEnvelope(request_id: reqId, ok: false, body: nil, error_code: code, error_message: msg)
        if let payload = try? JSONEncoder().encode(env) {
            await sendFrame(IBPFrame(type: .controlResponse, streamId: 0, payload: payload), on: connection)
        }
    }

    private func sendFrame(_ frame: IBPFrame, on connection: NWConnection) async {
        guard let wire = try? IBPFrameCodec.encode(frame) else { return }
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            connection.send(content: wire, completion: .contentProcessed { _ in cont.resume() })
        }
    }
}
