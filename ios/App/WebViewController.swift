import UIKit
import WebKit

// The shared DevCon web UI (bundled ui/) in a WKWebView, served from devcon://p/ by SchemeHandler.
// Bridge (PROTOCOL §6):
//   page -> shell: window.webkit.messageHandlers.devcon.postMessage({id, method, params})  (object or JSON string)
//   shell -> page: window.__devconReply(id, ok, data)    data = result, or {error, code, message, status}
//   shell -> page events: window.__devconEvent(name, data)  ("pair", "download", "net", "app")
//   WebSockets: see Sockets.swift (window.__devconWs)
@MainActor
final class WebViewController: UIViewController, WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate, WKDownloadDelegate {
    static let shared = WebViewController()

    private var web: WKWebView!
    private let schemeHandler = SchemeHandler()
    private let offline = UIView()
    private let hud = UILabel()
    private var offlineDismissed = false
    private var watcher: Net.Watcher?
    private var downloads: [WKDownload: URL] = [:]
    // Normal: the page starts below the status bar. Full screen (app.immersive): it starts at the very top edge.
    private var topSafe: NSLayoutConstraint!
    private var topEdge: NSLayoutConstraint!
    private(set) var immersive = false

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground

        let ucc = WKUserContentController()
        ucc.add(WeakHandler(self), name: "devcon")
        ucc.addUserScript(WKUserScript(source: bootScript(), injectionTime: .atDocumentStart, forMainFrameOnly: true))
        let cfg = WKWebViewConfiguration()
        cfg.userContentController = ucc
        cfg.setURLSchemeHandler(schemeHandler, forURLScheme: SchemeHandler.scheme)
        cfg.applicationNameForUserAgent = "Mobile/15E148 DevConiPad/\(AppInfo.version)"
        cfg.allowsInlineMediaPlayback = true
        cfg.mediaTypesRequiringUserActionForPlayback = []
        cfg.websiteDataStore = .default()
        cfg.preferences.javaScriptCanOpenWindowsAutomatically = false

        web = WKWebView(frame: .zero, configuration: cfg)
        web.navigationDelegate = self
        web.uiDelegate = self
        web.allowsLinkPreview = false
        web.isInspectable = true
        // Drag & drop: WKWebView accepts files dragged in from Files/Photos and delivers them to the page's
        // drop handlers (DataTransfer.files) and <input type=file>; nothing must replace its drop interaction.
        web.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(web)

