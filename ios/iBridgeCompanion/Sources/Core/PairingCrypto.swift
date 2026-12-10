import Foundation
import CryptoKit

public enum PairingCryptoSwift {
    public static func generateSixDigitPin() -> String {
        var number: UInt32 = 0
        var bytes = [UInt8](repeating: 0, count: 4)
        _ = SecRandomCopyBytes(kSecRandomDefault, 4, &bytes)
        number = (UInt32(bytes[0]) << 24) | (UInt32(bytes[1]) << 16) | (UInt32(bytes[2]) << 8) | UInt32(bytes[3])
        return String(format: "%06u", number % 1_000_000)
    }

    public static func derivePairingKey(pin: String, clientNonce: Data, serverNonce: Data) -> SymmetricKey {
        var ikm = Data(pin.utf8)
        ikm.append(clientNonce)
        ikm.append(serverNonce)

        let salt = Data("IBP1-HKDF-SALT".utf8)
        let info = Data("ibridge-pair-v1".utf8)
        return HKDF<SHA256>.deriveKey(
            inputKeyMaterial: SymmetricKey(data: ikm),
            salt: salt,
            info: info,
            outputByteCount: 32
        )
    }

    public static func computePairingProof(
        pairingKey: SymmetricKey,
        roleLabel: String,
        firstFingerprintHex: String,
        secondFingerprintHex: String
    ) -> Data {
        let message = "\(roleLabel)|\(firstFingerprintHex.lowercased())|\(secondFingerprintHex.lowercased())"
        let mac = HMAC<SHA256>.authenticationCode(for: Data(message.utf8), using: pairingKey)
        return Data(mac)
    }

    public static func verifyPairingProof(
        pairingKey: SymmetricKey,
        roleLabel: String,
        firstFingerprintHex: String,
        secondFingerprintHex: String,
        candidateProof: Data
    ) -> Bool {
        let expected = computePairingProof(
            pairingKey: pairingKey,
            roleLabel: roleLabel,
            firstFingerprintHex: firstFingerprintHex,
            secondFingerprintHex: secondFingerprintHex
        )
        guard expected.count == candidateProof.count else { return false }
        var diff: UInt8 = 0
        for (a, b) in zip(expected, candidateProof) {
            diff |= (a ^ b)
        }
        return diff == 0
    }
}
