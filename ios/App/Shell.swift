import Foundation
import UIKit
import CryptoKit

/// Bridge parameters: an object ({address: …}), a positional array ([…]) or a bare scalar for the first argument.
struct Params {
    let raw: Any?

    func value(_ key: String, _ index: Int) -> Any? {
        if let d = raw as? [String: Any] { return d[key] is NSNull ? nil : d[key] }
        if let a = raw as? [Any] { return index < a.count && !(a[index] is NSNull) ? a[index] : nil }
        if index == 0, let r = raw, !(r is NSNull) { return r }
        return nil
    }

    func string(_ key: String, _ index: Int = 0) -> String? {
        if let s = value(key, index) as? String { return s }
        if let n = value(key, index) as? NSNumber { return n.stringValue }
        return nil
    }

    func require(_ key: String, _ index: Int = 0) throws -> String {
        guard let s = string(key, index), !s.isEmpty else { throw ShellError("bad_request", "Missing \(key)") }
        return s
    }

    func bool(_ key: String, _ index: Int) -> Bool? { (value(key, index) as? NSNumber)?.boolValue }
    func int(_ key: String, _ index: Int) -> Int? { (value(key, index) as? NSNumber)?.intValue }
}

/// Native shell methods (PROTOCOL §6, client side). Every method resolves with JSON or rejects with ShellError.payload.
@MainActor
final class Shell {
    static let shared = Shell()

    private let store = PeerStore.shared
    /// Passwords unlocked with Face ID / Touch ID, kept in memory for this app run so re-opens and step-ups don't prompt again.
    private var memPw: [String: String] = [:]

    // pairing in progress, keyed by "host:port"
    private struct Pairing {
        var host: String
        var port: Int
        var fingerprint: String
        var hello: [String: Any]
        var code: String
        var state = "pending"
        var error: [String: Any]?
        var peerId: String?
    }
    private var pairings: [String: Pairing] = [:]
    private var pairWaiters: [String: [CheckedContinuation<Void, Never>]] = [:]

    func handle(_ method: String, _ raw: Any?) async throws -> Any {
        let p = Params(raw: raw)
        switch method {
        case "app.info": return try appInfo()
        case "app.immersive":
            let on = p.bool("on", 0) ?? false
            await MainActor.run {
                Chrome.shared.immersive = on
                WebViewController.shared.setImmersive(on)
            }
            return ["on": on]
        case "app.setName":
            let name = try p.require("name").trimmingCharacters(in: .whitespacesAndNewlines)
            AppInfo.deviceName = String(name.prefix(64))
            return try appInfo()
        case "app.openExternal":
            guard let url = URL(string: try p.require("url")), ["http", "https", "mailto", "tel"].contains(url.scheme?.lowercased() ?? "") else {
                throw ShellError("bad_request", "Only http(s), mailto and tel links can be opened")
            }
            return await UIApplication.shared.open(url)
        case "clipboard.write":
            UIPasteboard.general.string = p.string("text") ?? ""
            return true
        case "net.status": return ["tailscale": Net.tailscaleUp()]
        case "bio.status": return ["biometry": Secrets.biometry()]

        case "peers.list": return store.peers.map(peerDict)
        case "peers.discover": return try await discover(p.string("address"))
        case "peers.pair": return try await pair(try p.require("address"))
        case "peers.pairWait": return try await pairWait(p.require("address"))
        case "peers.pairCancel": return try pairCancel(p.require("address"), port: p.int("port", 1))
        case "peers.unpair": return try await unpair(p.require("id"))
        case "peers.rename":
            guard var peer = store.peer(try p.require("id")) else { throw notPaired() }
            peer.name = try p.require("name", 1)
            store.upsert(peer)
            return peerDict(peer)

        case "session.open":
            return try await sessionOpen(try p.require("id"), password: p.string("password", 1), remember: p.bool("remember", 2) ?? false)
        case "session.stepup":
            return try await stepUp(try p.require("id"), password: p.string("password", 1))
        case "session.close": return try await sessionClose(p.require("id"))
        case "session.status":
            let id = try p.require("id")
            return sessionDict(id)
        case "session.savePassword":
            let id = try p.require("id")
            try Secrets.save(try p.require("password", 1), for: id)
            return ["saved": true]
        case "session.forgetPassword":
            let fid = try p.require("id")
            memPw.removeValue(forKey: fid)
            Secrets.delete(fid)
            return ["saved": false]

        case "files.saveAs": return try await saveAs(p)
        case "files.cancel":
            let tid = try p.require("tid")
            return ["ok": Downloader.cancel(tid)]
        case "rdp.launch": return try await rdpLaunch(try p.require("id"))

        case "ws.open":
            let id = try p.require("id")
            guard let peer = store.peer(id) else { throw notPaired() }
            return try Sockets.shared.open(peer: peer, token: store.token(id), path: try p.require("path", 1))
        case "ws.send":
            try Sockets.shared.send(try p.require("wsId"), text: p.string("text", 1), base64: p.string("base64", 2))
            return true
        case "ws.close":
            Sockets.shared.close(try p.require("wsId"), code: p.int("code", 1), reason: p.string("reason", 2))
            return true

        default:
            if method.hasPrefix("host.") || method == "files.dragOut" {
                throw ShellError("unsupported", "The iPad is a client only; \(method) is not available here")
            }
            throw ShellError("unsupported", "Unknown method \(method)")
        }
    }

