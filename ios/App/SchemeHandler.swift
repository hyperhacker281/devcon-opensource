import Foundation
import WebKit

/// `devcon://p/...` — one origin for both the bundled UI and peer traffic, so the page never needs CORS:
///   devcon://p/index.html, devcon://p/app.js …          -> files of the bundled ui/ folder (DevCon.app/ui/)
///   devcon://p/<deviceId>/v1/<path>?<query>             -> https://<peer>:47100/v1/<path>?<query>
///   devcon://p/<deviceId>/<path>                        -> same, "/v1" is prepended when missing
/// A first path segment of exactly 16 hex characters is a device id; anything else is a UI file.
/// The proxy adds `Authorization: Bearer <session token>`, pins the peer certificate (PeerNet), forwards
/// Range/If-Range and other request headers, and streams the response (206 + Content-Range pass through, so
/// <video> seeking and large downloads work without buffering whole files).
@MainActor
final class SchemeHandler: NSObject, WKURLSchemeHandler {
    static let scheme = "devcon"
    static let host = "p"
    static let base = "devcon://p/"

    private struct Live {
        let schemeTask: any WKURLSchemeTask
        var urlTask: URLSessionTask?
        var responded = false
    }

    private var live: [ObjectIdentifier: Live] = [:]
    private let uiRoot: URL? = Bundle.main.resourceURL?.appendingPathComponent("ui", isDirectory: true)

    private static let dropRequestHeaders: Set<String> = [
        "host", "origin", "referer", "cookie", "authorization", "connection", "content-length",
        "accept-encoding", "x-devcon-local",
    ]

    // MARK: WKURLSchemeHandler

    func webView(_ webView: WKWebView, start urlSchemeTask: any WKURLSchemeTask) {
        guard let url = urlSchemeTask.request.url,
              let comps = URLComponents(url: url, resolvingAgainstBaseURL: false) else {
            return respond(urlSchemeTask, status: 400, json: ["error": "Bad URL", "code": "bad_request"])
        }
        if (urlSchemeTask.request.httpMethod ?? "GET").uppercased() == "OPTIONS" {
            return respond(urlSchemeTask, status: 204, body: Data(), type: "text/plain")
        }
        let segments = comps.percentEncodedPath.split(separator: "/", omittingEmptySubsequences: true).map(String.init)
        if let first = segments.first, Self.isDeviceId(first) {
            var rest = "/" + segments.dropFirst().joined(separator: "/")
            if comps.percentEncodedPath.hasSuffix("/") && rest != "/" { rest += "/" }
            if !(rest == "/v1" || rest.hasPrefix("/v1/")) { rest = "/v1" + (rest == "/" ? "" : rest) }
            if let q = comps.percentEncodedQuery, !q.isEmpty { rest += "?" + q }
            proxy(urlSchemeTask, deviceId: first.lowercased(), pathAndQuery: rest)
        } else {
            serveStatic(urlSchemeTask, segments: segments.map { $0.removingPercentEncoding ?? $0 })
        }
    }

    func webView(_ webView: WKWebView, stop urlSchemeTask: any WKURLSchemeTask) {
        let key = ObjectIdentifier(urlSchemeTask as AnyObject)
        if let l = live.removeValue(forKey: key) { l.urlTask?.cancel() }
    }

    static func isDeviceId(_ s: String) -> Bool {
        s.count == 16 && s.allSatisfy { $0.isHexDigit }
    }

    // MARK: static UI

    private func serveStatic(_ task: any WKURLSchemeTask, segments: [String]) {
        guard let root = uiRoot?.standardizedFileURL else {
            return respond(task, status: 404, body: Data("ui/ missing from the app bundle".utf8), type: "text/plain")
        }
        var file = root.appendingPathComponent(segments.isEmpty ? "index.html" : segments.joined(separator: "/")).standardizedFileURL
        var isDir: ObjCBool = false
        if FileManager.default.fileExists(atPath: file.path, isDirectory: &isDir), isDir.boolValue {
            file = file.appendingPathComponent("index.html")
        }
        guard file.path == root.path || file.path.hasPrefix(root.path + "/"),
              let data = try? Data(contentsOf: file) else {
            return respond(task, status: 404, body: Data("Not found".utf8), type: "text/plain")
        }
        respond(task, status: 200, body: data, type: Self.mime(file.pathExtension))
    }

    static func mime(_ ext: String) -> String {
        switch ext.lowercased() {
        case "html", "htm": return "text/html; charset=utf-8"
        case "js", "mjs": return "text/javascript; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "json", "map": return "application/json; charset=utf-8"
        case "webmanifest": return "application/manifest+json"
        case "txt": return "text/plain; charset=utf-8"
        case "svg": return "image/svg+xml"
        case "png": return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "gif": return "image/gif"
        case "webp": return "image/webp"
        case "ico": return "image/x-icon"
        case "woff": return "font/woff"
        case "woff2": return "font/woff2"
        case "ttf": return "font/ttf"
        case "otf": return "font/otf"
        case "wasm": return "application/wasm"
        case "mp3": return "audio/mpeg"
        case "mp4": return "video/mp4"
        default: return "application/octet-stream"
        }
    }

