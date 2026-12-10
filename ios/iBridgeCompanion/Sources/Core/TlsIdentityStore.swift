import Foundation
import CryptoKit
import Security

public enum TlsIdentityStore {
    private static let keyTagData = Data("com.ibridge.companion.tls.p256".utf8)

    public static func loadOrCreateIdentity(keychain: KeychainStore) -> (identity: SecIdentity, spkiSha256: String)? {
        if let savedKey = keychain.getData(forKey: "tls_private_key_x963"),
           let savedCert = keychain.getData(forKey: "tls_cert_der"),
           let savedSpki = keychain.getData(forKey: "tls_spki_sha256"),
           let spkiHex = String(data: savedSpki, encoding: .utf8),
           let existing = ensureKeychainIdentity(x963Key: savedKey, certDer: savedCert) {
            return (existing, spkiHex)
        }

        let privateKey = P256.Signing.PrivateKey()
        let x963 = privateKey.x963Representation
        guard let built = try? buildSelfSignedCertificate(privateKey: privateKey) else {
            return nil
        }

        try? keychain.setData(x963, forKey: "tls_private_key_x963")
        try? keychain.setData(built.certDer, forKey: "tls_cert_der")
        try? keychain.setData(Data(built.spkiSha256.utf8), forKey: "tls_spki_sha256")

        guard let identity = ensureKeychainIdentity(x963Key: x963, certDer: built.certDer) else {
            return nil
        }
        return (identity, built.spkiSha256)
    }

    public static func buildSelfSignedCertificate(privateKey: P256.Signing.PrivateKey) throws -> (certDer: Data, spkiSha256: String) {
        let oidEcdsaSha256 = Data([0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x04, 0x03, 0x02])
        let oidEcPub = Data([0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01])
        let oidP256 = Data([0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07])
        let oidCn = Data([0x06, 0x03, 0x55, 0x04, 0x03])
        let oidBasicConstraints = Data([0x06, 0x03, 0x55, 0x1D, 0x13])
        let oidKeyUsage = Data([0x06, 0x03, 0x55, 0x1D, 0x0F])
        let oidExtKeyUsage = Data([0x06, 0x03, 0x55, 0x1D, 0x25])
        let oidServerAuth = Data([0x06, 0x08, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x07, 0x03, 0x01])

        let sigAlg = tlv(0x30, oidEcdsaSha256)
        let cnAttr = tlv(0x30, oidCn + tlv(0x0C, Data("iBridge iOS".utf8)))
        let name = tlv(0x30, tlv(0x31, cnAttr))

        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.timeZone = TimeZone(secondsFromGMT: 0)
        fmt.dateFormat = "yyMMddHHmmss'Z'"
        let now = Date()
        let notBeforeDate = now.addingTimeInterval(-86_400)
        let notAfterDate = now.addingTimeInterval(5 * 365 * 86_400)
        let validity = tlv(0x30,
                           tlv(0x17, Data(fmt.string(from: notBeforeDate).utf8)) +
                           tlv(0x17, Data(fmt.string(from: notAfterDate).utf8)))

        let spkiAlg = tlv(0x30, oidEcPub + oidP256)
        let pubBytes = privateKey.publicKey.x963Representation
        let spki = tlv(0x30, spkiAlg + bitString(pubBytes))
        let spkiSha256 = SHA256.hash(data: spki).map { String(format: "%02x", $0) }.joined()

        let extBc = tlv(0x30, oidBasicConstraints + Data([0x01, 0x01, 0xFF]) + tlv(0x04, tlv(0x30, Data())))
        let extKu = tlv(0x30, oidKeyUsage + Data([0x01, 0x01, 0xFF]) + tlv(0x04, Data([0x03, 0x02, 0x05, 0xA0])))
        let extEku = tlv(0x30, oidExtKeyUsage + tlv(0x04, tlv(0x30, oidServerAuth)))
        let extensions = tlv(0xA3, tlv(0x30, extBc + extKu + extEku))

        let version = tlv(0xA0, Data([0x02, 0x01, 0x02]))
        var serialBytes = [UInt8](repeating: 0, count: 16)
        _ = SecRandomCopyBytes(kSecRandomDefault, 16, &serialBytes)
        serialBytes[0] &= 0x7F
        if serialBytes[0] == 0 { serialBytes[0] = 0x01 }
        let serial = tlv(0x02, Data(serialBytes))

        let tbs = tlv(0x30, version + serial + sigAlg + name + validity + name + spki + extensions)
        let signature = try privateKey.signature(for: tbs)
        let certDer = tlv(0x30, tbs + sigAlg + bitString(signature.derRepresentation))
        return (certDer, spkiSha256)
    }

