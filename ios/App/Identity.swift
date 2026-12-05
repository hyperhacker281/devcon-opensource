import Foundation
import Security
import CryptoKit

// Device identity (PROTOCOL §1.2): one long-lived ECDSA P-256 key pair + a self-signed X.509 v3 certificate,
// CN = device id. Stored in the Keychain (kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly, never synced) so
// the Keychain can hand back a SecIdentity for URLSession client-certificate authentication.
//
// Why not the Secure Enclave: a SecIdentity is formed by the Keychain matching a kSecClassCertificate item to a
// kSecClassKey item by public-key hash. Secure Enclave keys (kSecAttrTokenIDSecureEnclave) live in a token, not a
// regular Keychain key item, and URLSession/SecureTransport cannot use a token-backed key for a TLS client
// certificate on iOS — so the identity uses a software P-256 key protected by the Keychain's data-protection
// class (device-bound: "ThisDeviceOnly", excluded from backups and iCloud Keychain).
final class Identity: @unchecked Sendable {
    static let shared = Identity()

    struct Info {
        let identity: SecIdentity
        let certDER: Data
        let deviceId: String
        let fingerprint: String
    }

    private static let label = "DevCon device identity"
    private static let keyTag = Data("org.selfhosted.devcon.identity".utf8)

    private let lock = NSLock()
    private var cached: Info?

    func get() throws -> Info {
        lock.lock()
        defer { lock.unlock() }
        if let c = cached { return c }
        let info = try Self.load() ?? Self.create()
        cached = info
        return info
    }

    func current() -> Info? { try? get() }

    // MARK: helpers shared with peer verification

    /// Device id = first 16 hex chars of SHA-256(SubjectPublicKeyInfo DER).
    static func deviceId(spki: [UInt8]) -> String {
        String(SHA256.hash(data: Data(spki)).hex.prefix(16))
    }

    /// Device id of a peer certificate (P-256 keys only; nil otherwise).
    static func deviceId(of cert: SecCertificate) -> String? {
        guard let key = SecCertificateCopyKey(cert),
              let ext = SecKeyCopyExternalRepresentation(key, nil) as Data?,
              ext.count == 65, ext.first == 0x04 else { return nil }
        return deviceId(spki: X509.p256SPKI(point: [UInt8](ext)))
    }

    // MARK: Keychain

    private static func load() throws -> Info? {
        for query in [
            [kSecClass as String: kSecClassIdentity, kSecAttrLabel as String: label,
             kSecReturnRef as String: true, kSecMatchLimit as String: kSecMatchLimitAll] as [String: Any],
            [kSecClass as String: kSecClassIdentity,
             kSecReturnRef as String: true, kSecMatchLimit as String: kSecMatchLimitAll] as [String: Any],
        ] {
            var out: CFTypeRef?
            let status = SecItemCopyMatching(query as CFDictionary, &out)
            if status == errSecItemNotFound { continue }
            if status != errSecSuccess { throw ShellError("keychain", "Keychain error \(status) reading the device identity") }
            guard let items = out as? [AnyObject] else { continue }
            for item in items where CFGetTypeID(item) == SecIdentityGetTypeID() {
                let identity = item as! SecIdentity
                if let info = info(for: identity) { return info }
            }
        }
        return nil
    }

    private static func info(for identity: SecIdentity) -> Info? {
        var certRef: SecCertificate?
        guard SecIdentityCopyCertificate(identity, &certRef) == errSecSuccess, let cert = certRef,
              let id = deviceId(of: cert) else { return nil }
        let der = SecCertificateCopyData(cert) as Data
        return Info(identity: identity, certDER: der, deviceId: id, fingerprint: der.sha256Hex)
    }

