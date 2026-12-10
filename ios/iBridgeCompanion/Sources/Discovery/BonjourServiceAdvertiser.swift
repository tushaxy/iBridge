import Foundation
import Combine
import Network
import UIKit

@MainActor
public final class BonjourServiceAdvertiser: ObservableObject {
    @Published public private(set) var isAdvertising = false
    @Published public private(set) var listeningPort: UInt16 = 0

    private var listener: NWListener?

    public init() {}

    public func start(
        deviceId: String,
        certFingerprintPrefix: String,
        tlsParameters: NWParameters,
        onConnection: @escaping @Sendable (NWConnection) -> Void
    ) throws {
        stop()

        let txtRecord = NWTXTRecord([
            "proto": "1",
            "device_id": deviceId,
            "name": UIDevice.current.name,
            "model": UIDevice.current.model,
            "ios_ver": UIDevice.current.systemVersion,
            "fp_prefix": certFingerprintPrefix
        ])

        let newListener = try NWListener(using: tlsParameters)
        newListener.service = NWListener.Service(
            name: UIDevice.current.name,
            type: "_ibridge._tcp",
            txtRecord: txtRecord
        )

        newListener.stateUpdateHandler = { [weak self] state in
            Task { @MainActor in
                switch state {
                case .ready:
                    self?.isAdvertising = true
                    self?.listeningPort = newListener.port?.rawValue ?? 0
                case .failed, .cancelled:
                    self?.isAdvertising = false
                    self?.listeningPort = 0
                default:
                    break
                }
            }
        }

        newListener.newConnectionHandler = onConnection
        newListener.start(queue: .global(qos: .userInitiated))
        self.listener = newListener
    }

    public func stop() {
        listener?.cancel()
        listener = nil
        isAdvertising = false
        listeningPort = 0
    }
}