    // MARK: app

    private func appInfo() throws -> [String: Any] {
        let id = try Identity.shared.get()
        return ["platform": "ios", "device": "iPad", "scheme": "devcon", "base": SchemeHandler.base,
                "version": AppInfo.version, "id": id.deviceId, "fingerprint": id.fingerprint,
                "name": AppInfo.deviceName, "tailscale": Net.tailscaleUp(), "biometry": Secrets.biometry(),
                "host": false, "lan": Net.lanV4()]
    }

    private func notPaired() -> ShellError { ShellError("not_paired", "This iPad is not paired with that device") }

    private func peerDict(_ peer: Peer) -> [String: Any] {
        var d = peer.dict
        d["session"] = sessionDict(peer.id)
        d["passwordSaved"] = Secrets.has(peer.id)
        return d
    }

    private func sessionDict(_ id: String) -> [String: Any] {
        guard let s = store.sessions[id] else { return ["open": false] }
        return ["open": true, "openedAt": Int64(s.openedAt.timeIntervalSince1970 * 1000),
                "expiresIn": orNull(s.expiresIn), "stepUpUntil": orNull(s.stepUpUntil)]
    }

    // MARK: requests

    private func request(host: String, port: Int, _ method: String, _ path: String, json: Any? = nil,
                         token: String? = nil, timeout: TimeInterval = 30) throws -> URLRequest {
        guard let url = URL(string: "https://\(Addr.authority(host, port))\(path)") else {
            throw ShellError("bad_request", "Bad address \(host)")
        }
        var r = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        r.httpMethod = method
        r.setValue("application/json", forHTTPHeaderField: "Accept")
        if let json {
            guard JSONSerialization.isValidJSONObject(json) else { throw ShellError("bad_request", "Bad JSON body") }
            r.httpBody = try JSONSerialization.data(withJSONObject: json)
            r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        if let token { r.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        return r
    }

    private func request(_ peer: Peer, _ method: String, _ path: String, json: Any? = nil, timeout: TimeInterval = 30) throws -> URLRequest {
        try request(host: peer.address, port: peer.port, method, path, json: json, token: store.token(peer.id), timeout: timeout)
    }

    /// Sends on the pinned session; drops our local session when the host says it is gone.
    private func call(_ peerId: String?, _ req: URLRequest) async throws -> PeerResponse {
        let r = try await PeerNet.shared.send(req)
        if let peerId, r.status == 401 || (r.object["code"] as? String) == "no_session" {
            store.sessions.removeValue(forKey: peerId)
        }
        try r.check()
        return r
    }

    // MARK: discovery / pairing

    private struct ProbeResult: Sendable {
        let host: String
        let port: Int
        let response: PeerResponse?
        let error: String?
    }

    private nonisolated static func probe(host: String, port: Int) async -> ProbeResult {
        let net = PeerNet(probe: true)
        defer { net.invalidate() }
        guard let url = URL(string: "https://\(Addr.authority(host, port))/v1/hello") else {
            return ProbeResult(host: host, port: port, response: nil, error: "Bad address")
        }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 6)
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        do {
            let r = try await net.send(req)
            if r.status >= 400 { return ProbeResult(host: host, port: port, response: nil, error: "HTTP \(r.status)") }
            return ProbeResult(host: host, port: port, response: r, error: nil)
        } catch {
            return ProbeResult(host: host, port: port, response: nil, error: ShellError.from(error).message)
        }
    }

    private func probeDict(_ r: ProbeResult) -> [String: Any] {
        var d: [String: Any] = ["address": r.host, "port": r.port]
        guard let resp = r.response, let fp = resp.fingerprint else {
            d["online"] = false
            d["error"] = r.error ?? "No answer"
            return d
        }
        for (k, v) in resp.object { d[k] = v }
        d["online"] = true
        d["fingerprint"] = fp
        let helloId = (resp.object["id"] as? String)?.lowercased()
        d["idMatchesCertificate"] = resp.deviceId != nil && resp.deviceId == helloId
        if let helloId, let known = store.peer(helloId) {
            d["known"] = true
            d["fingerprintMatches"] = known.fingerprint == fp
        } else {
            d["known"] = false
        }
        return d
    }

    /// With an address: probe that one (owner typed a tailnet name / 100.x address). Without: re-probe all paired
    /// peers (iPadOS apps can't enumerate tailnet peers) and report who is online.
    private func discover(_ address: String?) async throws -> Any {
        if let address, !address.isEmpty {
            guard let a = Addr.parse(address) else { throw ShellError("bad_request", "Not an address: \(address)") }
            return probeDict(await Self.probe(host: a.host, port: a.port))
        }
        let targets = store.peers.map { ($0.address, $0.port) }
        let results = await withTaskGroup(of: ProbeResult.self) { group -> [ProbeResult] in
            for (h, port) in targets { group.addTask { await Shell.probe(host: h, port: port) } }
            var out: [ProbeResult] = []
            for await r in group { out.append(r) }
            return out
        }
        return results.map(probeDict)
    }

    static func pairCode(_ a: String, _ b: String) -> String {
        let joined = [a.lowercased(), b.lowercased()].sorted().joined(separator: ":")
        let digest = Array(SHA256.hash(data: Data(joined.utf8)))
        let n = digest.prefix(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) } % 1_000_000
        let s = String(format: "%06u", n)
        return "\(s.prefix(3)) \(s.suffix(3))"
    }

