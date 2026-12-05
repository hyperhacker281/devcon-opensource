import Foundation

/// A paired host, as stored on this client after pairing (PROTOCOL §1.4).
struct Peer: Codable, Equatable {
    var id: String
    var name: String
    var platform: String
    var address: String        // tailnet name or 100.x / fd7a: address, as typed by the owner
    var port: Int
    var fingerprint: String    // pinned SHA-256 of the host certificate DER
    var pairedAt: Int64
    var capabilities: [String]
    var version: String?

    var dict: [String: Any] {
        ["id": id, "name": name, "platform": platform, "address": address, "port": port,
         "fingerprint": fingerprint, "pairedAt": pairedAt, "capabilities": capabilities,
         "version": orNull(version)]
    }
}

struct PeerSession {
    var token: String
    var openedAt: Date
    var expiresIn: Double?
    var stepUpUntil: Int64?
}

enum Addr {
    static let defaultPort = 47100

    /// Accepts "laptop", "laptop.example.invalid", "192.0.2.15", "host:47100", "[fd7a::1]:47100", "fd7a::1",
    /// with or without an https:// prefix or trailing path.
    static func parse(_ input: String) -> (host: String, port: Int)? {
        var s = input.trimmingCharacters(in: .whitespacesAndNewlines)
        for prefix in ["https://", "http://", "wss://", "devcon://"] where s.lowercased().hasPrefix(prefix) {
            s = String(s.dropFirst(prefix.count))
        }
        if let slash = s.firstIndex(of: "/") { s = String(s[..<slash]) }
        if s.isEmpty { return nil }
        if s.hasPrefix("[") {
            guard let close = s.firstIndex(of: "]") else { return nil }
            let host = String(s[s.index(after: s.startIndex)..<close])
            let rest = s[s.index(after: close)...]
            let port = rest.hasPrefix(":") ? (Int(rest.dropFirst()) ?? defaultPort) : defaultPort
            if host.isEmpty { return nil }
            return (host: host, port: port)
        }
        let colons = s.filter { $0 == ":" }.count
        if colons == 1 {
            let parts = s.split(separator: ":", omittingEmptySubsequences: false)
            guard parts.count == 2, !parts[0].isEmpty, let port = Int(parts[1]), (1...65535).contains(port) else { return nil }
            return (String(parts[0]), port)
        }
        return (s, defaultPort) // name, IPv4, or bare IPv6
    }

    static func authority(_ host: String, _ port: Int) -> String {
        host.contains(":") ? "[\(host)]:\(port)" : "\(host):\(port)"
    }

    static func key(_ host: String, _ port: Int) -> String { PeerNet.hostKey(host, port) }
}

/// Paired peers (UserDefaults; no secrets in here — fingerprints and addresses only) and in-memory sessions.
/// Session tokens are never persisted and never handed to the page.
@MainActor
final class PeerStore {
    static let shared = PeerStore()
    private static let defaultsKey = "devcon.peers"

    private(set) var peers: [Peer] = []
    var sessions: [String: PeerSession] = [:]

    private init() {
        if let data = UserDefaults.standard.data(forKey: Self.defaultsKey),
           let list = try? JSONDecoder().decode([Peer].self, from: data) {
            peers = list
        }
        for p in peers { PeerNet.shared.pin(host: p.address, port: p.port, fingerprint: p.fingerprint) }
    }

    func peer(_ id: String) -> Peer? { peers.first { $0.id == id } }

    func upsert(_ peer: Peer) {
        if let old = peers.first(where: { $0.id == peer.id }) {
            if old.address != peer.address || old.port != peer.port { PeerNet.shared.unpin(host: old.address, port: old.port) }
            peers.removeAll { $0.id == peer.id }
        }
        // Another record on the same address is stale (that device was reinstalled / re-keyed).
        peers.removeAll { Addr.key($0.address, $0.port) == Addr.key(peer.address, peer.port) }
        peers.append(peer)
        PeerNet.shared.pin(host: peer.address, port: peer.port, fingerprint: peer.fingerprint)
        save()
    }

    func remove(_ id: String) {
        guard let p = peer(id) else { return }
        peers.removeAll { $0.id == id }
        sessions.removeValue(forKey: id)
        if !peers.contains(where: { Addr.key($0.address, $0.port) == Addr.key(p.address, p.port) }) {
            PeerNet.shared.unpin(host: p.address, port: p.port)
        }
        save()
    }

    func token(_ id: String) -> String? { sessions[id]?.token }

    func url(_ peer: Peer, _ pathAndQuery: String, scheme: String = "https") -> URL? {
        URL(string: "\(scheme)://\(Addr.authority(peer.address, peer.port))\(pathAndQuery)")
    }

    private func save() {
        if let data = try? JSONEncoder().encode(peers) { UserDefaults.standard.set(data, forKey: Self.defaultsKey) }
    }
}
