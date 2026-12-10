import XCTest
import CryptoKit
@testable import iBridgeCore

final class IBPProtocolTests: XCTestCase {
    func testFrameRoundTrip() throws {
        let payload = Data("{\"command\":\"HELLO\"}".utf8)
        let frame = IBPFrame(type: .controlRequest, flags: [.finalFrame], streamId: 1, payload: payload)
        var encoded = try IBPFrameCodec.encode(frame)

        let decoded = try IBPFrameCodec.decode(from: &encoded)
        XCTAssertNotNil(decoded)
        XCTAssertEqual(decoded?.type, .controlRequest)
        XCTAssertEqual(decoded?.streamId, 1)
        XCTAssertEqual(decoded?.payload, payload)
        XCTAssertTrue(encoded.isEmpty)
    }

    func testPairingProofVerification() {
        let pin = PairingCryptoSwift.generateSixDigitPin()
        XCTAssertEqual(pin.count, 6)
        let cNonce = Data(repeating: 1, count: 32)
        let sNonce = Data(repeating: 2, count: 32)
        let key = PairingCryptoSwift.derivePairingKey(pin: pin, clientNonce: cNonce, serverNonce: sNonce)
        let proof = PairingCryptoSwift.computePairingProof(
            pairingKey: key,
            roleLabel: "client",
            firstFingerprintHex: String(repeating: "a", count: 64),
            secondFingerprintHex: String(repeating: "b", count: 64)
        )
        XCTAssertTrue(PairingCryptoSwift.verifyPairingProof(
            pairingKey: key,
            roleLabel: "client",
            firstFingerprintHex: String(repeating: "a", count: 64),
            secondFingerprintHex: String(repeating: "b", count: 64),
            candidateProof: proof
        ))
    }
}
