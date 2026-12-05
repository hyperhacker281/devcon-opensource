using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace DevCon.Host
{
    sealed class ApiError : Exception
    {
        public int Status { get; }
        public string Code { get; }
        public object Extra { get; }
        public ApiError(int status, string code, string message, object extra = null) : base(message) { Status = status; Code = code; Extra = extra; }
    }

    /// <summary>The mutual-TLS HTTPS + WebSocket listener on the Tailscale addresses, port 47100 (§2, §3).</summary>
    sealed class HostServer
    {
        readonly HostCore core;
        WebApplication app;
        public List<IPAddress> Bound { get; private set; } = new List<IPAddress>();

        public HostServer(HostCore core) { this.core = core; }

        public async Task StartAsync(List<IPAddress> addrs)
        {
            var cert = core.Identity.Cert;
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Paths.HostDir, Args = Array.Empty<string>() });
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = null;
                k.Limits.MinRequestBodyDataRate = null;
                foreach (var ip in addrs)
                    k.Listen(ip, Const.Port, lo =>
                    {
                        lo.Protocols = HttpProtocols.Http1;
                        lo.UseHttps(new HttpsConnectionAdapterOptions
                        {
                            ServerCertificate = cert,
                            ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                            ClientCertificateValidation = (c, chain, errors) => c != null,   // authorised later by fingerprint
                            SslProtocols = SslProtocols.Tls13,
                            CheckCertificateRevocation = false,
                            HandshakeTimeout = TimeSpan.FromSeconds(15),
                        });
                    });
            });
            var a = b.Build();
            a.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            a.Run(Handle);
            await a.StartAsync();
            app = a;
            Bound = addrs;
            Log.Write("listening on " + string.Join(", ", addrs.Select(x => x + ":" + Const.Port)));
        }

        public async Task StopAsync()
        {
            var a = app; app = null; Bound = new List<IPAddress>();
            if (a == null) return;
            try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await a.StopAsync(cts.Token); } catch { }
            try { await a.DisposeAsync(); } catch { }
            Log.Write("listener closed");
        }

        // ================================================================== request pipeline
        async Task Handle(HttpContext ctx)
        {
            var ip = Tailnet.Normalize(ctx.Connection.RemoteIpAddress);
            var entry = new AuditEntry
            {
                Time = Const.Now, Address = ip?.ToString(), Action = ctx.Request.Method,
                Target = ctx.Request.Path.Value + (ctx.Request.Query.ContainsKey("path") ? " " + ctx.Request.Query["path"] : ""),
            };
            try
            {
                if (!Tailnet.Contains(ip)) throw new ApiError(403, "forbidden", "Tailnet only");
                var cert = ctx.Connection.ClientCertificate ?? await ctx.Connection.GetClientCertificateAsync();
                if (cert == null) throw new ApiError(403, "forbidden", "Client certificate required");
                var fp = Ids.Fingerprint(cert.RawData);
                var dev = core.Store.FindByFp(fp);
                entry.Client = dev?.Name ?? "(unpaired " + fp.Substring(0, 8) + ")";
                entry.ClientId = dev?.Id;
                await Route(ctx, cert, fp, dev, ip.ToString(), entry);
                if (entry.Result == null) entry.Result = ctx.Response.StatusCode < 400 ? "ok" : ctx.Response.StatusCode.ToString();
            }
            catch (ApiError e)
            {
                entry.Result = e.Code;
                if (!ctx.Response.HasStarted) await Error(ctx, e.Status, e.Code, e.Message, e.Extra);
            }
            catch (OperationCanceledException) { entry.Result = "aborted"; }
            catch (Exception e) when (e is UnauthorizedAccessException || e is IOException)
            {
                entry.Result = "error";
                if (!ctx.Response.HasStarted)
                    await Error(ctx, e is UnauthorizedAccessException ? 403 : 409, e is UnauthorizedAccessException ? "forbidden" : "busy", e.Message);
            }
            catch (Exception e)
            {
                entry.Result = "error";
                Log.Write($"{ctx.Request.Method} {ctx.Request.Path}: {e}");
                if (!ctx.Response.HasStarted) await Error(ctx, 500, "busy", e.Message);
            }
            finally
            {
                // hello probes from discovery would flood the log; everything else is audited
                if (!(ctx.Request.Path.Value == "/v1/hello" && entry.Result == "ok")) core.Audit.Write(entry);
            }
        }

        static Task Error(HttpContext ctx, int status, string code, string message, object extra = null)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var d = new Dictionary<string, object> { ["error"] = message, ["code"] = code };
            if (extra != null) foreach (var p in JsonSerializer.SerializeToElement(extra, J.Opt).EnumerateObject()) d[p.Name] = p.Value;
            return ctx.Response.WriteAsync(J.S(d));
        }

        static Task Json(HttpContext ctx, object o, int status = 200)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-store";
            return ctx.Response.WriteAsync(J.S(o));
        }

        static async Task<JsonElement> Body(HttpContext ctx)
        {
            if (ctx.Request.ContentLength > 256 * 1024) throw new ApiError(413, "forbidden", "Body too large");
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            if (ms.Length > 256 * 1024) throw new ApiError(413, "forbidden", "Body too large");
            try { return ms.Length == 0 ? default : J.Parse(Encoding.UTF8.GetString(ms.ToArray())); }
            catch { throw new ApiError(400, "forbidden", "Invalid JSON"); }
        }

        static string Q(HttpContext ctx, string name) => ctx.Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;

        object HelloInfo(bool paired) => new
        {
            id = core.Identity.DeviceId,
            name = Environment.MachineName,
            platform = Const.Platform,
            version = Const.Version,
            capabilities = core.Store.EnabledCaps(),
            paired,
        };

        // ================================================================== routes
        async Task Route(HttpContext ctx, X509Certificate2 cert, string fp, PairedDevice dev, string ip, AuditEntry entry)
        {
            var path = ctx.Request.Path.Value ?? "/";
            var m = ctx.Request.Method;

            // ---------------- unauthenticated (TLS still mutual)
            if (path == "/v1/hello" && m == "GET") { await Json(ctx, HelloInfo(dev != null)); return; }

            if (path == "/v1/pair")
            {
                if (dev != null && m == "POST") { await Json(ctx, new { state = "accepted", id = core.Identity.DeviceId }); return; }
                if (m == "POST")
                {
                    var body = await Body(ctx);
                    PairRequest r;
                    try
                    {
                        r = core.Pairing.Start(fp, Ids.DeviceId(cert), body.Str("name"), body.Str("platform"), ip, core.Identity.Fingerprint);
                    }
                    catch (Pairing.Refused e) { throw new ApiError(429, "busy", e.Message); }
                    entry.Target = "/v1/pair " + r.Name;
                    await Json(ctx, PairState(r), 202);
                    return;
                }
                if (m == "GET")
                {
                    if (dev != null) { await Json(ctx, new { state = "accepted" }); return; }
                    var r = core.Pairing.Get(fp);
                    if (r == null) { await Json(ctx, new { state = "expired" }); return; }
                    if (r.State == "pending")
                    {
                        var wait = Math.Max(0, Math.Min(25000, r.Expires - Const.Now + 200));
                        await Task.WhenAny(r.Done.Task, Task.Delay((int)wait, ctx.RequestAborted));
                        r = core.Pairing.Get(fp) ?? r;
                    }
                    await Json(ctx, PairState(r));
                    return;
                }
                throw new ApiError(405, "unsupported", "Method not allowed");
            }

            // ---------------- paired only from here on
            if (dev == null) throw new ApiError(403, "not_paired", "This device is not paired with " + Environment.MachineName);

            if (path == "/v1/session" && m == "POST")
            {
                var body = await Body(ctx);
                var s = core.Login(fp, dev, ip, body.Str("password"), false, null);
                await Json(ctx, new
                {
                    token = s.Token,
                    expiresIn = Sessions.IdleMs / 1000,
                    expiresAt = s.Created + Sessions.AbsoluteMs,
                    host = HelloInfo(true),
                });
                return;
            }

            var auth = ctx.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth.Substring(7).Trim() : null;
            var session = core.Sessions.Validate(token, fp);
            if (session == null) throw new ApiError(401, "no_session", "No session; open one with the connection password");

            bool StepUp() => session.StepUpUntil > Const.Now;
            void NeedStepUp() { if (!StepUp()) throw new ApiError(403, "stepup_required", "Confirm the connection password for this action"); }
            void NeedCap(string c) { if (!core.Store.Cap(c)) throw new ApiError(403, "forbidden", $"\"{c}\" is switched off on {Environment.MachineName}"); }

            switch (path)
            {
                case "/v1/session/stepup" when m == "POST":
                {
                    var body = await Body(ctx);
                    core.Login(fp, dev, ip, body.Str("password"), true, session);
                    await Json(ctx, new { stepUpUntil = session.StepUpUntil });
                    return;
                }
                case "/v1/session" when m == "DELETE":
                    core.Sessions.End(session, "logout");
                    ctx.Response.StatusCode = 204;
                    return;
                case "/v1/info" when m == "GET":
                    NeedCap("info");
                    {
                        // + how Tailscale reaches the caller, so clients without the tailscale CLI (phone, iPad) know
                        var node = System.Text.Json.JsonSerializer.SerializeToNode(SysInfo.Get(), J.Opt);
                        node["linkToYou"] = TailscalePath.Link(ip);
                        var displays = core.Screen.Displays();      // monitors for the screen view's display picker (when known)
                        if (displays != null) node["displays"] = System.Text.Json.Nodes.JsonNode.Parse(displays.Value.GetRawText());
                        await Json(ctx, node);
                    }
                    return;
                case "/v1/audit" when m == "GET":
                    int.TryParse(Q(ctx, "limit"), out var lim);
                    await Json(ctx, core.Audit.Read(lim > 0 ? lim : 200));
                    return;
                case "/v1/ws":
                    if (!ctx.WebSockets.IsWebSocketRequest) throw new ApiError(400, "unsupported", "WebSocket upgrade expected");
                    entry.Result = "ok";
                    core.Audit.Write(new AuditEntry { Time = Const.Now, Client = dev.Name, ClientId = dev.Id, Address = ip, Action = "WS", Target = "/v1/ws", Result = "open" });
                    using (var ws = await ctx.WebSockets.AcceptWebSocketAsync())
                        await core.Live.Serve(ws, session, ctx.RequestAborted);
                    return;
                case "/v1/power" when m == "POST":
                {
                    NeedCap("power"); NeedStepUp();
                    var body = await Body(ctx);
                    var action = body.Str("action");
                    if (!new[] { "lock", "sleep", "restart", "shutdown" }.Contains(action)) throw new ApiError(400, "unsupported", "Unknown power action");
                    entry.Target = "/v1/power " + action;
                    await Json(ctx, new { ok = true, action });
                    _ = Task.Delay(1500).ContinueWith(_ => { try { Power.Do(action, core.LockViaTray); } catch (Exception e) { Log.Write("power: " + e); } });
                    return;
                }
                case "/v1/rdp/open" when m == "POST":
                {
                    NeedCap("rdp"); NeedStepUp();
                    var until = core.Rdp.Open(ip);
                    entry.Target = "/v1/rdp/open " + ip;
                    await Json(ctx, new { port = 3389, until, username = RdpUser() });
                    return;
                }
            }

            if (path.StartsWith("/v1/fs/")) { NeedCap("files"); await Files(ctx, path, m, fp, entry, StepUp); return; }
            if (path == "/v1/screen")
            {
                if (!ctx.WebSockets.IsWebSocketRequest) throw new ApiError(400, "unsupported", "WebSocket upgrade expected");
                // capability and step-up are checked like everywhere else, but answered on the socket (as {error, code}
                // text + close) so every client shell shows the exact reason instead of a failed upgrade
                string refuse = null, code = null;
                if (!core.Store.Cap("screen")) { refuse = $"\"screen\" is switched off on {Environment.MachineName}"; code = "forbidden"; }
                else if (!StepUp()) { refuse = "Confirm the connection password for this action"; code = "stepup_required"; }
                var opts = ScreenOpts.From(ctx.Request.Query);
                entry.Target = $"/v1/screen {opts.MaxSize}px {opts.Fps}fps" + (opts.Display >= 0 ? " display " + opts.Display : "");
                entry.Result = refuse == null ? "ok" : code;
                using (var ws = await ctx.WebSockets.AcceptWebSocketAsync())
                {
                    if (refuse != null) { await ScreenHub.Refuse(ws, refuse, code); return; }
                    core.Audit.Write(new AuditEntry { Time = Const.Now, Client = dev.Name, ClientId = dev.Id, Address = ip, Action = "WS", Target = "/v1/screen", Result = "open" });
                    await core.Screen.Serve(ws, session, dev, opts, ctx.RequestAborted);
                }
                return;
            }
            throw new ApiError(404, "unsupported", "Not available on " + Environment.MachineName);
        }

        /// <summary>The owner's Windows account (for the Remote Desktop sign-in box): DOMAIN\user or the console user.</summary>
        static string RdpUser()
        {
            try
            {
                var sid = File.ReadAllText(PipeServer.OwnerSidFile).Trim();
                return new System.Security.Principal.SecurityIdentifier(sid).Translate(typeof(System.Security.Principal.NTAccount)).Value;
            }
            catch { return Native.ConsoleUser(); }
        }

        object PairState(PairRequest r) => new
        {
            state = r.State,
            code = r.Code,
            expiresAt = r.Expires,
            hostUserPresent = core.TrayConnected,
            note = r.State == "pending" && !core.TrayConnected
                ? "Nobody is signed in on " + Environment.MachineName + " right now. The request waits there and expires after 120 s."
                : null,
        };

        async Task Files(HttpContext ctx, string path, string m, string fp, AuditEntry entry, Func<bool> stepUp)
        {
            var fs = core.Files;
            void NeedStepUp() { if (!stepUp()) throw new ApiError(403, "stepup_required", "Confirm the connection password for this action"); }

            if (path == "/v1/fs/roots" && m == "GET") { await Json(ctx, fs.Roots()); return; }
            if (path == "/v1/fs/list" && m == "GET") { await Json(ctx, fs.List(Q(ctx, "path"))); return; }
            if (path == "/v1/fs/file" && m == "GET")
            {
                var fi = fs.ExistingFile(Q(ctx, "path"));
                var stream = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, true);
                var result = Results.Stream(stream, Mime.Of(fi.Name), fi.Name, new DateTimeOffset(fi.LastWriteTimeUtc), null, enableRangeProcessing: true);
                await result.ExecuteAsync(ctx);
                return;
            }
            if (path == "/v1/fs/thumb" && m == "GET")
            {
                var fi = fs.ExistingFile(Q(ctx, "path"));
                int.TryParse(Q(ctx, "size"), out var size);
                var jpg = await Thumbs.Get(fi.FullName, size > 0 ? size : 256);
                if (jpg == null) throw new ApiError(404, "not_found", "No thumbnail");
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.Headers.CacheControl = "private, max-age=3600";
                ctx.Response.ContentLength = jpg.Length;
                await ctx.Response.Body.WriteAsync(jpg, ctx.RequestAborted);
                return;
            }
            if (path == "/v1/fs/file" && m == "PUT")
            {
                bool overwrite = Q(ctx, "overwrite") == "1" || Q(ctx, "overwrite") == "true";
                if (overwrite) NeedStepUp();
                await Json(ctx, await fs.Put(Q(ctx, "path"), overwrite, ctx.Request.Body, ctx.RequestAborted), 201);
                return;
            }
            if (path == "/v1/fs/file" && m == "DELETE") { NeedStepUp(); await Json(ctx, fs.Delete(Q(ctx, "path"))); return; }
            if (path == "/v1/fs/mkdir" && m == "POST") { var b = await Body(ctx); entry.Target += " " + b.Str("path"); await Json(ctx, fs.Mkdir(b.Str("path"))); return; }
            if (path == "/v1/fs/rename" && m == "POST")
            {
                var b = await Body(ctx);
                entry.Target += $" {b.Str("from")} -> {b.Str("to")}";
                NeedStepUp();     // rename/move can hide or relocate any file: always step-up (both ends are checked by Resolve too)
                await Json(ctx, fs.Rename(b.Str("from"), b.Str("to")));
                return;
            }
            if (path == "/v1/fs/upload" && m == "POST")
            {
                var b = await Body(ctx);
                bool overwrite = b.Bool("overwrite");
                if (overwrite) NeedStepUp();
                entry.Target += " " + b.Str("path");
                await Json(ctx, fs.UploadStart(b.Str("path"), b.Long("size"), overwrite, fp));
                return;
            }
            if (path.StartsWith("/v1/fs/upload/"))
            {
                var rest = path.Substring("/v1/fs/upload/".Length);
                if (m == "PUT" && !rest.Contains('/'))
                {
                    long.TryParse(ctx.Request.Headers["X-Offset"].ToString(), out var off);
                    await Json(ctx, await fs.UploadChunk(rest, off, ctx.Request.Body, fp, ctx.RequestAborted));
                    return;
                }
                if (m == "POST" && rest.EndsWith("/done"))
                {
                    var uid = rest.Substring(0, rest.Length - 5);
                    if (fs.UploadOverwrites(uid)) NeedStepUp();
                    await Json(ctx, fs.UploadDone(uid, fp));
                    return;
                }
            }
            throw new ApiError(404, "unsupported", "Unknown files call");
        }
    }
}