        buildOffline()
        buildHud()
        topSafe = web.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor)
        topEdge = web.topAnchor.constraint(equalTo: view.topAnchor)
        NSLayoutConstraint.activate([
            topSafe,
            web.bottomAnchor.constraint(equalTo: view.bottomAnchor),
            web.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            web.trailingAnchor.constraint(equalTo: view.trailingAnchor),
        ])
        watcher = Net.Watcher { [weak self] in
            MainActor.assumeIsolated { self?.checkNetwork() }
        }
        load()
        checkNetwork()
    }

    // MARK: page

    private func bootScript() -> String {
        let me = Identity.shared.current()
        return """
        window.__devcon = { platform: "ios", device: "iPad", scheme: "devcon", base: \(JSON.string(SchemeHandler.base)),
          version: \(JSON.string(AppInfo.version)), id: \(JSON.string(me?.deviceId ?? "")), host: false,
          post: function (m) { window.webkit.messageHandlers.devcon.postMessage(m); } };
        """
    }

    private func load() {
        if let url = URL(string: SchemeHandler.base + "index.html") { web.load(URLRequest(url: url)) }
    }

    func evaluate(_ js: String) {
        guard isViewLoaded, web != nil else { return }
        web.evaluateJavaScript(js, completionHandler: nil)
    }

    func emit(_ name: String, _ data: Any?) {
        evaluate("window.__devconEvent && window.__devconEvent(\(JSON.string(name)), \(JSON.literal(data)))")
    }

    func becameActive() {
        checkNetwork()
        emit("app", ["state": "active"])
    }

    func wentToBackground() {
        emit("app", ["state": "background"])
    }

    /// Full screen for the screen view: the web view covers the whole display edge to edge (the SwiftUI side hides the
    /// status bar and home indicator and ignores all safe areas); the page lays out the picture with object-fit: contain.
    func setImmersive(_ on: Bool) {
        guard on != immersive else { return }
        immersive = on
        guard isViewLoaded, web != nil else { return }
        if on { topSafe.isActive = false; topEdge.isActive = true } else { topEdge.isActive = false; topSafe.isActive = true }
        view.backgroundColor = on ? .black : .systemBackground
        web.scrollView.contentInsetAdjustmentBehavior = on ? .never : .automatic
        web.scrollView.contentOffset = .zero
        view.setNeedsLayout()
        view.layoutIfNeeded()
        setNeedsStatusBarAppearanceUpdate()
        setNeedsUpdateOfHomeIndicatorAutoHidden()
    }

    override var prefersStatusBarHidden: Bool { immersive }
    override var prefersHomeIndicatorAutoHidden: Bool { immersive }

    // MARK: bridge

    func userContentController(_ ucc: WKUserContentController, didReceive message: WKScriptMessage) {
        var body: Any = message.body
        if let s = body as? String, let parsed = JSON.parse(Data(s.utf8)) { body = parsed }
        guard let m = body as? [String: Any], let method = m["method"] as? String else { return }
        let id = m["id"]
        let params = m["params"]
        Task { @MainActor in
            do {
                let result = try await Shell.shared.handle(method, params)
                self.reply(id, ok: true, result)
            } catch {
                self.reply(id, ok: false, ShellError.from(error).payload)
            }
        }
    }

    private func reply(_ id: Any?, ok: Bool, _ data: Any?) {
        evaluate("window.__devconReply && window.__devconReply(\(JSON.literal(id)), \(ok), \(JSON.literal(data)))")
    }

    // MARK: navigation

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction) async -> WKNavigationActionPolicy {
        guard let url = action.request.url, let scheme = url.scheme?.lowercased() else { return .cancel }
        switch scheme {
        case SchemeHandler.scheme, "about", "blob", "data":
            return action.shouldPerformDownload ? .download : .allow
        default:
            // http(s), rdp:, mailto: … never load inside the shell
            _ = await UIApplication.shared.open(url)
            return .cancel
        }
    }

    func webView(_ webView: WKWebView, decidePolicyFor response: WKNavigationResponse) async -> WKNavigationResponsePolicy {
        let cd = ((response.response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Content-Disposition") ?? "").lowercased()
        return cd.hasPrefix("attachment") || !response.canShowMIMEType ? .download : .allow
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) { download.delegate = self }
    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) { download.delegate = self }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for action: WKNavigationAction,
                 windowFeatures: WKWindowFeatures) -> WKWebView? {
        if let url = action.request.url {
            if url.scheme == SchemeHandler.scheme { webView.load(action.request) } else { UIApplication.shared.open(url) }
        }
        return nil
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { webView.reload() }

    // MARK: JS dialogs (alert/confirm/prompt do nothing in WKWebView without these)

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo) async {
        let _: Bool = await ask(message, cancel: nil, ok: "OK", value: { _ in true }, otherwise: true)
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo) async -> Bool {
        await ask(message, cancel: "Cancel", ok: "OK", value: { _ in true }, otherwise: false)
    }

    func webView(_ webView: WKWebView, runJavaScriptTextInputPanelWithPrompt prompt: String, defaultText: String?,
                 initiatedByFrame frame: WKFrameInfo) async -> String? {
        await ask(prompt, cancel: "Cancel", ok: "OK", field: defaultText ?? "", value: { $0 ?? "" }, otherwise: nil)
    }

    /// Shows an alert; resolves with `value(textFieldText)` on OK, `otherwise` on Cancel or when it can't be shown.
    private func ask<T>(_ message: String, cancel: String?, ok: String, field: String? = nil,
                        value: @escaping (String?) -> T, otherwise: T) async -> T {
        guard view.window != nil, presentedViewController == nil else { return otherwise }
        return await withCheckedContinuation { (cont: CheckedContinuation<T, Never>) in
            let a = UIAlertController(title: nil, message: message, preferredStyle: .alert)
            if let field { a.addTextField { $0.text = field } }
            if let cancel { a.addAction(UIAlertAction(title: cancel, style: .cancel) { _ in cont.resume(returning: otherwise) }) }
            a.addAction(UIAlertAction(title: ok, style: .default) { [weak a] _ in cont.resume(returning: value(a?.textFields?.first?.text)) })
            present(a, animated: true)
        }
    }

    // MARK: WKDownload (blob/data links the page downloads itself) -> Documents/Downloads -> share sheet

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String) async -> URL? {
        let dest = Downloader.uniqueDestination(Downloader.sanitize(suggestedFilename))
        downloads[download] = dest
        return dest
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let url = downloads.removeValue(forKey: download) else { return }
        presentShare(url)
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        downloads.removeValue(forKey: download)
        show("Download failed: \(error.localizedDescription)", bad: true)
    }

    func presentShare(_ url: URL, note: String? = "Saved in Files › DevCon › Downloads") {
        if let note { show(note) }
        guard view.window != nil, presentedViewController == nil else { return }
        let sheet = UIActivityViewController(activityItems: [url], applicationActivities: nil)
        sheet.popoverPresentationController?.sourceView = view
        sheet.popoverPresentationController?.sourceRect = CGRect(x: view.bounds.midX, y: view.bounds.midY, width: 1, height: 1)
        sheet.popoverPresentationController?.permittedArrowDirections = []
        present(sheet, animated: true)
    }

    // MARK: Tailscale-off screen

    private func checkNetwork() {
        let up = Net.tailscaleUp()
        if up { offlineDismissed = false }
        offline.isHidden = up || offlineDismissed
        if !offline.isHidden { view.bringSubviewToFront(offline) }
        emit("net", ["tailscale": up])
    }

    private func buildOffline() {
        let icon = UIImageView(image: UIImage(systemName: "network.slash"))
        icon.tintColor = .secondaryLabel
        icon.preferredSymbolConfiguration = .init(pointSize: 48)
        let title = UILabel()
        title.text = "Tailscale is off"
        title.font = .preferredFont(forTextStyle: .title2)
        let body = UILabel()
        body.text = "DevCon reaches your devices only through your tailnet. Turn Tailscale on, then come back."
        body.textColor = .secondaryLabel
        body.numberOfLines = 0
        body.textAlignment = .center

        let open = UIButton(configuration: .borderedProminent())
        open.setTitle("Open Tailscale", for: .normal)
        open.addAction(UIAction { _ in
            guard let ts = URL(string: "tailscale://") else { return }
            UIApplication.shared.open(ts) { ok in
                if !ok, let store = URL(string: "https://apps.apple.com/app/tailscale/id1470499037") { UIApplication.shared.open(store) }
            }
        }, for: .touchUpInside)
        let retry = UIButton(configuration: .bordered())
        retry.setTitle("Try again", for: .normal)
        retry.addAction(UIAction { [weak self] _ in self?.checkNetwork() }, for: .touchUpInside)
        let skip = UIButton(configuration: .plain())
        skip.setTitle("Continue anyway", for: .normal)
        skip.addAction(UIAction { [weak self] _ in
            self?.offlineDismissed = true
            self?.offline.isHidden = true
        }, for: .touchUpInside)

        let stack = UIStackView(arrangedSubviews: [icon, title, body, open, retry, skip])
        stack.axis = .vertical
        stack.alignment = .center
        stack.spacing = 14
        stack.translatesAutoresizingMaskIntoConstraints = false
        offline.addSubview(stack)
        offline.backgroundColor = .systemBackground
        offline.isHidden = true
        offline.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(offline)
        NSLayoutConstraint.activate([
            offline.topAnchor.constraint(equalTo: view.topAnchor),
            offline.bottomAnchor.constraint(equalTo: view.bottomAnchor),
            offline.leadingAnchor.constraint(equalTo: view.leadingAnchor),
            offline.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            stack.centerXAnchor.constraint(equalTo: offline.centerXAnchor),
            stack.centerYAnchor.constraint(equalTo: offline.centerYAnchor),
            stack.widthAnchor.constraint(lessThanOrEqualToConstant: 440),
            stack.leadingAnchor.constraint(greaterThanOrEqualTo: offline.leadingAnchor, constant: 32),
            stack.trailingAnchor.constraint(lessThanOrEqualTo: offline.trailingAnchor, constant: -32),
        ])
    }

    private func buildHud() {
        hud.font = .preferredFont(forTextStyle: .subheadline)
        hud.textColor = .white
        hud.textAlignment = .center
        hud.numberOfLines = 2
        hud.layer.cornerRadius = 14
        hud.layer.masksToBounds = true
        hud.alpha = 0
        hud.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(hud)
        NSLayoutConstraint.activate([
            hud.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            hud.bottomAnchor.constraint(equalTo: view.safeAreaLayoutGuide.bottomAnchor, constant: -24),
            hud.widthAnchor.constraint(lessThanOrEqualToConstant: 480),
            hud.heightAnchor.constraint(greaterThanOrEqualToConstant: 40),
        ])
    }

    func show(_ text: String, bad: Bool = false) {
        guard isViewLoaded else { return }
        hud.text = "   \(text)   "
        hud.backgroundColor = bad ? UIColor.systemRed.withAlphaComponent(0.92) : UIColor.black.withAlphaComponent(0.8)
        view.bringSubviewToFront(hud)
        UIView.animate(withDuration: 0.2) { self.hud.alpha = 1 }
        UIView.animate(withDuration: 0.3, delay: bad ? 4 : 2.2) { self.hud.alpha = 0 }
    }
}

// WKUserContentController keeps a strong reference to its handlers.
@MainActor
private final class WeakHandler: NSObject, WKScriptMessageHandler {
    weak var target: WKScriptMessageHandler?
    init(_ t: WKScriptMessageHandler) { target = t }
    func userContentController(_ ucc: WKUserContentController, didReceive message: WKScriptMessage) {
        target?.userContentController(ucc, didReceive: message)
    }
}
