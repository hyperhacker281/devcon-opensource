import Foundation
import Security

/// Per-request callbacks. All callbacks run on the owning PeerNet's serial delegate queue, in order.
final class Sink: @unchecked Sendable {
    var collect = true                 // accumulate the body into `buffer`
    var buffer = Data()
    var response: HTTPURLResponse?
    var serverFingerprint: String?     // SHA-256 of the peer's leaf certificate DER (seen during the handshake)
    var serverDeviceId: String?        // device id derived from the peer certificate's public key
    var pinMismatch = false

    // @Sendable: these are formed on the main actor but always run on the delegate queue.
    var onResponse: (@Sendable (HTTPURLResponse) -> Void)?
    var onData: (@Sendable (Data) -> Void)?
    var onDone: (@Sendable (Sink, Error?) -> Void)?
    // WebSocket
    var onOpen: (@Sendable () -> Void)?
    var onClose: (@Sendable (Int, String) -> Void)?
}

struct PeerResponse: Sendable {
    let status: Int
    let headers: [String: String]      // lower-cased names
    let body: Data
    let fingerprint: String?
    let deviceId: String?

    var json: Any? { JSON.parse(body) }
    var object: [String: Any] { (json as? [String: Any]) ?? [:] }

    /// Throws the host's `{error, code}` for 4xx/5xx.
    func check() throws {
        guard status >= 400 else { return }
        let o = object
        throw ShellError(o["code"] as? String ?? "http_\(status)",
                         o["error"] as? String ?? HTTPURLResponse.localizedString(forStatusCode: status),
                         status: status)
    }
}

/// HTTPS + WebSocket transport to peers with mutual TLS:
/// - client certificate = the device identity (Identity.swift), sent on NSURLAuthenticationMethodClientCertificate;
/// - server trust = SHA-256 of the leaf certificate DER must equal the fingerprint pinned at pairing
///   (NSURLAuthenticationMethodServerTrust); anything else cancels the handshake before any HTTP byte is sent.
/// A `probe` instance (one per /v1/hello probe, then invalidated) accepts any server certificate and only records
/// its fingerprint — that is the trust-on-first-use step before pairing; nothing but /v1/hello goes over it.
final class PeerNet: NSObject, URLSessionDataDelegate, URLSessionWebSocketDelegate, @unchecked Sendable {
    static let shared = PeerNet(probe: false)

    private let isProbe: Bool
    private let lock = NSLock()
    private var pins: [String: String] = [:]
    private var sinks: [Int: Sink] = [:]
    private var session: URLSession!

    init(probe: Bool) {
        isProbe = probe
        super.init()
        let cfg = URLSessionConfiguration.ephemeral
        cfg.tlsMinimumSupportedProtocolVersion = .TLSv13
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        cfg.urlCache = nil
        cfg.httpCookieStorage = nil
        cfg.httpShouldSetCookies = false
        cfg.httpMaximumConnectionsPerHost = 6
        cfg.timeoutIntervalForRequest = probe ? 6 : 60
        cfg.timeoutIntervalForResource = probe ? 15 : 7 * 24 * 3600
        cfg.waitsForConnectivity = false
        let q = OperationQueue()
        q.maxConcurrentOperationCount = 1
        q.name = probe ? "devcon.probe" : "devcon.net"
        session = URLSession(configuration: cfg, delegate: self, delegateQueue: q)
    }

    func invalidate() { session.finishTasksAndInvalidate() }

