using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace DevCon.Tray
{
    /// <summary>Shell methods (§6) called by the page as devcon.call(method, params).</summary>
    sealed class Bridge
    {
        readonly TrayApp app;
        readonly PipeClient pipe;
        readonly ConcurrentDictionary<string, CancellationTokenSource> transfers = new ConcurrentDictionary<string, CancellationTokenSource>();
        public MainForm Form;
        /// <summary>Open screen pop-out windows by "deviceId|app".</summary>
        readonly Dictionary<string, MainForm> popouts = new Dictionary<string, MainForm>();

        public Bridge(TrayApp app, PipeClient pipe) { this.app = app; this.pipe = pipe; }

        public static string ToJson(object o)
        {
            if (o == null) return "null";
            if (o is JsonElement je) return je.ValueKind == JsonValueKind.Undefined ? "null" : je.GetRawText();
            return J.S(o);
        }

        public void Event(string name, object data) => app.OnUi(() => Form?.Event(name, ToJson(data)));

        /// <summary>A page message; <paramref name="from"/> is the window it came from (replies go back there).</summary>
        public async void OnMessage(string json, MainForm from = null)
        {
            var target = from ?? Form;
            JsonElement msg;
            try { msg = J.Parse(json); } catch { return; }
            if (msg.ValueKind == JsonValueKind.String) { try { msg = J.Parse(msg.GetString()); } catch { return; } }
            var id = msg.Str("id");
            var method = msg.Str("method");
            var p = msg.Prop("params");
            if (p.ValueKind == JsonValueKind.Undefined) p = msg.Prop("args");
            object result; bool ok = true;
            try { result = await Dispatch(method, p, target); }
            catch (ShellError e) { ok = false; result = e.ToReply(); }
            catch (OperationCanceledException) { ok = false; result = new { error = "Cancelled", code = "aborted" }; }
            catch (Exception e) { ok = false; result = new { error = e.Message, code = "error" }; Log.Write($"bridge {method}: {e}"); }
            if (id != null) target?.Reply(id, ok, ToJson(result));
        }

        async Task<object> Dispatch(string method, JsonElement p, MainForm from)
        {
            string S(string n) => p.Str(n);
            switch (method)
            {
                case "app.info":
                    return new { platform = Const.Platform, version = Const.Version, device = new { id = Client.Identity.DeviceId, name = Environment.MachineName, platform = Const.Platform }, keyKind = Client.Identity.KeyKind, lan = Tailnet.LanV4() };

                // ---------------- peers / sessions (client side)
                case "peers.list": return await Client.List();
                case "peers.discover": return await Client.Discover();
                case "peers.pair": return await Client.Pair(S("address"));
                case "peers.pairWait": return await Client.PairWait(S("address"));
                case "peers.pairCancel": return Client.PairCancel(S("address"));
                case "peers.unpair": Hello.Forget(S("id")); return await Client.Unpair(S("id"));
                case "session.open": return await OpenSession(S("id"), S("password"), p.Bool("remember"));
                case "session.stepup": return await StepUp(S("id"), S("password"));
                case "session.forgetPassword": Hello.Forget(S("id")); return new { ok = true, saved = false };
                case "bio.status": return new { biometry = await Hello.Available() ? "windows-hello" : "none" };
                case "session.close": return await Client.CloseSession(S("id"));

                // ---------------- this PC as a host (through the service)
                case "host.status": return await pipe.Call("status");
                case "host.setPassword": return await pipe.Call("setPassword", new { password = S("password"), current = S("current") });
                case "host.setSharing": return await pipe.Call("setSharing", new { on = p.Bool("on") });
                case "host.pairedDevices": return await pipe.Call("pairedDevices");
                case "host.unpair": return await pipe.Call("unpair", new { id = S("id") });
                case "host.disconnect": return await pipe.Call("disconnect", new { clientId = S("clientId") ?? S("id") });
                case "host.disconnectAll":
                {
                    // The service has a per-client "disconnect" op; end every client listed in its status.
                    var st = await pipe.Call("status");
                    var ids = new HashSet<string>();
                    var sessions = st.Prop("sessions");
                    if (sessions.ValueKind == JsonValueKind.Array)
                        foreach (var x in sessions.EnumerateArray()) { var cid = x.Str("clientId"); if (!string.IsNullOrEmpty(cid)) ids.Add(cid); }
                    foreach (var cid in ids) await pipe.Call("disconnect", new { clientId = cid });
                    return new { ok = true, disconnected = ids.Count };
                }
                case "host.audit": return await pipe.Call("audit", new { limit = p.Long("limit", 200) });
                case "host.capabilities": return await pipe.Call("capabilities");
                case "host.setCapability": return await pipe.Call("setCapability", new { name = S("name"), on = p.Bool("on") });

                // ---------------- settings of this app
                case "settings.get":
                {
                    string folder = null;
                    try { folder = (await pipe.Call("status")).Str("receiveFolder"); } catch { }
                    return new { startWithWindows = Installer.StartsWithWindows, receiveFolder = folder };
                }
                case "settings.set":
                    if (p.Prop("startWithWindows").ValueKind != JsonValueKind.Undefined) Installer.StartsWithWindows = p.Bool("startWithWindows");
                    if (S("receiveFolder") != null) await pipe.Call("setReceiveFolder", new { path = S("receiveFolder") });
                    return new { ok = true };
                case "settings.pickReceiveFolder":
                {
                    var f = app.PickReceiveFolder();
                    return new { receiveFolder = f };
                }

                // ---------------- files
                case "files.saveAs": return await SaveAs(p);
                case "files.cancel":
                    if (S("tid") != null && transfers.TryGetValue(S("tid"), out var c)) c.Cancel();
                    return new { ok = true };
                case "files.dragOut": return await DragOut(p);

                // ---------------- remote desktop
                case "rdp.launch":
                {
                    var id = S("id");
                    var peer = Client.Find(id) ?? throw new ShellError("not_paired", "Unknown device");
                    var r = await Client.Api(id, HttpMethod.Post, "/v1/rdp/open");
                    Process.Start(new ProcessStartInfo("mstsc.exe", "/v:" + peer.Address) { UseShellExecute = false });
                    return new { ok = true, port = r.Long("port", 3389), until = r.Long("until") };
                }

                // ---------------- screen pop-out windows (PROTOCOL.md §5/§6)
                case "screen.popout": return Popout(p);
                case "screen.aspect":
                {
                    double w = p.Long("w", 0), h = p.Long("h", 0);
                    if (from != null && w > 0 && h > 0) from.SetAspect(w / h);
                    return new { ok = true };
                }
                case "window.topmost":
                    if (from != null && from.IsPopout) from.TopMost = p.Bool("on");
                    return new { ok = true, on = from != null && from.TopMost };
                case "window.close":
                    if (from != null && from.IsPopout) from.BeginInvoke(new Action(from.Close));
                    return new { ok = true };

                case "clipboard.read":
                    return new { text = Clipboard.ContainsText() ? Clipboard.GetText() : "" };
                case "clipboard.write":
                    Clipboard.SetText(S("text") ?? "");
                    return new { ok = true };

                default: throw new ShellError("unsupported", "Unknown method " + method, 400);
            }
        }

        // ------------------------------------------------------------------ sessions with Windows Hello
        /// <summary>{id, password, remember}: an empty password uses the Windows Hello–saved one; remember saves it after a successful open.</summary>
        async Task<object> OpenSession(string id, string password, bool remember)
        {
            bool saved = string.IsNullOrEmpty(password);
            if (saved) password = await Hello.Unlock(id);
            object r;
            try { r = await Client.OpenSession(id, password); }
            catch (ShellError e) when (saved && e.Code == "bad_password") { Hello.Forget(id); throw; } // the host password changed
            if (remember && !saved)
            {
                try { await Hello.Save(id, password); }
                catch (Exception e) { Log.Write("hello save: " + e.Message); }
            }
            return r;
        }

        async Task<object> StepUp(string id, string password)
        {
            bool saved = string.IsNullOrEmpty(password);
            if (saved) password = await Hello.Unlock(id);
            try { return await Client.StepUp(id, password); }
            catch (ShellError e) when (saved && e.Code == "bad_password") { Hello.Forget(id); throw; }
        }

        // ------------------------------------------------------------------ pop-out
        /// <summary>{id, app?, label?, w?, h?}: a separate window showing only that phone's screen (or an app on its own virtual display).</summary>
        object Popout(JsonElement p)
        {
            var id = p.Str("id");
            var peer = Client.Find(id) ?? throw new ShellError("not_paired", "Unknown device");
            var appPkg = p.Str("app");
            if (string.IsNullOrWhiteSpace(appPkg)) appPkg = null;
            var key = id + "|" + (appPkg ?? "");
            if (popouts.TryGetValue(key, out var open) && !open.IsDisposed)
            {
                if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
                open.Activate();
                return new { ok = true, existing = true };
            }
            var label = p.Str("label");
            if (string.IsNullOrWhiteSpace(label)) label = appPkg ?? "Screen";
            double w = p.Long("w", 0), h = p.Long("h", 0);
            var hash = "#popout=screen&dev=" + Uri.EscapeDataString(id) + (appPkg != null ? "&app=" + Uri.EscapeDataString(appPkg) : "")
                + "&label=" + Uri.EscapeDataString(label);
            var f = new MainForm(this, app.Proxy, Form?.Icon, hash, peer.Name + " · " + label, w > 0 && h > 0 ? w / h : 0);
            popouts[key] = f;
            f.FormClosed += (_, __) => { if (popouts.TryGetValue(key, out var cur) && cur == f) popouts.Remove(key); };
            f.Show();
            return new { ok = true };
        }

        // ------------------------------------------------------------------ transfers
        async Task<object> SaveAs(JsonElement p)
        {
            var id = p.Str("id"); var path = p.Str("path");
            // {id, path} = filesystem path on the peer; otherwise {id, v1:"/v1/…"} or {id, url} (proxy URL or "/v1/…").
            string v1 = null;
            if (string.IsNullOrEmpty(path)) v1 = V1Of(id, p.Str("v1")) ?? V1Of(id, p.Str("url"));
            if (string.IsNullOrEmpty(path) && v1 == null) throw new ShellError("bad_request", "path, v1 or url is required", 400);
            var name = p.Str("name");
            if (string.IsNullOrEmpty(name))
                name = path != null ? Path.GetFileName(path.Replace('/', '\\')) : Uri.UnescapeDataString(v1.Split('?')[0].TrimEnd('/').Split('/').Last());
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            if (string.IsNullOrWhiteSpace(name)) name = "download";
            var tid = p.Str("tid") ?? Ids.Token(6);
            string dest;
            using (var dlg = new SaveFileDialog { FileName = name, InitialDirectory = Downloads(), OverwritePrompt = true, Title = "Save " + name })
            {
                if (dlg.ShowDialog(Form) != DialogResult.OK) throw new ShellError("aborted", "Cancelled");
                dest = dlg.FileName;
            }
            await Transfer(id, path, dest, tid, p.Long("size", -1), v1);
            return new { savedTo = dest, tid };
        }

        /// <summary>"/v1/…" from a v1 path or a full proxy URL (…/p/&lt;id&gt;/v1/…?k=…); the proxy secret is dropped.</summary>
        static string V1Of(string id, string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            if (!s.StartsWith("/v1/", StringComparison.Ordinal))
            {
                string pq;
                if (s.StartsWith("/", StringComparison.Ordinal)) pq = s;
                else if (Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")) pq = u.PathAndQuery;
                else return null;
                var i = pq.IndexOf("/v1/", StringComparison.Ordinal);
                if (i < 0) return null;
                var prefix = pq.Substring(0, i).TrimEnd('/');
                if (id != null && !prefix.EndsWith("/p/" + Uri.EscapeDataString(id), StringComparison.OrdinalIgnoreCase)
                    && !prefix.EndsWith("/p/" + id, StringComparison.OrdinalIgnoreCase)) return null;
                s = pq.Substring(i);
            }
            var q = s.IndexOf('?');
            if (q < 0) return s;
            var kept = s.Substring(q + 1).Split('&').Where(kv => kv.Length > 0 && !kv.StartsWith("k=", StringComparison.Ordinal)).ToArray();
            return s.Substring(0, q) + (kept.Length > 0 ? "?" + string.Join("&", kept) : "");
        }

        async Task Transfer(string id, string path, string dest, string tid, long size, string v1 = null)
        {
            var cts = new CancellationTokenSource();
            transfers[tid] = cts;
            try
            {
                Action<long, long> progress = (done, total) => Event("transfer", new { tid, done, total = total > 0 ? total : size, state = "running" });
                if (v1 != null) await Client.DownloadV1(id, v1, dest, progress, cts.Token);
                else await Client.Download(id, path, dest, progress, cts.Token);
                Event("transfer", new { tid, done = new FileInfo(dest).Length, total = new FileInfo(dest).Length, state = "done", path = dest });
            }
            catch (Exception e)
            {
                Event("transfer", new { tid, state = cts.IsCancellationRequested ? "cancelled" : "error", error = e.Message });
                if (cts.IsCancellationRequested) throw new ShellError("aborted", "Cancelled");
                throw;
            }
            finally { transfers.TryRemove(tid, out _); cts.Dispose(); }
        }

        static string Downloads() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        /// <summary>
        /// Native drag of a remote file into Explorer: the file is downloaded to %TEMP%\DevCon\drag first (progress via
        /// "transfer" events). If the left button is still held when it is ready the drag starts at once; otherwise the
        /// reply says {ready:true, dragAgain:true} and the next drag of the same file starts immediately from the cache.
        /// </summary>
        async Task<object> DragOut(JsonElement p)
        {
            var id = p.Str("id"); var path = p.Str("path");
            var name = p.Str("name") ?? Path.GetFileName((path ?? "").Replace('/', '\\'));
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            long size = p.Long("size", -1);
            var dir = Path.Combine(Path.GetTempPath(), "DevCon", "drag", Client.Sha(id + "|" + path));
            var file = Path.Combine(dir, name);
            bool cached = File.Exists(file) && (size < 0 || new FileInfo(file).Length == size);
            if (!cached)
            {
                CleanDragCache();
                await Transfer(id, path, file, p.Str("tid") ?? Ids.Token(6), size);
                if ((Control.MouseButtons & MouseButtons.Left) == 0) return new { ready = true, dragAgain = true, path = file };
            }
            var effect = DragDropEffects.None;
            var tcs = new TaskCompletionSource<bool>();
            Form.BeginInvoke(new Action(() =>
            {
                try
                {
                    var data = new DataObject();
                    data.SetData(DataFormats.FileDrop, new[] { file });
                    effect = Form.DoDragDrop(data, DragDropEffects.Copy);
                }
                catch (Exception e) { Log.Write("drag: " + e.Message); }
                tcs.TrySetResult(true);
            }));
            await tcs.Task;
            return new { ok = true, dropped = effect != DragDropEffects.None, path = file };
        }

        static void CleanDragCache()
        {
            try
            {
                var root = Path.Combine(Path.GetTempPath(), "DevCon", "drag");
                if (!Directory.Exists(root)) return;
                foreach (var d in Directory.GetDirectories(root))
                    if (Directory.GetLastWriteTimeUtc(d) < DateTime.UtcNow.AddDays(-1)) try { Directory.Delete(d, true); } catch { }
            }
            catch { }
        }
    }
}
