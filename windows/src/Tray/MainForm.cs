using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DevCon.Tray
{
    /// <summary>Extracts the embedded ui/ (see DevCon.csproj) to %LOCALAPPDATA%\DevCon\ui once per version.</summary>
    static class UiFiles
    {
        public static string Folder()
        {
            // developer override: a ui folder next to the exe
            var beside = Path.Combine(AppContext.BaseDirectory, "ui");
            if (File.Exists(Path.Combine(beside, "index.html"))) return beside;

            var dir = Path.Combine(Paths.ClientDir, "ui");
            var marker = Path.Combine(dir, ".version");
            var asm = typeof(UiFiles).Assembly;
            var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("ui/") || n.StartsWith("ui\\")).ToList();
            var stamp = Const.Version + ":" + names.Count + ":" + File.GetLastWriteTimeUtc(Environment.ProcessPath ?? "").Ticks;
            try { if (File.Exists(marker) && File.ReadAllText(marker) == stamp) return dir; } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            Directory.CreateDirectory(dir);
            foreach (var n in names)
            {
                var rel = n.Substring(3).Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(dir, rel));
                if (!dest.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                using var s = asm.GetManifestResourceStream(n);
                using var f = File.Create(dest);
                s.CopyTo(f);
            }
            File.WriteAllText(marker, stamp);
            return dir;
        }
    }

    /// <summary>The DevCon window: the shared UI in WebView2, talking to the shell via chrome.webview.postMessage.</summary>
    sealed class MainForm : Form
    {
        readonly WebView2 web = new WebView2 { Dock = DockStyle.Fill };
        readonly Bridge bridge;
        readonly LocalProxy proxy;
        bool ready;
        public bool Quitting;
        /// <summary>Pop-out window (screen only): the page hash after index.html, e.g. "#popout=screen&amp;dev=…"; null = main window.</summary>
        readonly string popoutHash;
        /// <summary>Pop-out: width / height of the phone picture; resizing keeps it (0 = free).</summary>
        double aspect;
        public bool IsPopout => popoutHash != null;

        /// <summary>One WebView2 environment (same user-data folder) for the main window and every pop-out.</summary>
        static Task<CoreWebView2Environment> envTask;
        static Task<CoreWebView2Environment> Env() => envTask ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(Paths.ClientDir, "webview"));

        public MainForm(Bridge bridge, LocalProxy proxy, Icon icon) : this(bridge, proxy, icon, null, null, 0) { }

        public MainForm(Bridge bridge, LocalProxy proxy, Icon icon, string popoutHash, string title, double aspect)
        {
            try { Icon = TrayApp.AppIcon(new Size(32, 32)); } catch { }
            this.bridge = bridge; this.proxy = proxy; this.popoutHash = popoutHash; this.aspect = aspect;
            Text = title ?? "DevCon";
            Icon = icon;
            BackColor = Color.FromArgb(18, 20, 24);
            if (popoutHash == null)
            {
                StartPosition = FormStartPosition.CenterScreen;
                AutoScaleMode = AutoScaleMode.Dpi;
                ClientSize = new Size(1180, 780);
                MinimumSize = new Size(420, 520);
            }
            else
            {
                // Sized to the phone: 80 % of the work area high, width from the aspect ratio (pixels, no auto-scaling).
                AutoScaleMode = AutoScaleMode.None;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.Black;
                var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
                var a = aspect > 0 ? aspect : 1080.0 / 2340.0;
                int ch = (int)(wa.Height * 0.8), cw = (int)Math.Round(ch * a);
                if (cw > wa.Width * 0.9) { cw = (int)(wa.Width * 0.9); ch = (int)Math.Round(cw / a); }
                ClientSize = new Size(cw, ch);
                MinimumSize = new Size(160, 160);
                Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
            }
            Controls.Add(web);
            _ = Init();
        }

        /// <summary>Pop-out: the phone picture changed shape (rotation): keep the height, take the new width (fits the work area).</summary>
        public void SetAspect(double a)
        {
            if (!IsPopout || a <= 0 || Math.Abs(a - aspect) < 0.01) return;
            aspect = a;
            if (WindowState != FormWindowState.Normal) return;
            var wa = Screen.FromControl(this).WorkingArea;
            int ch = ClientSize.Height, cw = (int)Math.Round(ch * a);
            int ncW = Width - ClientSize.Width, ncH = Height - ClientSize.Height;
            if (cw + ncW > wa.Width * 0.95) { cw = (int)(wa.Width * 0.95) - ncW; ch = (int)Math.Round(cw / a); }
            if (ch + ncH > wa.Height) { ch = wa.Height - ncH; cw = (int)Math.Round(ch * a); }
            ClientSize = new Size(Math.Max(cw, 120), Math.Max(ch, 120));
            var l = Math.Min(Math.Max(Left, wa.Left), wa.Right - Width);
            var t = Math.Min(Math.Max(Top, wa.Top), wa.Bottom - Height);
            Location = new Point(l, t);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m)
        {
            const int WM_SIZING = 0x0214;
            if (IsPopout && aspect > 0 && m.Msg == WM_SIZING && m.LParam != IntPtr.Zero)
            {
                // keep the phone's aspect ratio while the user drags an edge/corner
                var r = Marshal.PtrToStructure<RECT>(m.LParam);
                int ncW = Width - ClientSize.Width, ncH = Height - ClientSize.Height;
                int cw = r.Right - r.Left - ncW, ch = r.Bottom - r.Top - ncH;
                int edge = m.WParam.ToInt32();   // 1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right
                if (edge == 3 || edge == 6)
                {
                    cw = (int)Math.Round(ch * aspect);
                    r.Right = r.Left + cw + ncW;
                }
                else
                {
                    ch = (int)Math.Round(cw / aspect);
                    if (edge == 4 || edge == 5) r.Top = r.Bottom - ch - ncH; else r.Bottom = r.Top + ch + ncH;
                }
                Marshal.StructureToPtr(r, m.LParam, false);
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        async Task Init()
        {
            try
            {
                var env = await Env();
                await web.EnsureCoreWebView2Async(env);
                var core = web.CoreWebView2;
                core.Settings.UserAgent += $" DevConWindows/{Const.Version}";
                core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.SetVirtualHostNameToFolderMapping(Const.UiHost, UiFiles.Folder(), CoreWebView2HostResourceAccessKind.Allow);
                var envJs = "window.__devcon = " + J.S(new
                {
                    proxyBase = proxy.Base,
                    secret = proxy.Secret,
                    platform = Const.Platform,
                    version = Const.Version,
                    device = new { id = Client.Identity.DeviceId, name = Environment.MachineName, platform = Const.Platform },
                }) + ";";
                await core.AddScriptToExecuteOnDocumentCreatedAsync(envJs);
                core.WebMessageReceived += (_, e) => bridge.OnMessage(e.WebMessageAsJson, this);
                core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
                core.NavigationStarting += (_, e) =>
                {
                    if (!e.Uri.StartsWith(Const.UiOrigin + "/", StringComparison.OrdinalIgnoreCase) && !e.Uri.StartsWith("about:"))
                    { e.Cancel = true; OpenExternal(e.Uri); }
                };
                core.NavigationCompleted += (_, __) => ready = true;
                core.ProcessFailed += (_, e) => { Log.Write("webview process failed: " + e.ProcessFailedKind); try { core.Reload(); } catch { } };
                core.Navigate(Const.UiOrigin + "/index.html" + (popoutHash ?? ""));
            }
            catch (WebView2RuntimeNotFoundException)
            {
                ShowMessage("DevCon needs Microsoft Edge WebView2 (built into Windows 11).\nInstall it from microsoft.com/edge/webview2, then reopen DevCon.");
            }
            catch (Exception e)
            {
                Log.Write("webview: " + e);
                ShowMessage("The DevCon window could not start:\n" + e.Message);
            }
        }

        void ShowMessage(string text)
        {
            Controls.Remove(web);
            Controls.Add(new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White, Padding = new Padding(24) });
        }

        static void OpenExternal(string uri)
        {
            if (string.IsNullOrEmpty(uri) || !(uri.StartsWith("https://") || uri.StartsWith("http://"))) return;
            try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
        }

        /// <summary>window.__devconReply(id, ok, data) — data is a JSON value.</summary>
        public void Reply(string id, bool ok, string dataJson)
        {
            if (web.CoreWebView2 == null) return;
            _ = web.CoreWebView2.ExecuteScriptAsync($"window.__devconReply && window.__devconReply({JsonSerializer.Serialize(id)}, {(ok ? "true" : "false")}, {dataJson})");
        }

        /// <summary>window.__devconEvent(name, data).</summary>
        public void Event(string name, string dataJson)
        {
            if (!ready || web.CoreWebView2 == null) return;
            _ = web.CoreWebView2.ExecuteScriptAsync($"window.__devconEvent && window.__devconEvent({JsonSerializer.Serialize(name)}, {dataJson})");
        }

        public void ShowWindow()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!IsPopout && !Quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }   // keeps running in the tray
            base.OnFormClosing(e);
        }
    }
}
