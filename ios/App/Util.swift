import Foundation
import CryptoKit

/// Error returned to the page as `{error, code, message, status}` (PROTOCOL §2 codes plus a few shell-only ones:
/// `bad_request`, `unreachable`, `pin_mismatch`, `cancelled`, `identity`, `keychain`).
struct ShellError: Error, LocalizedError {
    let code: String
    let message: String
    var status: Int = 0

    init(_ code: String, _ message: String, status: Int = 0) {
        self.code = code
        self.message = message
        self.status = status
    }

    var errorDescription: String? { message }
    var payload: [String: Any] { ["error": message, "code": code, "message": message, "status": status] }

    static func from(_ error: Error) -> ShellError {
        if let e = error as? ShellError { return e }
        if let u = error as? URLError {
            switch u.code {
            case .cancelled: return ShellError("cancelled", "Cancelled")
            case .timedOut: return ShellError("unreachable", "The device did not answer in time. Is it online and sharing?")
            case .cannotConnectToHost, .cannotFindHost, .networkConnectionLost, .notConnectedToInternet, .dnsLookupFailed:
                return ShellError("unreachable", "Can't reach the device. Check that Tailscale is on and the device is sharing.")
            case .secureConnectionFailed, .serverCertificateUntrusted, .clientCertificateRejected, .clientCertificateRequired:
                return ShellError("unreachable", "Secure connection failed (\(u.code.rawValue)).")
            default: return ShellError("unreachable", u.localizedDescription)
            }
        }
        return ShellError("error", error.localizedDescription)
    }
}

extension Sequence where Element == UInt8 {
    var hex: String { map { String(format: "%02x", $0) }.joined() }
}

extension Data {
    var sha256Hex: String { SHA256.hash(data: self).hex }
}

/// Optional -> value or NSNull, for [String: Any] payloads.
func orNull<T>(_ v: T?) -> Any {
    if let v { return v }
    return NSNull()
}

enum JSON {
    /// Serialises any JSON-compatible value (including bare strings/numbers/null) to a JS literal.
    static func literal(_ value: Any?) -> String {
        let v: Any = value ?? NSNull()
        if let s = v as? String { return string(s) }
        if JSONSerialization.isValidJSONObject(v),
           let d = try? JSONSerialization.data(withJSONObject: v, options: []),
           let s = String(data: d, encoding: .utf8) {
            return s
        }
        // Only scalars here: an invalid container would raise an Objective-C exception, not a Swift error.
        if v is NSNumber || v is NSNull,
           let d = try? JSONSerialization.data(withJSONObject: v, options: [.fragmentsAllowed]),
           let s = String(data: d, encoding: .utf8) {
            return s
        }
        return "null"
    }

    static func string(_ s: String) -> String {
        (try? String(data: JSONEncoder().encode(s), encoding: .utf8)) ?? "\"\""
    }

    static func parse(_ data: Data) -> Any? {
        guard !data.isEmpty else { return nil }
        return try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed])
    }
}

enum AppInfo {
    static var version: String { Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0" }

    /// Name shown to hosts when pairing. iPadOS returns a generic "iPad" for UIDevice.name without a special
    /// entitlement, so the owner can set a name from the UI (`app.setName`).
    static var deviceName: String {
        get { UserDefaults.standard.string(forKey: "devcon.name") ?? "iPad" }
        set { UserDefaults.standard.set(newValue, forKey: "devcon.name") }
    }
}