    private static func create() throws -> Info {
        // Clear leftovers of a half-finished earlier attempt.
        _ = SecItemDelete([kSecClass as String: kSecClassKey, kSecAttrApplicationTag as String: keyTag] as CFDictionary)
        _ = SecItemDelete([kSecClass as String: kSecClassCertificate, kSecAttrLabel as String: label] as CFDictionary)

        var cfErr: Unmanaged<CFError>?
        let attrs: [String: Any] = [
            kSecAttrKeyType as String: kSecAttrKeyTypeECSECPrimeRandom,
            kSecAttrKeySizeInBits as String: 256,
        ]
        guard let priv = SecKeyCreateRandomKey(attrs as CFDictionary, &cfErr) else {
            throw ShellError("identity", "Could not create the device key: \(cfErr?.takeRetainedValue().localizedDescription ?? "unknown")")
        }
        guard let pub = SecKeyCopyPublicKey(priv),
              let point = SecKeyCopyExternalRepresentation(pub, &cfErr) as Data?, point.count == 65 else {
            throw ShellError("identity", "Could not read the device public key")
        }
        let spki = X509.p256SPKI(point: [UInt8](point))
        let devId = Self.deviceId(spki: spki)
        let der = try X509.selfSigned(commonName: devId, spki: spki) { tbs in
            var e: Unmanaged<CFError>?
            guard let sig = SecKeyCreateSignature(priv, .ecdsaSignatureMessageX962SHA256, Data(tbs) as CFData, &e) as Data? else {
                throw ShellError("identity", "Could not sign the device certificate: \(e?.takeRetainedValue().localizedDescription ?? "unknown")")
            }
            return [UInt8](sig)
        }
        guard let cert = SecCertificateCreateWithData(nil, Data(der) as CFData) else {
            throw ShellError("identity", "The generated certificate did not parse")
        }

        let addKey: [String: Any] = [
            kSecClass as String: kSecClassKey,
            kSecValueRef as String: priv,
            kSecAttrApplicationTag as String: keyTag,
            kSecAttrLabel as String: label,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        var status = SecItemAdd(addKey as CFDictionary, nil)
        guard status == errSecSuccess else { throw ShellError("keychain", "Keychain error \(status) storing the device key") }

        let addCert: [String: Any] = [
            kSecClass as String: kSecClassCertificate,
            kSecValueRef as String: cert,
            kSecAttrLabel as String: label,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        status = SecItemAdd(addCert as CFDictionary, nil)
        guard status == errSecSuccess || status == errSecDuplicateItem else {
            throw ShellError("keychain", "Keychain error \(status) storing the device certificate")
        }

        guard let info = try load() else { throw ShellError("identity", "The Keychain did not form a device identity") }
        return info
    }
}

// MARK: - X.509

enum X509 {
    static let oidEcPublicKey = "1.2.840.10045.2.1"
    static let oidPrime256v1 = "1.2.840.10045.3.1.7"
    static let oidEcdsaWithSHA256 = "1.2.840.10045.4.3.2"
    static let oidCommonName = "2.5.4.3"

    /// SubjectPublicKeyInfo for an uncompressed P-256 point (04 || X || Y).
    static func p256SPKI(point: [UInt8]) -> [UInt8] {
        DER.sequence([
            DER.sequence([DER.oid(oidEcPublicKey), DER.oid(oidPrime256v1)]),
            DER.bitString(point),
        ])
    }

    /// Self-signed X.509 v3 certificate, ecdsa-with-SHA256, valid from yesterday for 20 years.
    /// `sign` receives the DER TBSCertificate and returns the DER ECDSA-Sig-Value (X9.62 format).
    static func selfSigned(commonName: String, spki: [UInt8], sign: ([UInt8]) throws -> [UInt8]) throws -> [UInt8] {
        let sigAlg = DER.sequence([DER.oid(oidEcdsaWithSHA256)]) // parameters absent (RFC 5758)
        let name = DER.sequence([DER.set([DER.sequence([DER.oid(oidCommonName), DER.utf8String(commonName)])])])

        var serial = [UInt8](repeating: 0, count: 16)
        if SecRandomCopyBytes(kSecRandomDefault, serial.count, &serial) != errSecSuccess {
            serial = Array(UUID().uuidString.utf8.prefix(16))
        }
        serial[0] = (serial[0] & 0x7f) | 0x40 // positive, no leading zero

        let now = Date()
        let validity = DER.sequence([
            DER.time(now.addingTimeInterval(-86_400)),
            DER.time(now.addingTimeInterval(20 * 365 * 86_400)),
        ])

        let basicConstraints = DER.sequence([DER.oid("2.5.29.19"), DER.octetString(DER.sequence([]))]) // cA FALSE
        let keyUsage = DER.sequence([
            DER.oid("2.5.29.15"), DER.boolean(true),
            DER.octetString(DER.bitString([0x80], unusedBits: 7)), // digitalSignature
        ])
        let extKeyUsage = DER.sequence([
            DER.oid("2.5.29.37"),
            DER.octetString(DER.sequence([DER.oid("1.3.6.1.5.5.7.3.2"), DER.oid("1.3.6.1.5.5.7.3.1")])), // clientAuth, serverAuth
        ])
        let extensions = DER.explicit(3, DER.sequence([basicConstraints, keyUsage, extKeyUsage]))

        let tbs = DER.sequence([
            DER.explicit(0, DER.integer(2)), // v3
            DER.integer(serial),
            sigAlg,
            name,     // issuer
            validity,
            name,     // subject
            spki,
            extensions,
        ])
        let signature = try sign(tbs)
        return DER.sequence([tbs, sigAlg, DER.bitString(signature)])
    }
}

/// Minimal DER encoder — exactly what one self-signed certificate needs.
enum DER {
    static func length(_ n: Int) -> [UInt8] {
        if n < 0x80 { return [UInt8(n)] }
        var bytes: [UInt8] = []
        var v = n
        while v > 0 {
            bytes.insert(UInt8(v & 0xff), at: 0)
            v >>= 8
        }
        return [0x80 | UInt8(bytes.count)] + bytes
    }

    static func tlv(_ tag: UInt8, _ content: [UInt8]) -> [UInt8] {
        [tag] + length(content.count) + content
    }

    static func sequence(_ items: [[UInt8]]) -> [UInt8] { tlv(0x30, items.flatMap { $0 }) }

    /// SET OF with a single element (multi-element SETs would need DER sorting; not used here).
    static func set(_ items: [[UInt8]]) -> [UInt8] { tlv(0x31, items.flatMap { $0 }) }

    /// Unsigned big-endian magnitude -> minimal positive INTEGER.
    static func integer(_ magnitude: [UInt8]) -> [UInt8] {
        var b = Array(magnitude.drop(while: { $0 == 0 }))
        if b.isEmpty { b = [0] }
        if b[0] & 0x80 != 0 { b.insert(0, at: 0) }
        return tlv(0x02, b)
    }

    static func integer(_ value: Int) -> [UInt8] {
        var b: [UInt8] = []
        var v = value
        repeat {
            b.insert(UInt8(v & 0xff), at: 0)
            v >>= 8
        } while v > 0
        return integer(b)
    }

    static func oid(_ dotted: String) -> [UInt8] {
        let parts = dotted.split(separator: ".").compactMap { UInt64($0) }
        precondition(parts.count >= 2, "bad OID")
        var out: [UInt8] = [UInt8(parts[0] * 40 + parts[1])]
        for p in parts.dropFirst(2) { out += base128(p) }
        return tlv(0x06, out)
    }

    private static func base128(_ value: UInt64) -> [UInt8] {
        var out: [UInt8] = [UInt8(value & 0x7f)]
        var v = value >> 7
        while v > 0 {
            out.insert(UInt8(v & 0x7f) | 0x80, at: 0)
            v >>= 7
        }
        return out
    }

    static func bitString(_ bytes: [UInt8], unusedBits: UInt8 = 0) -> [UInt8] { tlv(0x03, [unusedBits] + bytes) }
    static func octetString(_ bytes: [UInt8]) -> [UInt8] { tlv(0x04, bytes) }
    static func utf8String(_ s: String) -> [UInt8] { tlv(0x0c, Array(s.utf8)) }
    static func boolean(_ v: Bool) -> [UInt8] { tlv(0x01, [v ? 0xff : 0x00]) }
    static func explicit(_ tagNumber: UInt8, _ content: [UInt8]) -> [UInt8] { tlv(0xa0 | tagNumber, content) }

    /// RFC 5280: UTCTime through 2049, GeneralizedTime from 2050.
    static func time(_ date: Date) -> [UInt8] {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = TimeZone(identifier: "UTC")!
        let year = cal.component(.year, from: date)
        let f = DateFormatter()
        f.calendar = cal
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "UTC")
        if year < 2050 {
            f.dateFormat = "yyMMddHHmmss'Z'"
            return tlv(0x17, Array(f.string(from: date).utf8))
        }
        f.dateFormat = "yyyyMMddHHmmss'Z'"
        return tlv(0x18, Array(f.string(from: date).utf8))
    }
}
