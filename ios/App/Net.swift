import Foundation
import Network

/// Is Tailscale up? True when any interface carries a tailnet address (100.64.0.0/10 or fd7a:115c:a1e0::/48).
enum Net {
    /// This iPad's private IPv4 LAN addresses as "a.b.c.d/prefix" (Wi-Fi en*, not the VPN tunnel).
    static func lanV4() -> [String] {
        var out: [String] = []
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return out }
        defer { freeifaddrs(ifaddr) }
        var p: UnsafeMutablePointer<ifaddrs>? = first
        while let cur = p {
            defer { p = cur.pointee.ifa_next }
            guard let sa = cur.pointee.ifa_addr, sa.pointee.sa_family == UInt8(AF_INET),
                  let mask = cur.pointee.ifa_netmask else { continue }
            let name = String(cString: cur.pointee.ifa_name)
            guard name.hasPrefix("en") else { continue }
            let addr = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let m = mask.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let b = withUnsafeBytes(of: addr) { Array($0) }
            let priv = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
            guard priv else { continue }
            let prefix = UInt32(bigEndian: m).nonzeroBitCount
            out.append("\(b[0]).\(b[1]).\(b[2]).\(b[3])/\(prefix)")
        }
        return out
    }

    static func tailscaleUp() -> Bool {
        var ifaddr: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifaddr) == 0, let first = ifaddr else { return false }
        defer { freeifaddrs(ifaddr) }
        for ptr in sequence(first: first, next: { $0.pointee.ifa_next }) {
            let flags = Int32(ptr.pointee.ifa_flags)
            guard flags & IFF_UP != 0, let sa = ptr.pointee.ifa_addr else { continue }
            switch Int32(sa.pointee.sa_family) {
            case AF_INET:
                let addr = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
                if UInt32(bigEndian: addr) & 0xFFC0_0000 == 0x6440_0000 { return true }
            case AF_INET6:
                let b = sa.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { p -> [UInt8] in
                    var a = p.pointee.sin6_addr
                    return withUnsafeBytes(of: &a) { Array($0.prefix(6)) }
                }
                if b == [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0] { return true }
            default:
                continue
            }
        }
        return false
    }

    /// Calls `onChange` on the main queue whenever the network path changes.
    final class Watcher: @unchecked Sendable {
        private let monitor = NWPathMonitor()
        init(onChange: @escaping @Sendable () -> Void) {
            monitor.pathUpdateHandler = { _ in DispatchQueue.main.async { onChange() } }
            monitor.start(queue: DispatchQueue(label: "devcon.path"))
        }
        deinit { monitor.cancel() }
    }
}