    static func hostKey(_ host: String, _ port: Int) -> String {
        host.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "[]")) + ":" + String(port)
    }

    func pin(host: String, port: Int, fingerprint: String) {
        lock.lock(); pins[Self.hostKey(host, port)] = fingerprint.lowercased(); lock.unlock()
    }

    func unpin(host: String, port: Int) {
        lock.lock(); pins.removeValue(forKey: Self.hostKey(host, port)); lock.unlock()
    }

    // MARK: tasks

    @discardableResult
    func start(_ request: URLRequest, sink: Sink) -> URLSessionDataTask {
        let task = session.dataTask(with: request)
        lock.lock(); sinks[task.taskIdentifier] = sink; lock.unlock()
        task.resume()
        return task
    }

    func webSocket(_ request: URLRequest, sink: Sink) -> URLSessionWebSocketTask {
        let task = session.webSocketTask(with: request)
        task.maximumMessageSize = 32 << 20 // screen key frames can exceed the 1 MB default
        lock.lock(); sinks[task.taskIdentifier] = sink; lock.unlock()
        task.resume()
        return task
    }

    /// Buffered request -> response. Non-2xx statuses are returned, not thrown (call `check()`).
    func send(_ request: URLRequest) async throws -> PeerResponse {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<PeerResponse, Error>) in
            let sink = Sink()
            sink.onDone = { s, error in
                if s.pinMismatch {
                    cont.resume(throwing: ShellError("pin_mismatch",
                        "This device's certificate no longer matches the one saved at pairing. Connection refused. If you reinstalled DevCon on it, unpair and pair again."))
                    return
                }
                if let error { cont.resume(throwing: ShellError.from(error)); return }
                guard let r = s.response else { cont.resume(throwing: ShellError("unreachable", "No response from the device")); return }
                var h: [String: String] = [:]
                for (k, v) in r.allHeaderFields { h[String(describing: k).lowercased()] = String(describing: v) }
                cont.resume(returning: PeerResponse(status: r.statusCode, headers: h, body: s.buffer,
                                                    fingerprint: s.serverFingerprint, deviceId: s.serverDeviceId))
            }
            start(request, sink: sink)
        }
    }

    private func sink(for task: URLSessionTask) -> Sink? {
        lock.lock(); defer { lock.unlock() }
        return sinks[task.taskIdentifier]
    }

    // MARK: URLSession delegate

    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let space = challenge.protectionSpace
        switch space.authenticationMethod {
        case NSURLAuthenticationMethodServerTrust:
            guard let trust = space.serverTrust,
                  let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
                  let leaf = chain.first else {
                completionHandler(.cancelAuthenticationChallenge, nil)
                return
            }
            let fp = (SecCertificateCopyData(leaf) as Data).sha256Hex
            let s = sink(for: task)
            s?.serverFingerprint = fp
            s?.serverDeviceId = Identity.deviceId(of: leaf)
            if isProbe {
                completionHandler(.useCredential, URLCredential(trust: trust))
                return
            }
            lock.lock(); let want = pins[Self.hostKey(space.host, space.port)]; lock.unlock()
            if let want, want == fp {
                completionHandler(.useCredential, URLCredential(trust: trust))
            } else {
                s?.pinMismatch = true
                completionHandler(.cancelAuthenticationChallenge, nil)
            }
        case NSURLAuthenticationMethodClientCertificate:
            if let id = Identity.shared.current() {
                completionHandler(.useCredential, URLCredential(identity: id.identity, certificates: nil, persistence: .forSession))
            } else {
                completionHandler(.performDefaultHandling, nil)
            }
        default:
            completionHandler(.performDefaultHandling, nil)
        }
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        if let s = sink(for: dataTask), let http = response as? HTTPURLResponse {
            s.response = http
            s.onResponse?(http)
        }
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        guard let s = sink(for: dataTask) else { return }
        if s.collect { s.buffer.append(data) }
        s.onData?(data)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, needNewBodyStream completionHandler: @escaping (InputStream?) -> Void) {
        completionHandler(nil)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.lock(); let s = sinks.removeValue(forKey: task.taskIdentifier); lock.unlock()
        guard let s else { return }
        if s.response == nil, let http = task.response as? HTTPURLResponse { s.response = http }
        s.onDone?(s, error)
    }

    func urlSession(_ session: URLSession, webSocketTask: URLSessionWebSocketTask, didOpenWithProtocol proto: String?) {
        sink(for: webSocketTask)?.onOpen?()
    }

    func urlSession(_ session: URLSession, webSocketTask: URLSessionWebSocketTask,
                    didCloseWith closeCode: URLSessionWebSocketTask.CloseCode, reason: Data?) {
        let text = reason.flatMap { String(data: $0, encoding: .utf8) } ?? ""
        sink(for: webSocketTask)?.onClose?(closeCode.rawValue, text)
    }
}
