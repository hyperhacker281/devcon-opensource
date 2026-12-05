import SwiftUI

@main
struct DevConApp: App {
    @Environment(\.scenePhase) private var phase
    private let web = WebViewController.shared
    @StateObject private var chrome = Chrome.shared

    init() {
        // Create the device identity early (first run) so pairing never waits on key generation.
        DispatchQueue.global(qos: .utility).async { _ = Identity.shared.current() }
    }

    var body: some Scene {
        WindowGroup {
            WebContainer(controller: web)
                .ignoresSafeArea(chrome.immersive ? .all : .container, edges: chrome.immersive ? .all : .bottom)
                .statusBarHidden(chrome.immersive)
                .persistentSystemOverlays(chrome.immersive ? .hidden : .automatic)
                .background(chrome.immersive ? Color.black : Color(uiColor: .systemBackground))
        }
        .onChange(of: phase) { _, now in
            switch now {
            case .active: web.becameActive()
            case .background: web.wentToBackground()
            default: break
            }
        }
    }
}

struct WebContainer: UIViewControllerRepresentable {
    let controller: WebViewController
    func makeUIViewController(context: Context) -> WebViewController { controller }
    func updateUIViewController(_ vc: WebViewController, context: Context) {}
}

/// Full-screen screen view: the page asks for it with app.immersive {on}.
/// The web view then covers the whole display (no safe-area gap at the top), with status bar and home indicator hidden.
final class Chrome: ObservableObject {
    static let shared = Chrome()
    @Published var immersive = false
}
