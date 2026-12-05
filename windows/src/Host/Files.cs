using System.Collections.Concurrent;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DevCon.Host
{
    /// <summary>File access for /v1/fs/* — all fixed drives plus the receive folder. The service runs as SYSTEM.</summary>
    sealed class FileApi
    {
        readonly HostStore store;
        public FileApi(HostStore store) { this.store = store; }

        sealed class Upload { public string Uid, Path, Tmp, Fp; public long Size; public bool Overwrite; public long Created; }
        readonly ConcurrentDictionary<string, Upload> uploads = new ConcurrentDictionary<string, Upload>();

        public object Roots()
        {
            var list = new List<object>();
            var inbox = store.ReceiveFolder;
            try
            {
                Directory.CreateDirectory(inbox);
                var di = new DriveInfo(Path.GetPathRoot(inbox));
                list.Add(new { name = "Received (" + inbox + ")", path = inbox, free = di.AvailableFreeSpace, total = di.TotalSize, inbox = true });
            }
            catch { }
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    var label = string.IsNullOrEmpty(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
                    list.Add(new { name = $"{label} ({d.Name.TrimEnd('\\')})", path = d.Name, free = d.AvailableFreeSpace, total = d.TotalSize });
                }
                catch { }
            }
            return list;
        }

        /// <summary>What a request is about to do with a path (decides which protected folders apply).</summary>
        public enum Use
        {
            /// <summary>List / download / thumbnail.</summary>
            Read,
            /// <summary>Create or overwrite a file, create a folder.</summary>
            Write,
            /// <summary>Delete, or either end of a rename/move: also refused on any folder that CONTAINS a protected one.</summary>
            Tree,
        }

        /// <summary>
        /// Normalises a client path. Relative paths (and "inbox/…") resolve inside the receive folder, so a phone's share
        /// sheet can PUT "photo.jpg" and it lands in E:\FromPhone. Only fixed local drives; no UNC/device paths/streams.
        /// The result is the REAL path (junctions, symbolic links and 8.3 names resolved) and has passed the
        /// protected-folder rules for <paramref name="use"/> (the service is LocalSystem: see <see cref="Check"/>).
        /// </summary>
        public string Resolve(string p, Use use = Use.Read)
        {
            if (string.IsNullOrWhiteSpace(p)) throw new ApiError(400, "not_found", "Missing path");
            p = p.Replace('/', '\\');
            if (p.StartsWith(@"\\")) throw new ApiError(403, "forbidden", "Network and device paths are not allowed");
            if (p.StartsWith(@"inbox\", StringComparison.OrdinalIgnoreCase) || p.Equals("inbox", StringComparison.OrdinalIgnoreCase)) p = p.Length > 6 ? p.Substring(6) : "";
            string full;
            if (!Path.IsPathFullyQualified(p))
            {
                var inbox = Path.GetFullPath(store.ReceiveFolder);
                Directory.CreateDirectory(inbox);
                full = Path.GetFullPath(Path.Combine(inbox, p.TrimStart('\\')));
                if (!Under(full, inbox)) throw new ApiError(403, "forbidden", "Path leaves the receive folder");
            }
            else full = Path.GetFullPath(p);
            if (full.StartsWith(@"\\")) throw new ApiError(403, "forbidden", "Network and device paths are not allowed");
            if (full.IndexOf(':', 2) >= 0 || full.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0)
                throw new ApiError(403, "forbidden", "Alternate data streams and wildcards are not allowed");
            full = RealPath(full);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) throw new ApiError(403, "forbidden", "Not a local drive");
            DriveInfo di;
            try { di = new DriveInfo(root); } catch { throw new ApiError(403, "forbidden", "Not a local drive"); }
            if (di.DriveType != DriveType.Fixed) throw new ApiError(403, "forbidden", "Only fixed drives are shared");
            Check(full, use);
            return full;
        }

        // ---------------------------------------------------------------- protected folders
        // The service runs as LocalSystem, so NTFS permissions don't stop it. A session may read ordinary files anywhere on
        // the fixed drives but may not touch DevCon's own data (keys, password hash, lockout state), and may not write where
        // a write turns into code execution or tampering: Windows, Program Files, ProgramData, the install folder, Startup
        // folders and every profile's AppData.

        static bool Present(string p) { try { File.GetAttributes(p); return true; } catch { return false; } }

        /// <summary>
        /// Resolves the deepest existing ancestor with <see cref="Native.FinalPath"/> (links, junctions, short names) and
        /// re-appends the parts that don't exist yet. Refuses paths whose existing part can't be resolved (e.g. dangling links).
        /// </summary>
        static string RealPath(string full)
        {
            var rest = new Stack<string>();
            var cur = full.Length > 3 ? full.TrimEnd('\\') : full;
            while (!Present(cur))
            {
                var parent = Path.GetDirectoryName(cur);
                if (parent == null) return full;                       // the drive isn't there: the drive check refuses it
                rest.Push(Path.GetFileName(cur));
                cur = parent;
            }
            var real = Native.FinalPath(cur) ?? throw new ApiError(403, "forbidden", "That location can't be checked (link or unusual volume)");
            // Win32 drops trailing dots/spaces when it creates a name, so check the name that will really exist
            foreach (var part in rest) real = Path.Combine(real, part.TrimEnd('.', ' '));
            return real;
        }

        static string Slash(string p) => p.EndsWith('\\') ? p : p + "\\";

        /// <summary>True if <paramref name="path"/> is <paramref name="dir"/> or inside it (case-insensitive, whole components).</summary>
        static bool Under(string path, string dir) =>
            !string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(dir) && Slash(path).StartsWith(Slash(dir), StringComparison.OrdinalIgnoreCase);

        static string Real(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            try
            {
                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir));
                return (Present(full) ? Native.FinalPath(full) : null) ?? full.TrimEnd('\\');
            }
            catch { return null; }
        }

        sealed class Rules
        {
            public List<string> NoAccess = new List<string>();      // not even readable
            public List<string> NoWrite = new List<string>();       // readable, never writable
            public string ProgramData, ProfilesDir;
            public List<string> ProfileAppData = new List<string>();
            public long Built;
        }
        Rules rules;

        Rules GetRules()
        {
            var r = rules;
            if (r != null && Const.Now - r.Built < 10 * 60_000) return r;
            r = new Rules { Built = Const.Now };
            void Add(List<string> list, string dir) { var x = Real(dir); if (x != null && !list.Contains(x, StringComparer.OrdinalIgnoreCase)) list.Add(x); }

            var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Add(r.NoAccess, Paths.HostDir);
            Add(r.NoAccess, @"C:\ProgramData\DevCon");
            if (!string.IsNullOrEmpty(windir)) Add(r.NoAccess, Path.Combine(windir, "System32", "config"));   // SAM/SECURITY hive backups

            Add(r.NoWrite, windir);
            Add(r.NoWrite, Environment.GetEnvironmentVariable("SystemRoot"));
            Add(r.NoWrite, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            Add(r.NoWrite, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            Add(r.NoWrite, Environment.GetEnvironmentVariable("ProgramFiles"));
            Add(r.NoWrite, Environment.GetEnvironmentVariable("ProgramFiles(x86)"));
            Add(r.NoWrite, Environment.GetEnvironmentVariable("ProgramW6432"));
            try { Add(r.NoWrite, Installer.InstallDir); } catch { }
            try { Add(r.NoWrite, Path.GetDirectoryName(Environment.ProcessPath)); } catch { }
            Add(r.NoWrite, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));
            Add(r.NoWrite, @"%ProgramData%\Microsoft\Windows\Start Menu\Programs\Startup");
            r.ProgramData = Real(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)) ?? Real("%ProgramData%");

            // every profile's AppData (Roaming\...\Startup included): profiles under the profiles folder by pattern,
            // plus any profile registered elsewhere
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
                r.ProfilesDir = Real(k?.GetValue("ProfilesDirectory") as string);
                if (k != null)
                    foreach (var sid in k.GetSubKeyNames())
                    {
                        using var sk = k.OpenSubKey(sid);
                        var img = sk?.GetValue("ProfileImagePath") as string;
                        if (!string.IsNullOrEmpty(img)) Add(r.ProfileAppData, Path.Combine(Environment.ExpandEnvironmentVariables(img), "AppData"));
                    }
            }
            catch { }
            r.ProfilesDir ??= Real(Path.GetDirectoryName(Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public")) ?? @"C:\Users";
            rules = r;
            return r;
        }

        /// <summary>Throws 403 if <paramref name="real"/> (already normalised and link-resolved) is protected for <paramref name="use"/>.</summary>
        void Check(string real, Use use)
        {
            var r = GetRules();
            ApiError Denied() => new ApiError(403, "forbidden", "DevCon doesn't allow this in a protected system or app folder");

            foreach (var d in r.NoAccess)
                if (Under(real, d) || (use == Use.Tree && Under(d, real))) throw Denied();
            if (use == Use.Read) return;

            bool tree = use == Use.Tree;
            foreach (var d in r.NoWrite.Concat(r.ProfileAppData))
                if (Under(real, d) || (tree && Under(d, real))) throw Denied();

            // C:\Users\<anyone>\AppData\... (also profiles created after the rules were built)
            if (r.ProfilesDir != null)
            {
                if (tree && Under(r.ProfilesDir, real)) throw Denied();      // C:\ or C:\Users itself
                if (Under(real, r.ProfilesDir))
                {
                    var rel = Slash(real).Substring(Slash(r.ProfilesDir).Length).TrimEnd('\\');
                    var parts = rel.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts[1].Equals("AppData", StringComparison.OrdinalIgnoreCase)) throw Denied();
                    if (tree && parts.Length == 1) throw Denied();                // a whole profile folder
                }
            }

            // ProgramData: only the configured receive folder (if the owner put it there)
            if (r.ProgramData != null && (Under(real, r.ProgramData) || (tree && Under(r.ProgramData, real))))
            {
                var inbox = Real(store.ReceiveFolder);
                bool inInbox = inbox != null && Under(inbox, r.ProgramData) && Under(real, inbox) && !(tree && Under(inbox, real));
                if (!inInbox) throw Denied();
            }
        }

        /// <summary>For the owner's "Receive folder" choice: refuses DevCon's data, Windows, program and AppData folders.</summary>
        public void CheckReceiveFolder(string path)
        {
            var real = RealPath(Path.GetFullPath(path));
            var r = GetRules();
            foreach (var d in r.NoAccess.Concat(r.NoWrite).Concat(r.ProfileAppData))
                if (Under(real, d)) throw new ApiError(400, "forbidden", "Choose a folder outside Windows, Program Files and DevCon's own folders");
        }

        public object List(string path)
        {
            var full = Resolve(path);
            var dir = new DirectoryInfo(full);
            if (!dir.Exists) throw new ApiError(404, "not_found", "Folder not found");
            var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false, ReturnSpecialDirectories = false };
            var entries = new List<object>();
            foreach (var e in dir.EnumerateFileSystemInfos("*", opts))
            {
                try
                {
                    bool isDir = (e.Attributes & FileAttributes.Directory) != 0;
                    entries.Add(new
                    {
                        name = e.Name,
                        dir = isDir,
                        size = isDir ? 0 : ((FileInfo)e).Length,
                        mtime = new DateTimeOffset(e.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        mime = isDir ? null : Mime.Of(e.Name),
                        hidden = (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 ? true : (bool?)null,
                    });
                }
                catch { }
            }
            return new { path = dir.FullName, parent = dir.Parent?.FullName, entries };
        }

        public FileInfo ExistingFile(string path)
        {
            var fi = new FileInfo(Resolve(path));
            if (!fi.Exists) throw new ApiError(404, "not_found", "File not found");
            return fi;
        }

        /// <summary>Single PUT: streamed to a temp file next to the target, then moved into place.</summary>
        public async Task<object> Put(string path, bool overwrite, Stream body, CancellationToken ct)
        {
            var full = Resolve(path, Use.Write);
            if (Directory.Exists(full)) throw new ApiError(409, "forbidden", "A folder with that name exists");
            if (File.Exists(full) && !overwrite) throw new ApiError(409, "forbidden", "A file with that name already exists");
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            var tmp = full + ".devcon-" + Ids.Token(6) + ".part";
            try
            {
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, true))
                    await body.CopyToAsync(fs, 1 << 16, ct);
                File.Move(tmp, full, overwrite);
            }
            catch { try { File.Delete(tmp); } catch { } throw; }
            return new { path = full, size = new FileInfo(full).Length };
        }

        public object Mkdir(string path)
        {
            var full = Resolve(path, Use.Write);
            Directory.CreateDirectory(full);
            return new { path = full };
        }

        public object Rename(string from, string to)
        {
            var a = Resolve(from, Use.Tree); var b = Resolve(to, Use.Tree);
            if (File.Exists(b) || Directory.Exists(b)) throw new ApiError(409, "forbidden", "The target already exists");
            if (Directory.Exists(a)) Directory.Move(a, b);
            else if (File.Exists(a)) File.Move(a, b);
            else throw new ApiError(404, "not_found", "Not found");
            return new { path = b };
        }

        public object Delete(string path)
        {
            var full = Resolve(path, Use.Tree);
            if (Path.GetPathRoot(full) == full) throw new ApiError(403, "forbidden", "Refusing to delete a drive");
            if (Directory.Exists(full)) Directory.Delete(full, true);
            else if (File.Exists(full)) File.Delete(full);
            else throw new ApiError(404, "not_found", "Not found");
            return new { ok = true };
        }

        // ---------------------------------------------------------------- chunked uploads (> 64 MB)
        public object UploadStart(string path, long size, bool overwrite, string fp)
        {
            Cleanup();
            var full = Resolve(path, Use.Write);
            if (File.Exists(full) && !overwrite) throw new ApiError(409, "forbidden", "A file with that name already exists");
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            var u = new Upload { Uid = Ids.Token(12), Path = full, Size = size, Overwrite = overwrite, Fp = fp, Created = Const.Now };
            u.Tmp = full + ".devcon-" + u.Uid + ".part";
            using (File.Create(u.Tmp)) { }
            uploads[u.Uid] = u;
            return new { uid = u.Uid };
        }

        Upload GetUpload(string uid, string fp)
        {
            if (!uploads.TryGetValue(uid ?? "", out var u) || u.Fp != fp) throw new ApiError(404, "not_found", "Unknown upload");
            return u;
        }

        public async Task<object> UploadChunk(string uid, long offset, Stream body, string fp, CancellationToken ct)
        {
            var u = GetUpload(uid, fp);
            await using var fs = new FileStream(u.Tmp, FileMode.Open, FileAccess.Write, FileShare.Read, 1 << 16, true);
            if (offset < 0 || offset > fs.Length) throw new ApiError(400, "forbidden", $"Bad offset; have {fs.Length}");
            fs.Seek(offset, SeekOrigin.Begin);
            await body.CopyToAsync(fs, 1 << 16, ct);
            return new { received = fs.Position };
        }

        public object UploadDone(string uid, string fp)
        {
            var u = GetUpload(uid, fp);
            var len = new FileInfo(u.Tmp).Length;
            if (u.Size > 0 && len != u.Size) throw new ApiError(409, "busy", $"Incomplete upload ({len} of {u.Size} bytes)");
            File.Move(u.Tmp, u.Path, u.Overwrite);
            uploads.TryRemove(uid, out _);
            return new { path = u.Path, size = len };
        }

        public bool UploadOverwrites(string uid) => uploads.TryGetValue(uid ?? "", out var u) && u.Overwrite;

        void Cleanup()
        {
            foreach (var u in uploads.Values.Where(x => Const.Now - x.Created > 24 * 3600_000).ToList())
            {
                uploads.TryRemove(u.Uid, out _);
                try { File.Delete(u.Tmp); } catch { }
            }
        }
    }

    static class Mime
    {
        static readonly Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".gif"] = "image/gif", [".webp"] = "image/webp",
            [".bmp"] = "image/bmp", [".heic"] = "image/heic", [".svg"] = "image/svg+xml", [".ico"] = "image/x-icon",
            [".mp4"] = "video/mp4", [".mov"] = "video/quicktime", [".mkv"] = "video/x-matroska", [".webm"] = "video/webm", [".avi"] = "video/x-msvideo",
            [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg", [".opus"] = "audio/ogg", [".flac"] = "audio/flac",
            [".pdf"] = "application/pdf", [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv",
            [".json"] = "application/json", [".xml"] = "application/xml", [".html"] = "text/html", [".htm"] = "text/html", [".py"] = "text/x-python",
            [".js"] = "text/javascript", [".css"] = "text/css", [".cs"] = "text/plain", [".ipynb"] = "application/json",
            [".zip"] = "application/zip", [".7z"] = "application/x-7z-compressed", [".rar"] = "application/vnd.rar",
            [".exe"] = "application/x-msdownload", [".msi"] = "application/x-msi", [".apk"] = "application/vnd.android.package-archive",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        };
        public static string Of(string name) => map.TryGetValue(Path.GetExtension(name ?? ""), out var m) ? m : "application/octet-stream";
    }

    /// <summary>JPEG thumbnails: Windows Shell (IShellItemImageFactory, handles images/videos/PDF where a thumbnail handler exists), else System.Drawing.</summary>
    static class Thumbs
    {
        static readonly SemaphoreSlim gate = new SemaphoreSlim(2);
        static readonly HashSet<string> imageExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff" };

        public static async Task<byte[]> Get(string path, int size)
        {
            size = Math.Clamp(size, 32, 1024);
            await gate.WaitAsync();
            try
            {
                var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var t = new Thread(() =>
                {
                    try { tcs.TrySetResult(Shell(path, size) ?? Drawing(path, size)); }
                    catch (Exception e) { tcs.TrySetException(e); }
                }) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                var done = await Task.WhenAny(tcs.Task, Task.Delay(15000));
                return done == tcs.Task ? await tcs.Task : null;
            }
            finally { gate.Release(); }
        }

        static byte[] Shell(string path, int size)
        {
            var iid = typeof(Native.IShellItemImageFactory).GUID;
            if (Native.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory) != 0 || factory == null) return null;
            try
            {
                if (factory.GetImage(new Native.SIZE { cx = size, cy = size }, Native.SIIGBF_THUMBNAILONLY | Native.SIIGBF_BIGGERSIZEOK, out var hbm) != 0 || hbm == IntPtr.Zero)
                    return null;
                try
                {
                    using var bmp = Image.FromHbitmap(hbm);
                    return Jpeg(bmp, size);
                }
                finally { Native.DeleteObject(hbm); }
            }
            catch { return null; }
            finally { Marshal.ReleaseComObject(factory); }
        }

        static byte[] Drawing(string path, int size)
        {
            if (!imageExt.Contains(Path.GetExtension(path))) return null;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var img = Image.FromStream(fs, false, false);
                return Jpeg(img, size);
            }
            catch { return null; }
        }

        static byte[] Jpeg(Image src, int size)
        {
            double scale = Math.Min(1.0, Math.Min((double)size / src.Width, (double)size / src.Height));
            int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
            using var dst = new Bitmap(w, h);
            using (var g = Graphics.FromImage(dst))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, w, h);
            }
            var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ps = new EncoderParameters(1);
            ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
            using var ms = new MemoryStream();
            dst.Save(ms, enc, ps);
            return ms.ToArray();
        }
    }
}