    /// POST /v1/pair, then keep long-polling GET /v1/pair in the background. Resolves at once with
    /// {state:"pending", code, …} so the UI can show the code; the outcome arrives as event "pair" and via peers.pairWait.
    private func pair(_ address: String) async throws -> [String: Any] {
        guard let a = Addr.parse(address) else { throw ShellError("bad_request", "Not an address: \(address)") }
        let key = Addr.key(a.host, a.port)
        if let existing = pairings[key], existing.state == "pending" { return pairingDict(existing) }

        let pr = await Self.probe(host: a.host, port: a.port)
        guard let hello = pr.response, let fp = hello.fingerprint else {
            throw ShellError("unreachable", pr.error ?? "The device did not answer")
        }
        let me = try Identity.shared.get()
        var pairing = Pairing(host: a.host, port: a.port, fingerprint: fp, hello: hello.object,
                              code: Self.pairCode(me.fingerprint, fp))
        // From here on everything to this address is pinned to the fingerprint just seen.
        PeerNet.shared.pin(host: a.host, port: a.port, fingerprint: fp)

        if (hello.object["paired"] as? Bool) == true {
            pairing.state = "accepted"
            finishPairing(key, pairing)
            return pairingDict(pairings[key] ?? pairing)
        }

        let r = try await call(nil, request(host: a.host, port: a.port, "POST", "/v1/pair",
                                            json: ["name": AppInfo.deviceName, "platform": "ios"]))
        let body = r.object
        if let hostCode = body["code"] { pairing.hello["hostCode"] = hostCode }
        let state = body["state"] as? String ?? "pending"
        if state != "pending" {
            pairing.state = state
            finishPairing(key, pairing)
            return pairingDict(pairings[key] ?? pairing)
        }
        pairings[key] = pairing
        Task { await self.pollPairing(key) }
        let d = pairingDict(pairing)
        WebViewController.shared.emit("pair", d)
        return d
    }

