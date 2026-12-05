import Foundation

/// WebSockets to peers (/v1/ws live channel, /v1/screen). A WKURLSchemeHandler can't carry WebSockets, so the
/// shell opens them natively with URLSessionWebSocketTask on the pinned mutual-TLS session and relays frames:
///   page -> shell: ws.open {id, path} -> wsId · ws.send {wsId, text} | {wsId, base64} · ws.close {wsId, code?, reason?}
///   shell -> page: window.__devconWs(wsId, type, data)
///     type "open"   data null
///     type "text"   data string
///     type "binary" data base64 string
///     type "close"  data {code, reason}
///     type "error"  data {error, code, status}   (always followed by nothing; the socket is gone)
/// Events are coalesced: everything that arrived in one main-queue turn goes to the page in one evaluateJavaScript.
@MainActor
final class Sockets {
    static let shared = Sockets()

    private var tasks: [String: (task: URLSessionWebSocketTask, peerId: String)] = [:]
    private var counter = 0
    private var pending: [String] = []
    private var flushScheduled = false

    func open(peer: Peer, token: String?, path: String) throws -> String {
        var p = path.hasPrefix("/") ? path : "/" + path
        if !(p == "/v1" || p.hasPrefix("/v1/")) { p = "/v1" + p }
        guard let url = PeerStore.shared.url(peer, p, scheme: "wss") else { throw ShellError("bad_request", "Bad WebSocket path") }
        var req = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 30)
        if let token { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }

        counter += 1
        let wsId = "ws\(counter)"
        let sink = Sink()
        sink.collect = false
        sink.onOpen = { [weak self] in
            DispatchQueue.main.async { MainActor.assumeIsolated { self?.event(wsId, "open", nil) } }
        }
        sink.onClose = { [weak self] code, reason in
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.ended(wsId, "close", ["code": code, "reason": reason]) }
            }
        }
        sink.onDone = { [weak self] s, error in
            let status = s.response?.statusCode ?? 0
            let payload: [String: Any]
            if s.pinMismatch {
                payload = ShellError("pin_mismatch", "The device's certificate does not match the one saved at pairing").payload
            } else if status >= 400 {
                payload = ["error": "WebSocket refused (HTTP \(status))", "code": status == 403 ? "forbidden" : "http_\(status)", "status": status]
            } else if let error {
                payload = ShellError.from(error).payload
            } else {
                payload = ["code": 1000, "reason": ""]
            }
            let isError = s.pinMismatch || status >= 400 || error != nil
            let body = JSON.literal(payload)
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.endedRaw(wsId, isError ? "error" : "close", body) }
            }
        }
        let task = PeerNet.shared.webSocket(req, sink: sink)
        tasks[wsId] = (task, peer.id)
        receive(wsId, task)
        return wsId
    }

    func send(_ wsId: String, text: String?, base64: String?) throws {
        guard let t = tasks[wsId]?.task else { throw ShellError("not_found", "WebSocket \(wsId) is not open") }
        let message: URLSessionWebSocketTask.Message
        if let text {
            message = .string(text)
        } else if let base64, let data = Data(base64Encoded: base64) {
            message = .data(data)
        } else {
            throw ShellError("bad_request", "ws.send needs text or base64")
        }
        t.send(message) { [weak self] error in
            guard let error else { return }
            let body = JSON.literal(ShellError.from(error).payload)
            DispatchQueue.main.async { MainActor.assumeIsolated { self?.endedRaw(wsId, "error", body) } }
        }
    }

    func close(_ wsId: String, code: Int?, reason: String?) {
        guard let t = tasks.removeValue(forKey: wsId)?.task else { return }
        let c = URLSessionWebSocketTask.CloseCode(rawValue: code ?? 1000) ?? .normalClosure
        t.cancel(with: c, reason: reason.map { Data($0.utf8) })
        event(wsId, "close", ["code": c.rawValue, "reason": reason ?? ""])
    }

    func closeAll(peerId: String) {
        for (id, entry) in tasks where entry.peerId == peerId { close(id, code: 1000, reason: "session closed") }
    }

    // MARK: internals

    private nonisolated func receive(_ wsId: String, _ task: URLSessionWebSocketTask) {
        task.receive { [weak self] result in
            guard case .success(let message) = result else { return } // close/error arrive via the delegate
            let type: String
            let data: String
            switch message {
            case .string(let s): type = "text"; data = JSON.string(s)
            case .data(let d): type = "binary"; data = JSON.string(d.base64EncodedString())
            @unknown default: return
            }
            DispatchQueue.main.async { MainActor.assumeIsolated { self?.queue(wsId, type, data) } }
            self?.receive(wsId, task)
        }
    }

    private func ended(_ wsId: String, _ type: String, _ data: [String: Any]) {
        endedRaw(wsId, type, JSON.literal(data))
    }

    private func endedRaw(_ wsId: String, _ type: String, _ literal: String) {
        // Only the first close/error is reported; ws.close already reported its own.
        guard tasks.removeValue(forKey: wsId) != nil else { return }
        queue(wsId, type, literal)
    }

    private func event(_ wsId: String, _ type: String, _ data: Any?) {
        queue(wsId, type, JSON.literal(data))
    }

    private func queue(_ wsId: String, _ type: String, _ literal: String) {
        pending.append("f(\(JSON.string(wsId)),\(JSON.string(type)),\(literal))")
        guard !flushScheduled else { return }
        flushScheduled = true
        DispatchQueue.main.async { [weak self] in MainActor.assumeIsolated { self?.flush() } }
    }

    private func flush() {
        flushScheduled = false
        guard !pending.isEmpty else { return }
        let body = pending.joined(separator: ";")
        pending.removeAll(keepingCapacity: true)
        WebViewController.shared.evaluate("(function(f){if(typeof f!=='function')return;\(body)})(window.__devconWs)")
    }
}