    // MARK: proxy

    private func proxy(_ task: any WKURLSchemeTask, deviceId: String, pathAndQuery: String) {
        let store = PeerStore.shared
        guard let peer = store.peer(deviceId) else {
            return respond(task, status: 404, json: ["error": "This iPad is not paired with that device", "code": "not_paired"])
        }
        guard let target = store.url(peer, pathAndQuery), let origin = task.request.url else {
            return respond(task, status: 400, json: ["error": "Bad path", "code": "bad_request"])
        }
        var req = URLRequest(url: target, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 60)
        req.httpMethod = task.request.httpMethod ?? "GET"
        for (k, v) in task.request.allHTTPHeaderFields ?? [:] where !Self.dropRequestHeaders.contains(k.lowercased()) {
            req.setValue(v, forHTTPHeaderField: k)
        }
        if let token = store.token(deviceId) { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        if let body = task.request.httpBody {
            req.httpBody = body
        } else if let stream = task.request.httpBodyStream {
            req.httpBodyStream = stream
        }

        let key = ObjectIdentifier(task as AnyObject)
        live[key] = Live(schemeTask: task)

        let sink = Sink()
        sink.collect = false
        sink.onResponse = { [weak self] http in
            var headers: [String: String] = [:]
            for (k, v) in http.allHeaderFields { headers[String(describing: k)] = String(describing: v) }
            // URLSession has already decoded any Content-Encoding; don't let WebKit try again.
            if let enc = headers.first(where: { $0.key.lowercased() == "content-encoding" })?.key {
                headers.removeValue(forKey: enc)
                if let len = headers.first(where: { $0.key.lowercased() == "content-length" })?.key { headers.removeValue(forKey: len) }
            }
            headers["Access-Control-Allow-Origin"] = "*"
            let response = HTTPURLResponse(url: origin, statusCode: http.statusCode, httpVersion: "HTTP/1.1", headerFields: headers)
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.deliverResponse(key, response) }
            }
        }
        sink.onData = { [weak self] data in
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.deliverData(key, data) }
            }
        }
        sink.onDone = { [weak self] s, error in
            let mismatch = s.pinMismatch
            DispatchQueue.main.async {
                MainActor.assumeIsolated { self?.deliverDone(key, error: error, pinMismatch: mismatch) }
            }
        }
        live[key]?.urlTask = PeerNet.shared.start(req, sink: sink)
    }

    private func deliverResponse(_ key: ObjectIdentifier, _ response: HTTPURLResponse?) {
        guard let l = live[key], let response else { return }
        l.schemeTask.didReceive(response)
        live[key]?.responded = true
    }

    private func deliverData(_ key: ObjectIdentifier, _ data: Data) {
        guard let l = live[key], l.responded else { return }
        l.schemeTask.didReceive(data)
    }

    private func deliverDone(_ key: ObjectIdentifier, error: Error?, pinMismatch: Bool) {
        guard let l = live.removeValue(forKey: key) else { return }
        if l.responded {
            if let error { l.schemeTask.didFailWithError(error) } else { l.schemeTask.didFinish() }
            return
        }
        let e: ShellError = pinMismatch
            ? ShellError("pin_mismatch", "The device's certificate does not match the one saved at pairing")
            : ShellError.from(error ?? URLError(.badServerResponse))
        respond(l.schemeTask, status: 502, json: e.payload)
    }

    // MARK: responses

    private func respond(_ task: any WKURLSchemeTask, status: Int, json: [String: Any]) {
        let data = (try? JSONSerialization.data(withJSONObject: json)) ?? Data("{}".utf8)
        respond(task, status: status, body: data, type: "application/json; charset=utf-8")
    }

    private func respond(_ task: any WKURLSchemeTask, status: Int, body: Data, type: String) {
        guard let url = task.request.url,
              let r = HTTPURLResponse(url: url, statusCode: status, httpVersion: "HTTP/1.1", headerFields: [
                  "Content-Type": type,
                  "Content-Length": String(body.count),
                  "Cache-Control": "no-cache",
                  "Access-Control-Allow-Origin": "*",
                  "Access-Control-Allow-Methods": "GET, PUT, POST, DELETE, OPTIONS",
                  "Access-Control-Allow-Headers": "*",
              ]) else { return }
        task.didReceive(r)
        if !body.isEmpty { task.didReceive(body) }
        task.didFinish()
    }
}
