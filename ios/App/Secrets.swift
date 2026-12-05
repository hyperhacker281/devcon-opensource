import Foundation
import LocalAuthentication
import Security

/// Optional, off by default: a host's connection password saved in the Keychain behind Face ID
/// (.biometryCurrentSet — removed by iPadOS if Face ID enrolment changes; this device only, never backed up).
enum Secrets {
    private static let service = "org.selfhosted.devcon.password"

    /// "faceID" | "touchID" | "opticID" | "none"
    static func biometry() -> String {
        let ctx = LAContext()
        var err: NSError?
        guard ctx.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &err) else { return "none" }
        switch ctx.biometryType {
        case .faceID: return "faceID"
        case .touchID: return "touchID"
        case .opticID: return "opticID"
        default: return "none"
        }
    }

    static func has(_ peerId: String) -> Bool {
        let ctx = LAContext()
        ctx.interactionNotAllowed = true
        let q: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                kSecAttrAccount as String: peerId, kSecUseAuthenticationContext as String: ctx]
        let s = SecItemCopyMatching(q as CFDictionary, nil)
        return s == errSecSuccess || s == errSecInteractionNotAllowed
    }

    static func delete(_ peerId: String) {
        _ = SecItemDelete([kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                           kSecAttrAccount as String: peerId] as CFDictionary)
    }

    static func save(_ password: String, for peerId: String) throws {
        delete(peerId)
        var cfErr: Unmanaged<CFError>?
        guard let access = SecAccessControlCreateWithFlags(nil, kSecAttrAccessibleWhenPasscodeSetThisDeviceOnly,
                                                           .biometryCurrentSet, &cfErr) else {
            throw ShellError("unsupported", "Face ID is not set up on this iPad")
        }
        let q: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                kSecAttrAccount as String: peerId, kSecAttrAccessControl as String: access,
                                kSecValueData as String: Data(password.utf8)]
        let s = SecItemAdd(q as CFDictionary, nil)
        guard s == errSecSuccess else { throw ShellError("keychain", "Keychain error \(s) saving the password") }
    }

    /// Prompts for Face ID and returns the saved password.
    static func read(_ peerId: String, reason: String) async throws -> String {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<String, Error>) in
            DispatchQueue.global(qos: .userInitiated).async {
                let ctx = LAContext()
                ctx.localizedReason = reason
                var out: CFTypeRef?
                let q: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                        kSecAttrAccount as String: peerId, kSecReturnData as String: true,
                                        kSecUseAuthenticationContext as String: ctx]
                let s = SecItemCopyMatching(q as CFDictionary, &out)
                switch s {
                case errSecSuccess:
                    if let d = out as? Data, let pw = String(data: d, encoding: .utf8) { cont.resume(returning: pw) }
                    else { cont.resume(throwing: ShellError("keychain", "Saved password unreadable")) }
                case errSecUserCanceled, errSecAuthFailed:
                    cont.resume(throwing: ShellError("cancelled", "Face ID cancelled"))
                case errSecItemNotFound:
                    cont.resume(throwing: ShellError("bad_password", "No saved password (Face ID may have changed). Enter the password."))
                default:
                    cont.resume(throwing: ShellError("keychain", "Keychain error \(s)"))
                }
            }
        }
    }
}
