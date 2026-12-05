# DevCon

**A private device dashboard for Android, Windows and iPad.**

Pair your own devices over Tailscale, browse authorized files, and use platform-specific controls from a common interface. Android and Windows can host sessions. iPad acts as a client.

[Try the animated pairing demo](https://project-workflow-demos.vercel.app/#devcon)

[![A paired phone and laptop after a simulated file transfer](docs/demo-preview.png)](https://project-workflow-demos.vercel.app/#devcon)

## Try the interface with sample devices

```sh
python3 -m http.server 8000 --bind 127.0.0.1 --directory ui
```

Open [the demo interface](http://127.0.0.1:8000). The browser uses its built-in sample devices and mock responses. For the hosted walkthrough, the Vercel site runs a separate simulation.

## Build a client

| Platform | Setup |
| --- | --- |
| Android | Install JDK 17, Gradle 8.14.3 and Android SDK 36. Run `gradle assembleDebug` in `android/`. The build fetches its pinned scrcpy component. |
| Windows | Install .NET 10 SDK and WebView2 Runtime. Run `dotnet publish windows/DevCon.csproj -c Release -r win-x64`. Run the resulting app and grant firewall permission for private device hosting when prompted. |
| iPadOS | Install Xcode and XcodeGen on macOS, run `xcodegen` from `ios/`, and choose your Apple signing team. Then build and run on your iPad. |

## Pair and use your devices

1. Install Tailscale on each device and sign into a tailnet you control.
2. On the Android or Windows host, enable sharing in DevCon and choose a unique connection password. The host listens on its Tailscale address, on TCP port `47100`.
3. On the client, add the host using its Tailscale name or address. Compare the pairing code on both screens before accepting.
4. Sign in, then try sending a small file. Enable capabilities individually. Actions such as deleting files or changing power state can require renewed confirmation.

The host uses device identity and a pinned TLS certificate. Keep your tailnet access rules limited to the devices you intend to pair. See the [protocol](docs/PROTOCOL.md) and [iPad bridge](ios/BRIDGE.md) for the trust model and integration details.

## License

A project-wide license has yet to be selected. Third-party components, including scrcpy and platform libraries, retain their own licenses.