    private func pollPairing(_ key: String) async {
        let deadline = Date().addingTimeInterval(150)
        while Date() < deadline, let p = pairings[key], p.state == "pending" {
            let started = Date()
            do {
                let r = try await call(nil, request(host: p.host, port: p.port, "GET", "/v1/pair", timeout: 130))
                guard pairings[key]?.state == "pending" else { return }   // cancelled meanwhile
                let state = r.object["state"] as? String ?? "pending"
                if state != "pending" {
                    var done = p
                    done.state = state
                    finishPairing(key, done)
                    return
                }
            } catch let e as ShellError where e.code == "pin_mismatch" || e.code == "pair_declined" || e.code == "not_paired" {
                guard pairings[key]?.state == "pending" else { return }
                var done = p
                done.state = e.code == "pair_declined" ? "declined" : "error"
                done.error = e.payload
                finishPairing(key, done)
                return
            } catch {
                // transient: retry below
            }
            if Date().timeIntervalSince(started) < 1.5 { try? await Task.sleep(nanoseconds: 1_500_000_000) }
        }
        if var p = pairings[key], p.state == "pending" {
            p.state = "expired"
            finishPairing(key, p)
        }
    }

    private func finishPairing(_ key: String, _ pairing: Pairing) {
        var p = pairing
        if p.state == "accepted" {
            let h = p.hello
            let id = ((h["id"] as? String) ?? "").lowercased()
            if SchemeHandler.isDeviceId(id) {
                store.upsert(Peer(id: id, name: h["name"] as? String ?? p.host, platform: h["platform"] as? String ?? "unknown",
                                  address: p.host, port: p.port, fingerprint: p.fingerprint,
                                  pairedAt: Int64(Date().timeIntervalSince1970 * 1000),
                                  capabilities: h["capabilities"] as? [String] ?? [], version: h["version"] as? String))
                p.peerId = id
            } else {
                p.state = "error"
                p.error = ShellError("bad_request", "The device sent an invalid id").payload
            }
        } else if store.peers.allSatisfy({ Addr.key($0.address, $0.port) != key }) {
            PeerNet.shared.unpin(host: p.host, port: p.port)
        }
        pairings[key] = p
        WebViewController.shared.emit("pair", pairingDict(p))
        for c in pairWaiters.removeValue(forKey: key) ?? [] { c.resume() }
    }

    private func pairingDict(_ p: Pairing) -> [String: Any] {
        var d: [String: Any] = ["state": p.state, "code": p.code, "address": p.host, "port": p.port,
                                "fingerprint": p.fingerprint, "id": p.hello["id"] ?? NSNull(),
                                "name": p.hello["name"] ?? NSNull(), "platform": p.hello["platform"] ?? NSNull()]
        if let hc = p.hello["hostCode"] { d["hostCode"] = hc }
        if let e = p.error { d["error"] = e }
        if let id = p.peerId, let peer = store.peer(id) { d["peer"] = peerDict(peer) }
        return d
    }

    private func pairWait(_ address: String) async -> [String: Any] {
        guard let a = Addr.parse(address) else { return ["state": "error"] }
        let key = Addr.key(a.host, a.port)
        guard let p = pairings[key] else { return ["state": "none"] }
        if p.state != "pending" { return pairingDict(p) }
        await withCheckedContinuation { (c: CheckedContinuation<Void, Never>) in pairWaiters[key, default: []].append(c) }
        return pairings[key].map(pairingDict) ?? ["state": "none"]
    }

    /// Local unpair: forget the host (its pin, session, saved password, sockets). The protocol has no client-side
    /// unpair endpoint — remove this iPad on the host too (host › Paired devices › Unpair).
    private func unpair(_ id: String) async -> [String: Any] {
        if store.sessions[id] != nil { _ = await sessionClose(id) }
        Sockets.shared.closeAll(peerId: id)
        Secrets.delete(id)
        memPw.removeValue(forKey: id)
        store.remove(id)
        return ["ok": true]
    }

    // MARK: sessions

    private func password(_ id: String, given: String?, reason: String) async throws -> (String, Bool) {
        if let given, !given.isEmpty { return (given, false) }
        if let cached = memPw[id] { return (cached, true) }
        guard Secrets.has(id) else { throw ShellError("bad_password", "Enter the connection password") }
        let pw = try await Secrets.read(id, reason: reason)
        memPw[id] = pw
        return (pw, true)
    }

