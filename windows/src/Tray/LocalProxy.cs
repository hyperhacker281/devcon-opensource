using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DevCon.Tray
{
    /// <summary>
    /// §6 local proxy: http://127.0.0.1:&lt;port&gt;/p/&lt;deviceId&gt;/&lt;v1 path&gt; → https://peer:47100/&lt;v1 path&gt; over pinned mutual TLS,
    /// adding the session token. Needs the per-launch secret (X-DevCon-Local header or ?k=). WebSockets are bridged too.
    /// </summary>
    sealed class LocalProxy
    {
        public string Secret { get; } = Ids.Token(24);
        public int Port { get; private set; }
        public string Base => "http://127.0.0.1:" + Port;
        WebApplication app;

        static readonly HashSet<string> requestHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Range", "If-Range", "If-None-Match", "If-Modified-Since", "Accept", "X-Offset", "Content-Type" };
        static readonly HashSet<string> skipResponse = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "Transfer-Encoding", "Connection", "Keep-Alive", "Server", "Upgrade", "Strict-Transport-Security" };

        public async Task StartAsync()
        {
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Paths.ClientDir, Args = Array.Empty<string>() });
            b.Logging.ClearProviders();
            b.WebHost.UseSockets(o => o.NoDelay = true);   // no Nagle on the page side of the screen stream
            b.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = null;
                k.Limits.MinRequestBodyDataRate = null;
                k.Listen(IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http1);
            });
            app = b.Build();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            app.Run(Handle);
            await app.StartAsync();
            var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First();
            Port = new Uri(addr).Port;
            Log.Write("local proxy on " + Base);
        }

        public async Task StopAsync() { if (app != null) { try { await app.StopAsync(); } catch { } } }

        static void Cors(HttpContext ctx)
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            if (origin != Const.UiOrigin) return;
            var h = ctx.Response.Headers;
            h["Access-Control-Allow-Origin"] = origin;
            h["Vary"] = "Origin";
            h["Access-Control-Allow-Methods"] = "GET, PUT, POST, DELETE, OPTIONS";
            h["Access-Control-Allow-Headers"] = "X-DevCon-Local, Content-Type, Range, X-Offset, If-Range, If-None-Match";
            h["Access-Control-Expose-Headers"] = "Content-Range, Content-Length, Content-Disposition, Accept-Ranges, Content-Type, ETag, Last-Modified";
            h["Access-Control-Allow-Private-Network"] = "true";
            h["Access-Control-Max-Age"] = "600";
        }

        static async Task Fail(HttpContext ctx, int status, string code, string msg)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(J.S(new { error = msg, code }));
        }

        async Task Handle(HttpContext ctx)
        {
            Cors(ctx);
            if (ctx.Request.Method == "OPTIONS") { ctx.Response.StatusCode = 204; return; }

            var given = ctx.Request.Headers["X-DevCon-Local"].ToString();
            if (string.IsNullOrEmpty(given)) given = ctx.Request.Query["k"].ToString();
            if (!Ids.SecretEquals(given, Secret)) { await Fail(ctx, 403, "forbidden", "Missing local secret"); return; }

            // /p/<deviceId>/v1/...
            var path = ctx.Request.Path.Value ?? "";
            if (!path.StartsWith("/p/")) { await Fail(ctx, 404, "not_found", "Unknown path"); return; }
            var rest = path.Substring(3);
            int slash = rest.IndexOf('/');
            if (slash <= 0) { await Fail(ctx, 404, "not_found", "Unknown path"); return; }
            var id = Uri.UnescapeDataString(rest.Substring(0, slash));
            var v1 = rest.Substring(slash);
            if (!v1.StartsWith("/v1/")) { await Fail(ctx, 404, "not_found", "Unknown path"); return; }
            var peer = Client.Find(id);
            if (peer == null) { await Fail(ctx, 404, "not_paired", "Unknown device"); return; }
            var session = Client.SessionOf(id);
            bool open = v1 == "/v1/hello" || v1 == "/v1/pair";
            if (session == null && !open) { await Fail(ctx, 401, "no_session", "Open a session first"); return; }

            // query without our k=
            var q = string.Join("&", ctx.Request.Query.Where(kv => kv.Key != "k")
                .SelectMany(kv => kv.Value.Select(v => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(v ?? ""))));
            var target = Client.BaseUrl(peer) + v1 + (q.Length > 0 ? "?" + q : "");

            if (ctx.WebSockets.IsWebSocketRequest) { await BridgeWs(ctx, peer, session, target); return; }

            using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
            if (session != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
            bool hasBody = ctx.Request.ContentLength > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding");
            if (hasBody && ctx.Request.Method != "GET" && ctx.Request.Method != "HEAD")
            {
                req.Content = new StreamContent(ctx.Request.Body, 1 << 16);
                if (ctx.Request.ContentLength.HasValue) req.Content.Headers.ContentLength = ctx.Request.ContentLength;
            }
            foreach (var h in ctx.Request.Headers)
            {
                if (!requestHeaders.Contains(h.Key)) continue;
                if (!req.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray()) && req.Content != null)
                    req.Content.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());
            }

            HttpResponseMessage res;
            try { res = await Client.Http(peer).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { var err = Client.Unreachable(peer, e); await Fail(ctx, 502, err.Code, err.Message); return; }
            using (res)
            {
                if ((int)res.StatusCode == 401) Client.DropSession(id);
                ctx.Response.StatusCode = (int)res.StatusCode;
                foreach (var h in res.Headers.Concat(res.Content.Headers))
                    if (!skipResponse.Contains(h.Key)) ctx.Response.Headers[h.Key] = h.Value.ToArray();
                try
                {
                    await using var body = await res.Content.ReadAsStreamAsync(ctx.RequestAborted);
                    await body.CopyToAsync(ctx.Response.Body, 1 << 16, ctx.RequestAborted);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }
        }

        static async Task BridgeWs(HttpContext ctx, Peer peer, PeerSession session, string target)
        {
            using var up = new ClientWebSocket();
            // Own handler (instead of ClientWebSocket's TLS options) so the TCP socket explicitly has NoDelay:
            // screen frames must not wait for Nagle/delayed-ACK.
            var cert = Client.Identity.Cert;
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ClientCertificates = new X509CertificateCollection { cert },
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = Client.Pin(peer.Fingerprint),
                },
                ConnectCallback = async (cc, ct) =>
                {
                    var sock = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try { await sock.ConnectAsync(cc.DnsEndPoint, ct); return new NetworkStream(sock, ownsSocket: true); }
                    catch { sock.Dispose(); throw; }
                },
            };
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            if (session != null) up.Options.SetRequestHeader("Authorization", "Bearer " + session.Token);
            up.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            up.Options.CollectHttpResponseDetails = true;
            // Accept the page's socket first: a browser can't read an HTTP error answer to a WebSocket upgrade,
            // so a failure is told as a JSON text message + close reason (shown in the screen view).
            using var down = await ctx.WebSockets.AcceptWebSocketAsync();
            try { await up.ConnectAsync(new Uri("wss" + target.Substring(5)), invoker, ctx.RequestAborted); }   // https:// → wss://
            catch (Exception e)
            {
                var status = (int)up.HttpStatusCode;
                var (code, msg) = status switch
                {
                    401 => ("no_session", "The session with " + peer.Name + " expired. Open the device again."),
                    403 => ("stepup_required", peer.Name + " needs your password again (or it no longer knows this PC: remove it and pair again)."),
                    503 or 501 or 404 when target.Contains("/v1/screen") && peer.Platform == "windows" => ("unsupported", "Screen control isn't available on " + peer.Name + " yet. Update DevCon there (or use Remote Desktop)."),
                    503 or 501 or 404 when target.Contains("/v1/screen") => ("unsupported", "Screen control isn't ready on " + peer.Name + ". On the phone: DevCon → Setup → Screen control (Developer options → Wireless debugging → Pair device with pairing code), and keep the phone on Wi-Fi."),
                    409 => ("busy", peer.Name + " is busy (another screen viewer?)."),
                    0 => ToPair(Client.Unreachable(peer, e, "Connection to")),
                    _ => ("error", peer.Name + " refused the connection (HTTP " + status + ")."),
                };
                Log.Write($"ws {target}: {status} {e.Message}");
                try
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(J.S(new { error = msg, code }));
                    await down.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
                    var reason = msg.Length > 120 ? msg.Substring(0, 117) + "..." : msg;   // close reasons are limited to 123 bytes
                    while (System.Text.Encoding.UTF8.GetByteCount(reason) > 123) reason = reason.Substring(0, reason.Length - 4) + "...";
                    await down.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None);
                }
                catch { }
                return;
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            var a = Pump(down, up, cts.Token);
            var b = Pump(up, down, cts.Token);
            await Task.WhenAny(a, b);
            cts.Cancel();
            try { await Task.WhenAll(a, b); } catch { }
        }

        static (string, string) ToPair(ShellError e) => (e.Code, e.Message);

        static async Task Pump(WebSocket from, WebSocket to, CancellationToken ct)
        {
            var buf = new byte[256 * 1024];   // a whole video frame usually fits: forwarded as soon as it arrives
            try
            {
                while (!ct.IsCancellationRequested && from.State == WebSocketState.Open)
                {
                    var r = await from.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        if (to.State == WebSocketState.Open || to.State == WebSocketState.CloseReceived)
                            await to.CloseOutputAsync(r.CloseStatus ?? WebSocketCloseStatus.NormalClosure, r.CloseStatusDescription, CancellationToken.None);
                        return;
                    }
                    await to.SendAsync(new ArraySegment<byte>(buf, 0, r.Count), r.MessageType, r.EndOfMessage, ct);
                }
            }
            catch { try { to.Abort(); } catch { } }
        }
    }
}
