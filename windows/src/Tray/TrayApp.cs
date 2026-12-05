using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DevCon.Tray
{
    /// <summary>Tray icon + menu, the WebView2 window, the pipe to the service (pairing dialog, "connected" indicator, lock).</summary>
    sealed class TrayApp : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly Control ui = new Control();
        readonly PipeClient pipe = new PipeClient();
        readonly LocalProxy proxy = new LocalProxy();
        public LocalProxy Proxy => proxy;
        readonly Bridge bridge;
        readonly Icon icon;
        readonly ToolStripMenuItem statusItem, sharingItem, startItem, folderItem;
        readonly Dictionary<string, PairDialog> pairDialogs = new Dictionary<string, PairDialog>();
        readonly Indicator indicator = new Indicator();
        HashSet<string> knownSessions = new HashSet<string>();
        MainForm main;
        bool sharing = true;
        bool passwordSet;

        public TrayApp(EventWaitHandle show, EventWaitHandle quit, bool background)
        {
            ui.CreateControl();
            icon = AppIcon(SystemInformation.SmallIconSize);
            Client.Init();
            bridge = new Bridge(this, pipe);
            Client.Notify += (name, data) => bridge.Event(name, data);

            var menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem("Connecting to the DevCon Host service…") { Enabled = false };
            sharingItem = new ToolStripMenuItem("Share this PC (DevCon Host)", null, async (_, __) => await Try(() => pipe.Call("setSharing", new { on = !sharing })));
            startItem = new ToolStripMenuItem("Start with Windows", null, (_, __) => { Installer.StartsWithWindows = !Installer.StartsWithWindows; startItem.Checked = Installer.StartsWithWindows; }) { Checked = Installer.StartsWithWindows };
            folderItem = new ToolStripMenuItem("Receive folder…", null, (_, __) => PickReceiveFolder());
            menu.Items.AddRange(new ToolStripItem[]
            {
                new ToolStripMenuItem("Open DevCon", null, (_, __) => ShowMain()) { Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) },
                new ToolStripSeparator(),
                sharingItem,
                new ToolStripMenuItem("Set connection password…", null, (_, __) => SetPassword()),
                folderItem,
                startItem,
                new ToolStripSeparator(),
                statusItem,
                new ToolStripMenuItem($"Version {Const.Version}") { Enabled = false },
                new ToolStripMenuItem("Remove DevCon from this PC…", null, (_, __) => { if (Installer.LaunchElevated("--uninstall")) Quit(); }),
                new ToolStripMenuItem("Quit", null, (_, __) => Quit()),
            });
            menu.Opening += (_, __) => startItem.Checked = Installer.StartsWithWindows;
            tray = new NotifyIcon { Icon = icon, Text = "DevCon", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
            tray.BalloonTipClicked += (_, __) => ShowMain();
            indicator.DisconnectClicked += ids => { foreach (var id in ids) _ = Try(() => pipe.Call("disconnect", new { clientId = id })); };

            pipe.Event += (ev, data) => OnUi(() => OnPipeEvent(ev, data));
            pipe.ConnectedChanged += c => OnUi(() => { if (c) OnPipeConnected(); else { statusItem.Text = "DevCon Host service not running"; indicator.Update(new List<(string, string)>()); } });
            pipe.Start();

            ThreadPool.RegisterWaitForSingleObject(show, (_, __) => OnUi(ShowMain), null, -1, false);
            ThreadPool.RegisterWaitForSingleObject(quit, (_, __) => OnUi(Quit), null, -1, true);

            _ = StartProxy(background);
        }

        async Task StartProxy(bool background)
        {
            try { await proxy.StartAsync(); }
            catch (Exception e) { Log.Write("proxy: " + e); }
            main = new MainForm(bridge, proxy, icon);
            bridge.Form = main;
            _ = main.Handle;              // create the window (hidden) so WebView2 and BeginInvoke work
            if (!background) ShowMain();
            Log.Write($"tray started {Const.Version}");
        }

        public void OnUi(Action a) { if (ui.IsHandleCreated) ui.BeginInvoke(a); }

        void ShowMain() { if (main != null) main.ShowWindow(); }

        async Task Try(Func<Task> f)
        {
            try { await f(); }
            catch (Exception e) { Balloon("DevCon", e.Message); }
        }

        void Balloon(string title, string text) => tray.ShowBalloonTip(5000, title, text, ToolTipIcon.None);

        // ------------------------------------------------------------------ pipe events
        async void OnPipeConnected()
        {
            statusItem.Text = "DevCon Host running";
            try
            {
                // default receive folder: E:\FromPhone if there is an E: drive, else Downloads\FromPhone of this user
                var r = await pipe.Call("receiveFolderIsDefault");
                if (r.Bool("isDefault") && !Directory.Exists(@"E:\"))
                    await pipe.Call("setReceiveFolder", new { path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "FromPhone") });
            }
            catch (Exception e) { Log.Write("receive folder default: " + e.Message); }
        }

        void OnPipeEvent(string ev, JsonElement data)
        {
            switch (ev)
            {
                case "status":
                    sharing = data.Bool("sharing", true);
                    passwordSet = data.Bool("passwordSet");
                    sharingItem.Checked = sharing;
                    var listening = data.Bool("listening");
                    statusItem.Text = !sharing ? "Sharing is off" : listening ? $"Shared on {data.Str("address")}:{Const.Port}" : "Waiting for Tailscale…";
                    folderItem.Text = "Receive folder: " + (data.Str("receiveFolder") ?? "?") + "…";
                    if (!data.Bool("passwordSet") && sharing)
                        Balloon("DevCon", "Set a connection password so your devices can open this PC (right-click the DevCon icon).");
                    UpdateSessions(data.Prop("sessions"));
                    bridge.Event("host", data);
                    break;
                case "sessions":
                    UpdateSessions(data);
                    bridge.Event("host", new { sessions = data });
                    break;
                case "pairRequest":
                {
                    var id = data.Str("id");
                    if (id == null || pairDialogs.ContainsKey(id)) break;
                    var dlg = new PairDialog(data, icon);
                    pairDialogs[id] = dlg;
                    dlg.AskPassword = () => PairPassword(dlg);
                    dlg.Submit = (accept, password) => pipe.Call("pairDecision", new { id, accept, password });
                    dlg.FormClosed += (_, __) => pairDialogs.Remove(id);
                    dlg.Show();
                    dlg.Activate();
                    Balloon("DevCon pairing request", $"{data.Str("name")} wants to pair · code {Ids.ShowCode(data.Str("code"))}");
                    break;
                }
                case "pairUpdate":
                {
                    var id = data.Str("id");
                    if (id != null && pairDialogs.TryGetValue(id, out var dlg)) dlg.Resolved(data.Str("state"));
                    if (data.Str("state") == "accepted") Balloon("DevCon", $"{data.Str("name")} is now paired with this PC.");
                    bridge.Event("host", new { paired = true });
                    break;
                }
                case "notify":
                    Balloon(data.Str("title") ?? "DevCon", data.Str("text") ?? "");
                    break;
                case "lock":
                    LockWorkStation();
                    break;
            }
        }

        [DllImport("user32.dll")] static extern bool LockWorkStation();

        void UpdateSessions(JsonElement list)
        {
            var items = new List<(string id, string name)>();
            if (list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                    if (!items.Any(x => x.id == s.Str("clientId"))) items.Add((s.Str("clientId"), s.Str("name")));
            indicator.Update(items);
            var now = items.Select(x => x.id).ToHashSet();
            knownSessions = now;
            var tip = items.Count == 0 ? "DevCon" : "DevCon · 🔒 " + string.Join(", ", items.Select(x => x.name)) + " connected";
            tray.Text = tip.Length > 127 ? tip.Substring(0, 127) : tip;
        }

        // ------------------------------------------------------------------ settings
        async void SetPassword()
        {
            // once a password exists the service only changes it with the current one
            bool has = passwordSet;
            try { has = (await pipe.Call("status")).Bool("passwordSet"); } catch { }
            using var dlg = new PasswordDialog(askCurrent: has);
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                await pipe.Call("setPassword", new { password = dlg.Password, current = has ? dlg.Current : null });
                passwordSet = true;
                Balloon("DevCon", "Connection password saved.");
            }
            catch (Exception e) { MessageBox.Show(e.Message, "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        /// <summary>
        /// Accepting a pairing request needs the connection password typed here. With no password yet, the owner sets one
        /// first (that new password then confirms the accept). Null = cancelled.
        /// </summary>
        async Task<string> PairPassword(IWin32Window owner)
        {
            bool has = passwordSet;
            try { has = (await pipe.Call("status")).Bool("passwordSet"); } catch { }
            if (!has)
            {
                using var set = new PasswordDialog(askCurrent: false,
                    intro: "Before you accept a device, set this PC's connection password (at least 8 characters). Your devices need it to open this PC.");
                if (set.ShowDialog(owner) != DialogResult.OK) return null;
                try { await pipe.Call("setPassword", new { password = set.Password }); passwordSet = true; }
                catch (Exception e) { MessageBox.Show(owner, e.Message, "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Warning); return null; }
                return set.Password;
            }
            using var ask = new PasswordPrompt("Type this PC's DevCon connection password to accept the device.");
            return ask.ShowDialog(owner) == DialogResult.OK ? ask.Password : null;
        }

        public string PickReceiveFolder()
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Files sent from your phone's share sheet land in this folder.",
                UseDescriptionForTitle = true,
                SelectedPath = Directory.Exists(@"E:\") ? @"E:\FromPhone" : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            if (dlg.ShowDialog() != DialogResult.OK) return null;
            var path = dlg.SelectedPath;
            _ = Try(() => pipe.Call("setReceiveFolder", new { path }));
            return path;
        }

        /// <summary>The app icon from the exe (devcon.ico), at the given size; the drawn "D" only if that fails.</summary>
        public static Icon AppIcon(Size size)
        {
            try
            {
                using var big = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (big != null) return new Icon(big, size);
            }
            catch { }
            return MakeIcon();
        }

        static Icon MakeIcon()
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using var path = new GraphicsPath();
                int r = 8;
                path.AddArc(1, 1, r * 2, r * 2, 180, 90); path.AddArc(31 - r * 2, 1, r * 2, r * 2, 270, 90);
                path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90); path.AddArc(1, 31 - r * 2, r * 2, r * 2, 90, 90);
                path.CloseFigure();
                using var fill = new LinearGradientBrush(new Rectangle(0, 0, 32, 32), Color.FromArgb(56, 132, 255), Color.FromArgb(24, 82, 200), 45f);
                g.FillPath(fill, path);
                using var f = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("D", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        void Quit()
        {
            try { tray.Visible = false; } catch { }
            try { indicator.Close(); } catch { }
            try { pipe.Dispose(); } catch { }
            try { proxy.StopAsync().Wait(2000); } catch { }
            if (main != null) { main.Quitting = true; try { main.Close(); main.Dispose(); } catch { } }
            ExitThread();
        }
    }
}