    private static func ensureKeychainIdentity(x963Key: Data, certDer: Data) -> SecIdentity? {
        if let found = findMatchingIdentity(certDer: certDer) {
            return found
        }

        let keyAttrs: [String: Any] = [
            kSecAttrKeyType as String: kSecAttrKeyTypeECSECPrimeRandom,
            kSecAttrKeyClass as String: kSecAttrKeyClassPrivate,
            kSecAttrKeySizeInBits as String: 256
        ]
        guard let secKey = SecKeyCreateWithData(x963Key as CFData, keyAttrs as CFDictionary, nil),
              let secCert = SecCertificateCreateWithData(nil, certDer as CFData) else {
            return nil
        }

        let deleteKey: [String: Any] = [
            kSecClass as String: kSecClassKey,
            kSecAttrApplicationTag as String: keyTagData
        ]
        SecItemDelete(deleteKey as CFDictionary)

        let addKey: [String: Any] = [
            kSecClass as String: kSecClassKey,
            kSecAttrKeyClass as String: kSecAttrKeyClassPrivate,
            kSecAttrApplicationTag as String: keyTagData,
            kSecValueRef as String: secKey,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        ]
        _ = SecItemAdd(addKey as CFDictionary, nil)

        let deleteCert: [String: Any] = [
            kSecClass as String: kSecClassCertificate,
            kSecAttrLabel as String: "iBridge TLS Identity"
        ]
        SecItemDelete(deleteCert as CFDictionary)

        let addCert: [String: Any] = [
            kSecClass as String: kSecClassCertificate,
            kSecAttrLabel as String: "iBridge TLS Identity",
            kSecValueRef as String: secCert,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        ]
        _ = SecItemAdd(addCert as CFDictionary, nil)

        return findMatchingIdentity(certDer: certDer)
    }

    private static func findMatchingIdentity(certDer: Data) -> SecIdentity? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassIdentity,
            kSecReturnRef as String: true,
            kSecMatchLimit as String: kSecMatchLimitAll
        ]
        var result: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess,
              let identities = result as? [SecIdentity] else {
            return nil
        }
        for identity in identities {
            var certRef: SecCertificate?
            if SecIdentityCopyCertificate(identity, &certRef) == errSecSuccess,
               let cert = certRef,
               (SecCertificateCopyData(cert) as Data) == certDer {
                return identity
            }
        }
        return nil
    }

    private static func tlv(_ tag: UInt8, _ content: Data) -> Data {
        var out = Data([tag])
        let len = content.count
        if len < 0x80 {
            out.append(UInt8(len))
        } else {
            var tmp: [UInt8] = []
            var v = len
            while v > 0 {
                tmp.insert(UInt8(v & 0xFF), at: 0)
                v >>= 8
            }
            out.append(UInt8(0x80 | tmp.count))
            out.append(contentsOf: tmp)
        }
        out.append(content)
        return out
    }

    private static func bitString(_ payload: Data) -> Data {
        var wrapped = Data([0x00])
        wrapped.append(payload)
        return tlv(0x03, wrapped)
    }
}