    private func sessionOpen(_ id: String, password given: String?, remember: Bool) async throws -> [String: Any] {
        guard let peer = store.peer(id) else { throw notPaired() }
        let (pw, fromKeychain) = try await password(id, given: given, reason: "Connect to \(peer.name)")
        let r: PeerResponse
        do {
            r = try await call(nil, request(host: peer.address, port: peer.port, "POST", "/v1/session", json: ["password": pw]))
        } catch let e as ShellError where e.code == "bad_password" && fromKeychain {
            Secrets.delete(id) // the host password changed
            memPw.removeValue(forKey: id)
            throw e
        }
        let o = r.object
        guard let token = o["token"] as? String, !token.isEmpty else { throw ShellError("error", "The device sent no session token") }
        store.sessions[id] = PeerSession(token: token, openedAt: Date(), expiresIn: (o["expiresIn"] as? NSNumber)?.doubleValue, stepUpUntil: nil)
        if remember && !fromKeychain { try? Secrets.save(pw, for: id); memPw[id] = pw }
        if let host = o["host"] as? [String: Any] {
            var updated = peer
            if let n = host["name"] as? String { updated.name = n }
            if let caps = host["capabilities"] as? [String] { updated.capabilities = caps }
            if let v = host["version"] as? String { updated.version = v }
            if updated != peer { store.upsert(updated) }
        }
        var d = sessionDict(id)
        d["host"] = o["host"] ?? NSNull()
        d["passwordSaved"] = Secrets.has(id)
        return d
    }

    private func stepUp(_ id: String, password given: String?) async throws -> [String: Any] {
        guard let peer = store.peer(id) else { throw notPaired() }
        guard store.sessions[id] != nil else { throw ShellError("no_session", "Connect first") }
        let (pw, _) = try await password(id, given: given, reason: "Confirm on \(peer.name)")
        let r = try await call(id, request(peer, "POST", "/v1/session/stepup", json: ["password": pw]))
        let until = (r.object["stepUpUntil"] as? NSNumber)?.int64Value
        store.sessions[id]?.stepUpUntil = until
        return ["stepUpUntil": orNull(until)]
    }

    private func sessionClose(_ id: String) async -> [String: Any] {
        if let peer = store.peer(id), store.sessions[id] != nil, let req = try? request(peer, "DELETE", "/v1/session", timeout: 5) {
            _ = try? await PeerNet.shared.send(req)
        }
        store.sessions.removeValue(forKey: id)
        Sockets.shared.closeAll(peerId: id)
        return ["open": false]
    }

    /// peers.pairCancel {address, port?}: stop waiting; the host's pending request simply expires.
    private func pairCancel(_ address: String, port: Int?) -> [String: Any] {
        guard let a = Addr.parse(address) else { return ["ok": false] }
        let key = Addr.key(a.host, port ?? a.port)
        guard var pr = pairings[key], pr.state == "pending" else { return ["ok": false] }
        pr.state = "cancelled"
        finishPairing(key, pr)
        return ["ok": true]
    }

    // MARK: files.saveAs

    /// {id, path, name?} or {url: "devcon://p/<id>/v1/fs/file?path=…"} (also photo originals etc.).
    /// Streams to Documents/Downloads (visible in Files › On My iPad › DevCon), then opens the share sheet.
    /// Progress: event "download" {path, received, total}.
    private func saveAs(_ p: Params) async throws -> [String: Any] {
        let peerId: String
        let pathAndQuery: String
        if let u = p.string("url"), let comps = URLComponents(string: u), comps.scheme == SchemeHandler.scheme {
            let segs = comps.percentEncodedPath.split(separator: "/").map(String.init)
            guard let first = segs.first, SchemeHandler.isDeviceId(first) else { throw ShellError("bad_request", "Not a device URL") }
            peerId = first.lowercased()
            var rest = "/" + segs.dropFirst().joined(separator: "/")
            if !rest.hasPrefix("/v1/") { rest = "/v1" + rest }
            if let q = comps.percentEncodedQuery { rest += "?" + q }
            pathAndQuery = rest
        } else {
            peerId = try p.require("id")
            let remote = try p.require("path", 1)
            var c = URLComponents()
            c.queryItems = [URLQueryItem(name: "path", value: remote)]
            let q = (c.percentEncodedQuery ?? "").replacingOccurrences(of: "+", with: "%2B")
            pathAndQuery = "/v1/fs/file?" + q
        }
        guard let peer = store.peer(peerId) else { throw notPaired() }
        let req = try request(peer, "GET", pathAndQuery, timeout: 60)
        let fallbackName = p.string("name", 2) ?? p.string("path", 1).map { ($0 as NSString).lastPathComponent } ?? "download"
        let label = p.string("path", 1) ?? pathAndQuery
        let tid = p.string("tid", 3).flatMap { $0.isEmpty ? nil : $0 } ?? UUID().uuidString

        let file = try await Downloader.run(req, suggestedName: fallbackName, label: label, tid: tid)
        WebViewController.shared.presentShare(file)
        let size = (try? FileManager.default.attributesOfItem(atPath: file.path)[.size] as? NSNumber)?.int64Value ?? 0
        return ["name": file.lastPathComponent, "savedTo": "Files › On My iPad › DevCon › Downloads", "size": size, "tid": tid]
    }

