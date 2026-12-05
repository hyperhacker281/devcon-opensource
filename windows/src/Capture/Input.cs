using System.Runtime.InteropServices;
using System.Text.Json;

namespace DevCon.Capture
{
    /// <summary>Win32 calls of the capture helper (desktops, cursor, input, clipboard).</summary>
    static class User32
    {
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetUserObjectInformationW(IntPtr obj, int index, [Out] char[] info, int length, out int needed);
        [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int Size; public int Flags; public IntPtr Cursor; public POINT Pos; }
        [StructLayout(LayoutKind.Sequential)] public struct ICONINFO { public int IsIcon; public int HotX; public int HotY; public IntPtr Mask; public IntPtr Color; }
        [DllImport("user32.dll", SetLastError = true)] public static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int cx, int cy, int step, IntPtr brush, int flags);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int Dx, Dy; public int MouseData; public uint Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
        /// <summary>INPUT (40 bytes on x64).</summary>
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        public struct INPUT
        {
            [FieldOffset(0)] public int Type;           // 0 mouse, 1 keyboard
            [FieldOffset(8)] public MOUSEINPUT Mouse;
            [FieldOffset(8)] public KEYBDINPUT Key;
        }
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint count, INPUT[] inputs, int size);

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
        [DllImport("user32.dll")] public static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern short VkKeyScanExW(char ch, IntPtr hkl);
        [DllImport("user32.dll")] public static extern uint MapVirtualKeyExW(uint code, uint mapType, IntPtr hkl);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] public static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GlobalLock(IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GlobalUnlock(IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GlobalFree(IntPtr mem);
    }

    /// <summary>
    /// Keeps the calling thread on the current INPUT desktop (Default, or Winlogon for the lock/sign-in screen and UAC),
    /// so duplication, GetCursorInfo and SendInput all follow desktop switches. One per thread.
    /// </summary>
    sealed class DesktopFollower
    {
        const uint GENERIC_ALL = 0x10000000;
        IntPtr current;
        public string Name { get; private set; } = "";

        /// <summary>Attaches the thread to the input desktop; true when that is a different desktop than before.</summary>
        public bool Sync()
        {
            var h = User32.OpenInputDesktop(0, false, GENERIC_ALL);
            if (h == IntPtr.Zero) return false;
            var name = NameOf(h);
            if (current != IntPtr.Zero && string.Equals(name, Name, StringComparison.OrdinalIgnoreCase)) { User32.CloseDesktop(h); return false; }
            if (!User32.SetThreadDesktop(h))
            {
                Log.Write($"SetThreadDesktop({name}) failed: {Marshal.GetLastWin32Error()}");
                User32.CloseDesktop(h);
                return false;
            }
            if (current != IntPtr.Zero) User32.CloseDesktop(current);
            current = h;
            var changed = Name.Length > 0;
            Name = name;
            if (changed) Log.Write("input desktop → " + name);
            return true;
        }

        static string NameOf(IntPtr h)
        {
            var buf = new char[256];
            return User32.GetUserObjectInformationW(h, 2 /* UOI_NAME */, buf, buf.Length * 2, out _) ? new string(buf).TrimEnd('\0') : "";
        }
    }

    /// <summary>Mouse/keyboard/text/clipboard from the viewer, injected with SendInput on the input desktop (works on the lock screen).</summary>
    sealed class InputInjector
    {
        readonly DesktopFollower desk = new DesktopFollower();
        long lastSync;
        /// <summary>Desktop rectangle (physical pixels, virtual-screen coordinates) of the display being shown.</summary>
        public volatile int[] Rect = { 0, 0, 1920, 1080 };
        readonly HashSet<int> keysDown = new HashSet<int>();
        int buttonsDown;            // 1 left, 2 right, 4 middle
        int touchId = -1;
        double wheelX, wheelY;

        const uint MOVE = 0x1, LEFTDOWN = 0x2, LEFTUP = 0x4, RIGHTDOWN = 0x8, RIGHTUP = 0x10, MIDDLEDOWN = 0x20, MIDDLEUP = 0x40,
            WHEEL = 0x800, HWHEEL = 0x1000, VIRTUALDESK = 0x4000, ABSOLUTE = 0x8000;
        const uint K_EXTENDED = 0x1, K_UP = 0x2, K_UNICODE = 0x4, K_SCANCODE = 0x8;

        public void Handle(JsonElement m)
        {
            var now = Environment.TickCount64;
            if (now - lastSync > 150) { desk.Sync(); lastSync = now; }
            switch (m.Str("t"))
            {
                case "mouse":
                {
                    double x = Num(m, "x"), y = Num(m, "y");
                    var a = m.Str("a");
                    int b = (m.Str("button") ?? "left") switch { "right" => 2, "middle" => 4, _ => 1 };
                    if (a == "move") Send(MoveTo(x, y));
                    else if (a == "down") { Send(MoveTo(x, y), Btn(b, true)); buttonsDown |= b; }
                    else if (a == "up") { Send(MoveTo(x, y), Btn(b, false)); buttonsDown &= ~b; }
                    break;
                }
                case "touch":
                {
                    // the phone-style message: the first finger is the left button
                    int id = (int)m.Long("id");
                    double x = Num(m, "x"), y = Num(m, "y");
                    var a = m.Str("a");
                    if (a == "down" && touchId < 0) { touchId = id; Send(MoveTo(x, y), Btn(1, true)); buttonsDown |= 1; }
                    else if (id == touchId && a == "move") Send(MoveTo(x, y));
                    else if (id == touchId && a == "up") { touchId = -1; Send(MoveTo(x, y), Btn(1, false)); buttonsDown &= ~1; }
                    break;
                }
                case "scroll":
                {
                    var list = new List<User32.INPUT>();
                    if (m.Prop("x").ValueKind == JsonValueKind.Number) list.Add(MoveTo(Num(m, "x"), Num(m, "y")));
                    wheelY += Num(m, "dy") * 120; wheelX += -Num(m, "dx") * 120;
                    int vy = (int)wheelY, vx = (int)wheelX;
                    wheelY -= vy; wheelX -= vx;
                    if (vy != 0) list.Add(Mouse(0, 0, WHEEL, vy));
                    if (vx != 0) list.Add(Mouse(0, 0, HWHEEL, vx));
                    Send(list.ToArray());
                    break;
                }
                case "key":
                {
                    var code = m.Str("code");
                    bool down = m.Str("a") != "up";
                    if (!string.IsNullOrEmpty(code)) KeyByCode(code, down);
                    break;
                }
                case "text": Text(m.Str("s") ?? ""); break;
                case "clipboard":
                {
                    var s = m.Str("s") ?? "";
                    if (SetClipboard(s) && m.Bool("paste")) Chord(0x1D, 0x2F);   // Ctrl+V
                    break;
                }
                case "win": Tap(0x5B, true); break;
                case "wake": Send(Mouse(1, 0, MOVE, 0), Mouse(-1, 0, MOVE, 0)); break;
                case "releaseAll": ReleaseAll(); break;
            }
        }

        static double Num(JsonElement m, string k)
        {
            var v = m.Prop(k);
            return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        }

        // ------------------------------------------------------------------ mouse
        static User32.INPUT Mouse(int dx, int dy, uint flags, int data) =>
            new User32.INPUT { Type = 0, Mouse = new User32.MOUSEINPUT { Dx = dx, Dy = dy, Flags = flags, MouseData = data } };

        User32.INPUT MoveTo(double nx, double ny)
        {
            var r = Rect;
            nx = Math.Clamp(double.IsFinite(nx) ? nx : 0, 0, 1); ny = Math.Clamp(double.IsFinite(ny) ? ny : 0, 0, 1);
            double px = r[0] + nx * Math.Max(1, r[2] - 1), py = r[1] + ny * Math.Max(1, r[3] - 1);
            int vx = User32.GetSystemMetrics(76), vy = User32.GetSystemMetrics(77), vw = User32.GetSystemMetrics(78), vh = User32.GetSystemMetrics(79);
            if (vw <= 1 || vh <= 1) { vx = r[0]; vy = r[1]; vw = r[2]; vh = r[3]; }
            int ax = (int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1));
            int ay = (int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1));
            return Mouse(Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535), MOVE | ABSOLUTE | VIRTUALDESK, 0);
        }

        static User32.INPUT Btn(int b, bool down) => Mouse(0, 0, b switch
        {
            2 => down ? RIGHTDOWN : RIGHTUP,
            4 => down ? MIDDLEDOWN : MIDDLEUP,
            _ => down ? LEFTDOWN : LEFTUP,
        }, 0);

        void Send(params User32.INPUT[] inputs)
        {
            if (inputs.Length == 0) return;
            int size = Marshal.SizeOf<User32.INPUT>();
            if (User32.SendInput((uint)inputs.Length, inputs, size) == 0)
            {
                // the input desktop probably changed (lock screen, UAC): follow it and try once more
                desk.Sync(); lastSync = Environment.TickCount64;
                User32.SendInput((uint)inputs.Length, inputs, size);
            }
        }

        // ------------------------------------------------------------------ keyboard
        static User32.INPUT Scan(int scan, bool ext, bool down) => new User32.INPUT
        {
            Type = 1,
            Key = new User32.KEYBDINPUT { Scan = (ushort)scan, Flags = K_SCANCODE | (ext ? K_EXTENDED : 0) | (down ? 0 : K_UP) },
        };
        static User32.INPUT Vk(int vk, bool down, uint scan = 0, bool ext = false) => new User32.INPUT
        {
            Type = 1,
            Key = new User32.KEYBDINPUT { Vk = (ushort)vk, Scan = (ushort)scan, Flags = (down ? 0 : K_UP) | (ext ? K_EXTENDED : 0) },
        };

        void KeyByCode(string code, bool down)
        {
            if (KeyMap.Scan.TryGetValue(code, out var sc))
            {
                int id = sc.scan | (sc.ext ? 0x100 : 0);
                if (down) keysDown.Add(id); else keysDown.Remove(id);
                Send(Scan(sc.scan, sc.ext, down));
            }
            else if (KeyMap.Vk.TryGetValue(code, out var vk))
            {
                int id = 0x10000 | vk;
                if (down) keysDown.Add(id); else keysDown.Remove(id);
                Send(Vk(vk, down, 0, vk >= 0xA6 && vk <= 0xB7));
            }
        }

        /// <summary>Press and release one key (scan code).</summary>
        void Tap(int scan, bool ext) => Send(Scan(scan, ext, true), Scan(scan, ext, false));

        /// <summary>Modifier (scan) + key (scan): e.g. Ctrl+V.</summary>
        void Chord(int mod, int key) => Send(Scan(mod, false, true), Scan(key, false, true), Scan(key, false, false), Scan(mod, false, false));

        void Text(string s)
        {
            if (s.Length > 4000) s = s.Substring(0, 4000);
            IntPtr hkl;
            var fg = User32.GetForegroundWindow();
            hkl = User32.GetKeyboardLayout(fg != IntPtr.Zero ? User32.GetWindowThreadProcessId(fg, IntPtr.Zero) : 0);
            var batch = new List<User32.INPUT>();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\r') { if (i + 1 < s.Length && s[i + 1] == '\n') continue; c = '\n'; }
                if (c == '\n') { batch.Add(Scan(0x1C, false, true)); batch.Add(Scan(0x1C, false, false)); continue; }
                if (c == '\t') { batch.Add(Scan(0x0F, false, true)); batch.Add(Scan(0x0F, false, false)); continue; }
                // letters, digits and space as real key presses (PIN boxes and some sign-in fields ignore VK_PACKET);
                // everything else as Unicode characters
                if (c < 128 && (char.IsLetterOrDigit(c) || c == ' '))
                {
                    short r = User32.VkKeyScanExW(c, hkl);
                    int vk = r & 0xFF, shift = (r >> 8) & 0xFF;
                    if (r != -1 && vk != 0xFF && (shift & ~1) == 0)
                    {
                        uint sc = User32.MapVirtualKeyExW((uint)vk, 0 /* MAPVK_VK_TO_VSC */, hkl);
                        if (shift == 1) batch.Add(Vk(0x10, true, 0x2A));
                        batch.Add(Vk(vk, true, sc)); batch.Add(Vk(vk, false, sc));
                        if (shift == 1) batch.Add(Vk(0x10, false, 0x2A));
                        continue;
                    }
                }
                batch.Add(new User32.INPUT { Type = 1, Key = new User32.KEYBDINPUT { Scan = c, Flags = K_UNICODE } });
                batch.Add(new User32.INPUT { Type = 1, Key = new User32.KEYBDINPUT { Scan = c, Flags = K_UNICODE | K_UP } });
                if (batch.Count > 200) { Send(batch.ToArray()); batch.Clear(); }
            }
            Send(batch.ToArray());
        }

        /// <summary>Lets go of every key and button the viewer still holds (viewer left / switched).</summary>
        public void ReleaseAll()
        {
            var list = new List<User32.INPUT>();
            foreach (var id in keysDown)
            {
                if ((id & 0x10000) != 0) list.Add(Vk(id & 0xFF, false));
                else list.Add(Scan(id & 0xFF, (id & 0x100) != 0, false));
            }
            keysDown.Clear();
            if ((buttonsDown & 1) != 0) list.Add(Btn(1, false));
            if ((buttonsDown & 2) != 0) list.Add(Btn(2, false));
            if ((buttonsDown & 4) != 0) list.Add(Btn(4, false));
            buttonsDown = 0; touchId = -1;
            if (list.Count > 0) Send(list.ToArray());
        }

        // ------------------------------------------------------------------ clipboard
        /// <summary>
        /// Sets the clipboard text. SetClipboardData needs an owner window, and the input thread must stay window-free
        /// (SetThreadDesktop fails on threads with windows), so this runs on a short-lived thread with a message-only window.
        /// </summary>
        static bool SetClipboard(string s)
        {
            bool ok = false;
            var t = new Thread(() =>
            {
                var hwnd = User32.CreateWindowExW(0, "STATIC", "DevCon clipboard", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                try
                {
                    bool open = false;
                    for (int i = 0; i < 10 && !(open = User32.OpenClipboard(hwnd)); i++) Thread.Sleep(20);
                    if (!open) return;
                    try
                    {
                        User32.EmptyClipboard();
                        var bytes = (s.Length + 1) * 2;
                        var mem = User32.GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)(uint)bytes);
                        if (mem == IntPtr.Zero) return;
                        var p = User32.GlobalLock(mem);
                        if (p == IntPtr.Zero) { User32.GlobalFree(mem); return; }
                        Marshal.Copy(s.ToCharArray(), 0, p, s.Length);
                        Marshal.WriteInt16(p, s.Length * 2, 0);
                        User32.GlobalUnlock(mem);
                        if (User32.SetClipboardData(13 /* CF_UNICODETEXT */, mem) == IntPtr.Zero) { User32.GlobalFree(mem); return; }
                        ok = true;
                    }
                    finally { User32.CloseClipboard(); }
                }
                catch (Exception e) { Log.Write("clipboard: " + e.Message); }
                finally { if (hwnd != IntPtr.Zero) User32.DestroyWindow(hwnd); }
            }) { IsBackground = true, Name = "clipboard" };
            t.Start();
            t.Join(3000);
            return ok;
        }
    }

    /// <summary>DOM KeyboardEvent.code → PC/AT set-1 scan code (+E0 extended), or a virtual key where scan codes don't fit.</summary>
    static class KeyMap
    {
        public static readonly Dictionary<string, (int scan, bool ext)> Scan = Build();
        public static readonly Dictionary<string, int> Vk = new Dictionary<string, int>
        {
            ["Pause"] = 0x13, ["AudioVolumeMute"] = 0xAD, ["AudioVolumeDown"] = 0xAE, ["AudioVolumeUp"] = 0xAF,
            ["MediaTrackNext"] = 0xB0, ["MediaTrackPrevious"] = 0xB1, ["MediaStop"] = 0xB2, ["MediaPlayPause"] = 0xB3,
            ["BrowserBack"] = 0xA6, ["BrowserForward"] = 0xA7, ["BrowserRefresh"] = 0xA8, ["BrowserSearch"] = 0xAA, ["BrowserHome"] = 0xAC,
            ["F13"] = 0x7C, ["F14"] = 0x7D, ["F15"] = 0x7E, ["F16"] = 0x7F, ["F17"] = 0x80, ["F18"] = 0x81, ["F19"] = 0x82, ["F20"] = 0x83,
        };

        static Dictionary<string, (int, bool)> Build()
        {
            var d = new Dictionary<string, (int, bool)>(StringComparer.Ordinal);
            void N(string code, int sc) => d[code] = (sc, false);
            void E(string code, int sc) => d[code] = (sc, true);
            N("Escape", 0x01);
            for (int i = 1; i <= 9; i++) N("Digit" + i, 0x01 + i);
            N("Digit0", 0x0B); N("Minus", 0x0C); N("Equal", 0x0D); N("Backspace", 0x0E); N("Tab", 0x0F);
            var row1 = "QWERTYUIOP"; for (int i = 0; i < row1.Length; i++) N("Key" + row1[i], 0x10 + i);
            N("BracketLeft", 0x1A); N("BracketRight", 0x1B); N("Enter", 0x1C); N("ControlLeft", 0x1D);
            var row2 = "ASDFGHJKL"; for (int i = 0; i < row2.Length; i++) N("Key" + row2[i], 0x1E + i);
            N("Semicolon", 0x27); N("Quote", 0x28); N("Backquote", 0x29); N("ShiftLeft", 0x2A); N("Backslash", 0x2B);
            var row3 = "ZXCVBNM"; for (int i = 0; i < row3.Length; i++) N("Key" + row3[i], 0x2C + i);
            N("Comma", 0x33); N("Period", 0x34); N("Slash", 0x35); N("ShiftRight", 0x36); N("NumpadMultiply", 0x37);
            N("AltLeft", 0x38); N("Space", 0x39); N("CapsLock", 0x3A);
            for (int i = 1; i <= 10; i++) N("F" + i, 0x3A + i);
            E("NumLock", 0x45); N("ScrollLock", 0x46);
            N("Numpad7", 0x47); N("Numpad8", 0x48); N("Numpad9", 0x49); N("NumpadSubtract", 0x4A);
            N("Numpad4", 0x4B); N("Numpad5", 0x4C); N("Numpad6", 0x4D); N("NumpadAdd", 0x4E);
            N("Numpad1", 0x4F); N("Numpad2", 0x50); N("Numpad3", 0x51); N("Numpad0", 0x52); N("NumpadDecimal", 0x53);
            N("IntlBackslash", 0x56); N("F11", 0x57); N("F12", 0x58); N("IntlRo", 0x73); N("IntlYen", 0x7D);
            E("NumpadEnter", 0x1C); E("ControlRight", 0x1D); E("NumpadDivide", 0x35); E("PrintScreen", 0x37); E("AltRight", 0x38);
            E("Home", 0x47); E("ArrowUp", 0x48); E("PageUp", 0x49); E("ArrowLeft", 0x4B); E("ArrowRight", 0x4D);
            E("End", 0x4F); E("ArrowDown", 0x50); E("PageDown", 0x51); E("Insert", 0x52); E("Delete", 0x53);
            E("MetaLeft", 0x5B); E("MetaRight", 0x5C); E("ContextMenu", 0x5D);
            // older browsers report the Windows keys as OSLeft/OSRight
            E("OSLeft", 0x5B); E("OSRight", 0x5C);
            return d;
        }
    }
}
