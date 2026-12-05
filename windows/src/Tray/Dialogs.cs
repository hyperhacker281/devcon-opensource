using System.Text.Json;

namespace DevCon.Tray
{
    /// <summary>"&lt;client&gt; wants to pair · code 123 456 · Accept / Decline" — shown on this PC only (§1.4).</summary>
    sealed class PairDialog : Form
    {
        /// <summary>Asked when the owner clicks Accept: the connection password, or null to stay on this dialog.</summary>
        public Func<Task<string>> AskPassword;
        /// <summary>Sends the decision (accept, password) to the service; a failure keeps the dialog open after Accept.</summary>
        public Func<bool, string, Task> Submit;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Label countdown;
        readonly long expiresAt;
        bool decided, busy;

        public PairDialog(JsonElement r, Icon icon)
        {
            Text = "DevCon pairing request";
            Icon = icon;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(440, 250);
            expiresAt = r.Long("expiresAt", Const.Now + 120_000);

            var who = new Label
            {
                Text = $"{r.Str("name")} ({r.Str("platform")}, {r.Str("address")}) wants to pair with this PC.",
                Left = 20, Top = 18, Width = 400, Height = 40, Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 10f),
            };
            var code = new Label
            {
                Text = Ids.ShowCode(r.Str("code")),
                Left = 20, Top = 62, Width = 400, Height = 56, TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 30f, FontStyle.Bold),
            };
            var hint = new Label
            {
                Text = "Accept only if the other device shows exactly this code and you started the pairing yourself.",
                Left = 20, Top = 124, Width = 400, Height = 36, ForeColor = Color.DimGray,
            };
            countdown = new Label { Left = 20, Top = 208, Width = 180, Height = 24, ForeColor = Color.DimGray };
            var accept = new Button { Text = "Accept", Left = 236, Top = 200, Width = 90, Height = 32 };
            var decline = new Button { Text = "Decline", Left = 332, Top = 200, Width = 90, Height = 32, DialogResult = DialogResult.Cancel };
            accept.Click += (_, __) => Decide(true);
            decline.Click += (_, __) => Decide(false);
            Controls.AddRange(new Control[] { who, code, hint, countdown, accept, decline });
            CancelButton = decline;     // Enter does NOT accept: a deliberate click is required
            timer.Tick += (_, __) => Tick();
            timer.Start();
            Tick();
        }

        void Tick()
        {
            var left = (expiresAt - Const.Now) / 1000;
            if (left <= 0) { Resolved("expired"); return; }
            countdown.Text = $"Expires in {left} s";
        }

        async void Decide(bool ok)
        {
            if (decided || busy) return;
            busy = true;
            try
            {
                string password = null;
                if (ok)
                {
                    password = AskPassword == null ? null : await AskPassword();
                    if (password == null || decided) return;          // cancelled (or resolved meanwhile): stay / already closed
                }
                try { if (Submit != null) await Submit(ok, password); }
                catch (Exception e)
                {
                    if (ok && !decided && !IsDisposed) { MessageBox.Show(this, e.Message, "DevCon", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                }
                decided = true;
            }
            finally
            {
                busy = false;
                if (decided && !IsDisposed) Close();     // also when it was resolved/expired while a password box was open
            }
        }

        public void Resolved(string state)
        {
            if (state == "pending") return;
            decided = true;
            timer.Stop();
            if (!busy && !IsDisposed) Close();          // with a password box open, Decide closes it afterwards
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!decided && e.CloseReason == CloseReason.UserClosing)
            {
                decided = true;
                var submit = Submit;
                if (submit != null) _ = Task.Run(async () => { try { await submit(false, null); } catch { } });
            }
            timer.Stop();
            base.OnFormClosing(e);
        }
    }

    /// <summary>Persistent "🔒 X connected · Disconnect" strip above the taskbar while any session is open (§1.7).</summary>
    sealed class Indicator : Form
    {
        public event Action<string[]> DisconnectClicked;
        readonly Label text = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.White };
        readonly Button disconnect = new Button { Text = "Disconnect", FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(190, 50, 50) };
        string[] ids = Array.Empty<string>();

        public Indicator()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 36, 44);
            AutoScaleMode = AutoScaleMode.Dpi;
            disconnect.FlatAppearance.BorderSize = 0;
            disconnect.Click += (_, __) => DisconnectClicked?.Invoke(ids);
            Controls.Add(text);
            Controls.Add(disconnect);
            // drag it anywhere by the text; the place is remembered (HKCU\Software\DevCon IndicatorX/Y)
            text.Cursor = Cursors.SizeAll;
            text.MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                ReleaseCapture();
                SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
                SavePosition();
            };
            var tip = new ToolTip();
            tip.SetToolTip(text, "Drag to move");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ReleaseCapture();
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        void SavePosition()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\DevCon");
                k.SetValue("IndicatorX", Left); k.SetValue("IndicatorY", Top);
            }
            catch { }
        }

        static Point? SavedPosition()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DevCon");
                if (k?.GetValue("IndicatorX") is int x && k.GetValue("IndicatorY") is int y) return new Point(x, y);
            }
            catch { }
            return null;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080;   // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        public void Update(List<(string id, string name)> sessions)
        {
            ids = sessions.Select(s => s.id).Where(i => i != null).ToArray();
            if (sessions.Count == 0) { Hide(); return; }
            text.Text = "  🔒 " + string.Join(", ", sessions.Select(s => s.name)) + " connected";
            float scale = DeviceDpi / 96f;
            int w = (int)(380 * scale), h = (int)(40 * scale), bw = (int)(100 * scale), m = (int)(8 * scale);
            var wa = Screen.PrimaryScreen.WorkingArea;
            var at = SavedPosition();
            // keep a remembered spot only if it is still on some screen (monitors change)
            if (at is Point p && Screen.AllScreens.Any(sc => sc.WorkingArea.Contains(new Rectangle(p.X, p.Y, w, h))))
                Bounds = new Rectangle(p.X, p.Y, w, h);
            else
                Bounds = new Rectangle(wa.Right - w - m, wa.Bottom - h - m, w, h);
            text.Bounds = new Rectangle(0, 0, w - bw - m, h);
            disconnect.Bounds = new Rectangle(w - bw - m / 2, m / 2, bw, h - m);
            if (!Visible) Show();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }   // can't be dismissed while connected
            base.OnFormClosing(e);
        }
    }

    /// <summary>Set or change the connection password (asks for the current one when a password already exists).</summary>
    sealed class PasswordDialog : Form
    {
        readonly TextBox cur, a, b;
        public string Password => a.Text;
        public string Current => cur?.Text;

        public PasswordDialog(bool askCurrent = false, string intro = null)
        {
            Text = "DevCon connection password";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            int y = 10;
            var controls = new List<Control>();
            var l1 = new Label { Text = intro ?? "Your devices need this password to open this PC (at least 8 characters).", Left = 16, Top = y, Width = 328, Height = 44 };
            controls.Add(l1); y += 48;
            if (askCurrent)
            {
                controls.Add(new Label { Text = "Current password:", Left = 16, Top = y, Width = 328 }); y += 22;
                cur = new TextBox { UseSystemPasswordChar = true, Left = 16, Top = y, Width = 328 };
                controls.Add(cur); y += 32;
                controls.Add(new Label { Text = "New password:", Left = 16, Top = y, Width = 328 }); y += 22;
            }
            a = new TextBox { UseSystemPasswordChar = true, Left = 16, Top = y, Width = 328 };
            controls.Add(a); y += 32;
            controls.Add(new Label { Text = "Repeat:", Left = 16, Top = y, Width = 328 }); y += 22;
            b = new TextBox { UseSystemPasswordChar = true, Left = 16, Top = y, Width = 328 };
            controls.Add(b); y += 40;
            var ok = new Button { Text = "Save", Left = 188, Top = y, Width = 76 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 268, Top = y, Width = 76 };
            ClientSize = new Size(360, y + 48);
            ok.Click += (_, __) =>
            {
                if (cur != null && cur.Text.Length == 0) { MessageBox.Show(this, "Type the current password.", "DevCon"); return; }
                if (a.Text.Length < 8) { MessageBox.Show(this, "Use at least 8 characters.", "DevCon"); return; }
                if (a.Text != b.Text) { MessageBox.Show(this, "The two entries differ.", "DevCon"); return; }
                DialogResult = DialogResult.OK;
                Close();
            };
            controls.Add(ok); controls.Add(cancel);
            Controls.AddRange(controls.ToArray());
            AcceptButton = ok; CancelButton = cancel;
        }
    }

    /// <summary>Asks once for the existing connection password (e.g. to accept a pairing request).</summary>
    sealed class PasswordPrompt : Form
    {
        readonly TextBox box = new TextBox { UseSystemPasswordChar = true, Left = 16, Top = 58, Width = 328 };
        public string Password => box.Text;

        public PasswordPrompt(string text)
        {
            Text = "DevCon connection password";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(360, 140);
            var l1 = new Label { Text = text, Left = 16, Top = 10, Width = 328, Height = 44 };
            var ok = new Button { Text = "OK", Left = 188, Top = 96, Width = 76 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 268, Top = 96, Width = 76 };
            ok.Click += (_, __) =>
            {
                if (box.Text.Length == 0) { MessageBox.Show(this, "Type the password.", "DevCon"); return; }
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.AddRange(new Control[] { l1, box, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
        }
    }
}