    // MARK: rdp.launch

    /// Asks the Windows host to open 3389 for us (step-up required), then hands off to Microsoft's Windows App.
    private func rdpLaunch(_ id: String) async throws -> [String: Any] {
        guard let peer = store.peer(id) else { throw notPaired() }
        let r = try await call(id, request(peer, "POST", "/v1/rdp/open", json: [String: Any]()))
        let port = (r.object["port"] as? NSNumber)?.intValue ?? 3389
        let target = peer.address.contains(":") ? "[\(peer.address)]" : peer.address
        // the Windows account is filled in; a link can never carry the password (the Windows App can remember it)
        var link = "rdp://full%20address=s:\(target):\(port)"
        if let user = r.object["username"] as? String, !user.isEmpty,
           let enc = user.addingPercentEncoding(withAllowedCharacters: .alphanumerics) { link += "&username=s:\(enc)" }
        let rdp = URL(string: link)
        // open() answers false when no app handles rdp:// (canOpenURL would need LSApplicationQueriesSchemes)
        if let rdp, await UIApplication.shared.open(rdp) {
            return ["launched": true, "until": r.object["until"] ?? NSNull()]
        }
        // Microsoft's Windows App on iPad doesn't take rdp:// links: hand it a .rdp connection file instead
        // (share sheet → Windows App). Same settings for every launch: 100 % scale, resolution follows the iPad.
        let user = (r.object["username"] as? String) ?? ""
        let name = (peer.name.isEmpty ? "Laptop" : peer.name).replacingOccurrences(of: "/", with: "-")
        var lines = ["full address:s:\(target):\(port)", "prompt for credentials:i:1", "screen mode id:i:2",
                     "dynamic resolution:i:1", "smart sizing:i:1", "desktopscalefactor:i:100", "session bpp:i:32",
                     "audiomode:i:0", "redirectclipboard:i:1", "autoreconnection enabled:i:1"]
        if !user.isEmpty { lines.append("username:s:\(user)") }
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("\(name).rdp")
        try? FileManager.default.removeItem(at: file)
        try lines.joined(separator: "\r\n").appending("\r\n").write(to: file, atomically: true, encoding: .utf8)
        await MainActor.run { WebViewController.shared.presentShare(file, note: "Choose Windows App to connect (port open for 2 minutes)") }
        return ["launched": true, "file": true, "until": r.object["until"] ?? NSNull()]
    }
}

/// Streams a peer response body to Documents/Downloads/<name>.
enum Downloader {
    /// Running downloads by tid, so files.cancel {tid} can stop one.
    private final class Registry: @unchecked Sendable {
        private let lock = NSLock()
        private var tasks: [String: URLSessionDataTask] = [:]
        private var cancelled: Set<String> = []
        func add(_ tid: String, _ task: URLSessionDataTask) { lock.lock(); tasks[tid] = task; lock.unlock() }
        func remove(_ tid: String) -> Bool {
            lock.lock(); defer { lock.unlock() }
            tasks[tid] = nil
            return cancelled.remove(tid) != nil
        }
        func cancel(_ tid: String) -> Bool {
            lock.lock()
            let t = tasks[tid]
            if t != nil { cancelled.insert(tid) }
            lock.unlock()
            t?.cancel()
            return t != nil
        }
    }
    private static let registry = Registry()

    static func cancel(_ tid: String) -> Bool { Downloader.registry.cancel(tid) }

    private final class State: @unchecked Sendable {
        var handle: FileHandle?
        var url: URL?
        var received: Int64 = 0
        var total: Int64 = -1
        var lastEmit = Date.distantPast
        var failed = false
    }

    static func run(_ req: URLRequest, suggestedName: String, label: String, tid: String) async throws -> URL {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<URL, Error>) in
            let st = State()
            let sink = Sink()
            sink.collect = false
            sink.onResponse = { [unowned sink] http in
                guard (200..<300).contains(http.statusCode) else { sink.collect = true; st.failed = true; return }
                let cd = http.value(forHTTPHeaderField: "Content-Disposition") ?? ""
                let name = Downloader.filename(fromDisposition: cd) ?? suggestedName
                let dest = Downloader.uniqueDestination(Downloader.sanitize(name))
                FileManager.default.createFile(atPath: dest.path, contents: nil)
                st.url = dest
                st.handle = try? FileHandle(forWritingTo: dest)
                st.total = http.expectedContentLength
            }
            sink.onData = { data in
                guard !st.failed, let h = st.handle else { return }
                do { try h.write(contentsOf: data) } catch { st.failed = true }
                st.received += Int64(data.count)
                if Date().timeIntervalSince(st.lastEmit) > 0.4 {
                    st.lastEmit = Date()
                    let received = st.received, total = st.total
                    DispatchQueue.main.async {
                        MainActor.assumeIsolated {
                            WebViewController.shared.emit("download", ["path": label, "tid": tid, "received": received, "total": total])
                        }
                    }
                }
            }
            sink.onDone = { s, error in
                try? st.handle?.close()
                let wasCancelled = Downloader.registry.remove(tid)
                if wasCancelled {
                    if let u = st.url { try? FileManager.default.removeItem(at: u) }
                    return cont.resume(throwing: ShellError("aborted", "Cancelled"))
                }
                if s.pinMismatch {
                    if let u = st.url { try? FileManager.default.removeItem(at: u) }
                    return cont.resume(throwing: ShellError("pin_mismatch", "The device's certificate does not match the one saved at pairing"))
                }
                if let error {
                    if let u = st.url { try? FileManager.default.removeItem(at: u) }
                    return cont.resume(throwing: ShellError.from(error))
                }
                if st.failed || st.url == nil {
                    if let u = st.url { try? FileManager.default.removeItem(at: u) }
                    let status = s.response?.statusCode ?? 0
                    let o = (JSON.parse(s.buffer) as? [String: Any]) ?? [:]
                    return cont.resume(throwing: ShellError(o["code"] as? String ?? "http_\(status)",
                                                            o["error"] as? String ?? "Download failed (HTTP \(status))", status: status))
                }
                let received = st.received
                DispatchQueue.main.async {
                    MainActor.assumeIsolated {
                        WebViewController.shared.emit("download", ["path": label, "tid": tid, "received": received, "total": received, "done": true])
                    }
                }
                cont.resume(returning: st.url!)
            }
            let task = PeerNet.shared.start(req, sink: sink)
            Downloader.registry.add(tid, task)
        }
    }

    static func downloadsDir() -> URL {
        let dir = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Downloads", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    static func uniqueDestination(_ name: String) -> URL {
        let dir = downloadsDir()
        var dest = dir.appendingPathComponent(name)
        let base = (name as NSString).deletingPathExtension, ext = (name as NSString).pathExtension
        var n = 1
        while FileManager.default.fileExists(atPath: dest.path) {
            dest = dir.appendingPathComponent("\(base) \(n)" + (ext.isEmpty ? "" : ".\(ext)"))
            n += 1
        }
        return dest
    }

    static func sanitize(_ name: String) -> String {
        let cleaned = name.replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: ":", with: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return cleaned.isEmpty || cleaned == "." || cleaned == ".." ? "download" : cleaned
    }

    static func filename(fromDisposition cd: String) -> String? {
        let parts = cd.split(separator: ";").map { $0.trimmingCharacters(in: .whitespaces) }
        for part in parts where part.lowercased().hasPrefix("filename*=") {
            let v = part.dropFirst("filename*=".count)
            if let r = v.range(of: "''"), let decoded = String(v[r.upperBound...]).removingPercentEncoding, !decoded.isEmpty {
                return decoded
            }
        }
        for part in parts where part.lowercased().hasPrefix("filename=") {
            let v = part.dropFirst("filename=".count).trimmingCharacters(in: CharacterSet(charactersIn: "\""))
            if !v.isEmpty { return v }
        }
        return nil
    }
}
