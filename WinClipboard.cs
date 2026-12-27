using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace InputRouter
{
    /// <summary>A snapshot of the clipboard. Nothing in it means the clipboard was emptied.</summary>
    sealed class ClipData
    {
        public readonly Dictionary<string, byte[]> Blobs = new Dictionary<string, byte[]>(); // format name -> contents
        public string[] Files = new string[0]; // full paths
    }

    interface IClipStore
    {
        /// <summary>Someone else changed the clipboard; null when it holds nothing we can carry over.</summary>
        event Action<ClipData> Changed;
        void Write(ClipData d);
    }

    /// <summary>The Windows clipboard, owned by a hidden window on its own thread.</summary>
    sealed class WinClipboard : IClipStore, IDisposable
    {
        const string Text = "#13", Dib = "#8", DibV5 = "#17", Png = "PNG";
        const uint CF_BITMAP = 2, CF_HDROP = 15;
        const long MaxBlob = 512L << 20;
        static readonly string[] TextFormats = { Text, "HTML Format", "Rich Text Format" };
        // Password managers set these to stay out of the clipboard history; keep that true on the other side.
        static readonly string[] PrivacyFormats = { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" };
        static readonly uint Marker = RegisterClipboardFormat("InputRouter.Clipboard");
        static readonly uint DropEffect = RegisterClipboardFormat("Preferred DropEffect");

        sealed class Window : NativeWindow
        {
            public Action Update;
            public Window() { CreateHandle(new CreateParams { Parent = (IntPtr)(-3) /* HWND_MESSAGE */ }); }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x31D /* WM_CLIPBOARDUPDATE */) Update?.Invoke();
                base.WndProc(ref m);
            }
        }

        Window _wnd;
        Control _ctl;
        public event Action<ClipData> Changed;

        public WinClipboard()
        {
            var ready = new ManualResetEvent(false);
            Exception fail = null;
            var t = new Thread(() =>
            {
                try
                {
                    _ctl = new Control();
                    var _ = _ctl.Handle;
                    _wnd = new Window();
                    // Programs often fill the clipboard in several steps; wait for them to finish.
                    var settle = new System.Windows.Forms.Timer { Interval = 80 };
                    int tries = 0;
                    void Restart() { settle.Stop(); tries = 0; settle.Interval = 80; settle.Start(); }
                    // An empty clipboard may be filled later without another notification.
                    var refill = new System.Windows.Forms.Timer { Interval = 500 };
                    refill.Tick += (s, e) => { if (CountClipboardFormats() > 0) { refill.Stop(); Restart(); } };
                    settle.Tick += (s, e) =>
                    {
                        settle.Stop();
                        if (OnChanged(++tries, last: tries >= 6) || tries >= 6)
                        {
                            if (CountClipboardFormats() == 0) refill.Start();
                            return;
                        }
                        settle.Interval = 400;
                        settle.Start();
                    };
                    _wnd.Update = () => { refill.Stop(); Restart(); };
                    if (!AddClipboardFormatListener(_wnd.Handle)) throw new System.ComponentModel.Win32Exception();
                }
                catch (Exception e) { fail = e; ready.Set(); return; }
                ready.Set();
                Application.Run();
            }) { IsBackground = true, Name = "clipboard" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.WaitOne();
            if (fail != null) throw fail;
        }

        /// <summary>Returns false when there is something to read but it could not be read yet.</summary>
        bool OnChanged(int attempt, bool last)
        {
            try
            {
                if (GetClipboardOwner() == _wnd.Handle || IsClipboardFormatAvailable(Marker)) return true; // our own doing
                var d = Read();
                bool empty = d != null && d.Files.Length == 0 && d.Blobs.Count == 0;
                if (empty && (attempt == 1 || last))
                {
                    d.Files = UserClipboard.Files();
                    empty = d.Files.Length == 0;
                }
                bool retry = !last && (empty || d == null && (TextFormats.Any(f => IsClipboardFormatAvailable(Id(f))) || HasPicture() || IsClipboardFormatAvailable(CF_HDROP)));
                // Only names and sizes, never the contents.
                if (!retry || attempt == 1)
                    Log.Write("clipboard: " + (d == null ? "nothing usable" : empty ? "empty" : d.Files.Length + " files " + string.Join(", ", d.Blobs.Select(b => b.Key + "=" + b.Value.Length)))
                        + " (from " + OwnerName() + ", attempt " + attempt + ", formats now: " + CountClipboardFormats() + (retry ? ", trying again)" : ")"));
                if (retry) return false;
                Changed?.Invoke(d);
            }
            catch (Exception e)
            {
                Log.Write("clipboard read: " + e.Message);
                return false;
            }
            return true;
        }

        /// <summary>The program that filled the clipboard; for the log.</summary>
        static string OwnerName()
        {
            GetWindowThreadProcessId(GetClipboardOwner(), out int pid);
            if (pid == 0) return "nobody";
            try { using (var p = Process.GetProcessById(pid)) return p.ProcessName; }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) { return "a closed program"; }
        }

        static bool HasPicture() => new[] { CF_BITMAP, Id(Dib), Id(DibV5), Id(Png) }.Any(IsClipboardFormatAvailable);

        void Open()
        {
            for (int i = 0; !OpenClipboard(_wnd.Handle); i++)
            {
                if (i == 50) throw new IOException("schowek jest zajęty przez inny program");
                Thread.Sleep(30);
            }
        }

        static uint Id(string name) => name[0] == '#' ? uint.Parse(name.Substring(1)) : RegisterClipboardFormat(name);

        ClipData Read()
        {
            var d = new ClipData();
            Open();
            try
            {
                if (CountClipboardFormats() == 0) return d;
                void Take(string name)
                {
                    uint id = Id(name);
                    if (!IsClipboardFormatAvailable(id)) return;
                    var b = GetBytes(id);
                    if (b != null) d.Blobs[name] = name == Dib ? PlainDib(b) : b;
                }
                foreach (var f in TextFormats) Take(f);
                if (!d.Blobs.ContainsKey(Text)) // Office offers a picture of every copied text; skip those
                {
                    Take(Png);
                    // The first one listed is the original, the others are converted by Windows - which now and
                    // then writes the colour masks twice and so shifts the picture. Always start from the original.
                    for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
                    {
                        if (f == CF_BITMAP)
                        {
                            var b = BitmapToDib(GetClipboardData(CF_BITMAP));
                            if (b != null) d.Blobs[Dib] = b;
                            else Log.Write("clipboard: the bitmap is unreadable, trying other formats");
                        }
                        else if (f == 8 || f == 17) Take(f == 8 ? Dib : DibV5);
                        else continue;
                        break;
                    }
                    if (!HasDib(d) && !d.Blobs.ContainsKey(Png)) { Take(Dib); if (!HasDib(d)) Take(DibV5); }
                }
                if (IsClipboardFormatAvailable(CF_HDROP)) d.Files = ParseDrop(GetBytes(CF_HDROP));
                if (d.Blobs.Count == 0 && d.Files.Length == 0) return null;
                foreach (var f in PrivacyFormats)
                    if (IsClipboardFormatAvailable(Id(f))) d.Blobs[f] = GetBytes(Id(f)) ?? new byte[4];
                return d;
            }
            finally { CloseClipboard(); }
        }

        static bool HasDib(ClipData d) => d.Blobs.ContainsKey(Dib) || d.Blobs.ContainsKey(DibV5);

        /// <summary>Many programs cannot paste PNG, so there must always be a plain picture next to it.</summary>
        static byte[] PngToDib(byte[] png)
        {
            using (var bmp = new System.Drawing.Bitmap(new MemoryStream(png)))
            {
                var h = bmp.GetHbitmap(System.Drawing.Color.White);
                try { return BitmapToDib(h); }
                finally { DeleteObject(h); }
            }
        }

        public void Write(ClipData d)
        {
            Exception fail = null;
            if (!HasDib(d) && d.Blobs.TryGetValue(Png, out var png))
                try { var b = PngToDib(png); if (b != null) d.Blobs[Dib] = b; }
                catch (Exception e) { Log.Write("clipboard: bad PNG: " + e.Message); }
            _ctl.Invoke((Action)(() =>
            {
                try
                {
                    Open();
                    try
                    {
                        if (!EmptyClipboard()) throw new System.ComponentModel.Win32Exception();
                        SetBytes(Marker, new byte[4]);
                        foreach (var b in d.Blobs)
                            if (b.Key == Dib || b.Key == DibV5 || b.Key == Png || TextFormats.Contains(b.Key) || PrivacyFormats.Contains(b.Key))
                                SetBytes(Id(b.Key), b.Value);
                        if (d.Files.Length > 0)
                        {
                            SetBytes(CF_HDROP, MakeDrop(d.Files));
                            SetBytes(DropEffect, BitConverter.GetBytes(1)); // copy
                        }
                    }
                    finally { CloseClipboard(); }
                }
                catch (Exception e) { fail = e; }
            }));
            if (fail != null) throw fail;
        }

        /// <summary>
        /// Screenshots usually come as 32-bit pictures with 12 bytes of (standard) colour masks after the header.
        /// Windows misreads those as pixels when it converts such data back to a bitmap, shifting the picture.
        /// </summary>
        internal static byte[] PlainDib(byte[] b)
        {
            int I(int at) => BitConverter.ToInt32(b, at);
            if (b.Length < 52 || I(0) != 40 || BitConverter.ToInt16(b, 14) != 32 || I(16) != 3 /* BI_BITFIELDS */
                || I(40) != 0xFF0000 || I(44) != 0xFF00 || I(48) != 0xFF) return b;
            var r = new byte[b.Length - 12];
            Buffer.BlockCopy(b, 0, r, 0, 40);
            r[16] = 0; // BI_RGB
            // Masks written twice (see Read): skip both; the three pixels Windows cut off stay black.
            int from = b.Length >= 64 && I(52) == 0xFF0000 && I(56) == 0xFF00 && I(60) == 0xFF ? 64 : 52;
            Buffer.BlockCopy(b, from, r, 40, b.Length - from);
            return r;
        }

        static byte[] BitmapToDib(IntPtr bmp)
        {
            var info = new BITMAP();
            if (bmp == IntPtr.Zero || GetObject(bmp, Marshal.SizeOf(info), ref info) == 0) return null;
            long size = 4L * info.width * info.height;
            if (size <= 0 || size > MaxBlob) return null;
            var head = new byte[40]; // BITMAPINFOHEADER: 32-bit, BI_RGB, bottom-up
            BitConverter.GetBytes(40).CopyTo(head, 0);
            BitConverter.GetBytes(info.width).CopyTo(head, 4);
            BitConverter.GetBytes(info.height).CopyTo(head, 8);
            head[12] = 1; head[14] = 32;
            BitConverter.GetBytes((int)size).CopyTo(head, 20);
            var bits = new byte[size];
            var dc = GetDC(IntPtr.Zero);
            try { if (GetDIBits(dc, bmp, 0, (uint)info.height, bits, head, 0) != info.height) return null; }
            finally { ReleaseDC(IntPtr.Zero, dc); }
            var r = new byte[40 + size];
            Buffer.BlockCopy(head, 0, r, 0, 40);
            Buffer.BlockCopy(bits, 0, r, 40, bits.Length);
            return r;
        }

        static byte[] GetBytes(uint format)
        {
            var h = GetClipboardData(format);
            if (h == IntPtr.Zero) return null;
            long size = (long)GlobalSize(h);
            if (size == 0 || size > MaxBlob) return null;
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try { var b = new byte[size]; Marshal.Copy(p, b, 0, b.Length); return b; }
            finally { GlobalUnlock(h); }
        }

        static void SetBytes(uint format, byte[] b)
        {
            var h = GlobalAlloc(2 /* GMEM_MOVEABLE */, (UIntPtr)(uint)Math.Max(1, b.Length));
            if (h == IntPtr.Zero) throw new OutOfMemoryException();
            Marshal.Copy(b, 0, GlobalLock(h), b.Length);
            GlobalUnlock(h);
            if (SetClipboardData(format, h) != IntPtr.Zero) return; // now owned by the system
            var e = new System.ComponentModel.Win32Exception();
            GlobalFree(h);
            throw e;
        }

        /// <summary>Files on the clipboard as this very process sees it.</summary>
        internal static string[] ReadFiles()
        {
            for (int i = 0; !OpenClipboard(IntPtr.Zero); i++)
            {
                if (i == 50) throw new IOException("the clipboard is in use");
                Thread.Sleep(30);
            }
            try { return IsClipboardFormatAvailable(CF_HDROP) ? ParseDrop(GetBytes(CF_HDROP)) : new string[0]; }
            finally { CloseClipboard(); }
        }

        // DROPFILES: offset of the list, point, flag, "is unicode"; then zero-terminated paths and one more zero.
        internal static byte[] MakeDrop(string[] files) =>
            new[] { 20, 0, 0, 0, 1 }.SelectMany(BitConverter.GetBytes)
                .Concat(Encoding.Unicode.GetBytes(string.Join("\0", files) + "\0\0")).ToArray();

        internal static string[] ParseDrop(byte[] b)
        {
            if (b == null || b.Length < 20) return new string[0];
            int at = BitConverter.ToInt32(b, 0);
            if (at < 0 || at > b.Length) return new string[0];
            var s = (BitConverter.ToInt32(b, 16) != 0 ? Encoding.Unicode : Encoding.Default).GetString(b, at, b.Length - at);
            int end = s.IndexOf("\0\0", StringComparison.Ordinal);
            return (end < 0 ? s : s.Substring(0, end)).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public void Dispose()
        {
            try { _ctl.Invoke((Action)(() => { RemoveClipboardFormatListener(_wnd.Handle); _wnd.DestroyHandle(); Application.ExitThread(); })); }
            catch (InvalidOperationException) { }
        }

        [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int type, width, height, stride; public ushort planes, bpp; public IntPtr bits; }
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern int GetObject(IntPtr h, int size, ref BITMAP b);
        [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, [Out] byte[] bits, [In, Out] byte[] info, uint usage);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr w);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr w, IntPtr dc);
        [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr w);
        [DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(IntPtr w);
        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr w);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern bool EmptyClipboard();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out int pid);
        [DllImport("user32.dll")] static extern int CountClipboardFormats();
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint f);
        [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint f);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint f);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint f, IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);
    }

    /// <summary>
    /// The agent runs as SYSTEM, and on some computers files copied in Explorer look to it like an empty
    /// clipboard. A short-lived copy of this program, started as the person at the screen, can see them.
    /// </summary>
    static class UserClipboard
    {
        public const string Argument = "--read-clipboard";
        const int Timeout = 5000;

        public static string[] Files()
        {
            using (var me = WindowsIdentity.GetCurrent()) if (!me.IsSystem) return new string[0];
            var token = DesktopUser.ShellToken();
            if (token == IntPtr.Zero) return new string[0]; // nobody logged in
            try
            {
                var f = Files(token);
                Log.Write("clipboard: read as the user: " + f.Length + " files");
                return f;
            }
            catch (Exception e) { Log.Write("clipboard: reading as the user failed: " + e.Message); return new string[0]; }
            finally { Native.CloseHandle(token); }
        }

        internal static string[] Files(IntPtr token)
        {
            string name = "InputRouter-" + Guid.NewGuid().ToString("N");
            var access = new PipeSecurity();
            using (var me = WindowsIdentity.GetCurrent()) access.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            using (var user = new WindowsIdentity(token)) access.AddAccessRule(new PipeAccessRule(user.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            // A pipe opened by name, because inherited handles would also hand our connections to that process.
            using (var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, access))
            {
                IntPtr primary = IntPtr.Zero;
                var pi = new Native.PROCESS_INFORMATION();
                try
                {
                    if (!Native.DuplicateTokenEx(token, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2, 1, out primary)) throw new System.ComponentModel.Win32Exception();
                    var si = new Native.STARTUPINFO();
                    si.cb = Marshal.SizeOf(si);
                    var cmd = new StringBuilder("\"" + Setup.SelfPath + "\" " + Argument + " " + name);
                    if (!Native.CreateProcessAsUser(primary, Setup.SelfPath, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000000 /* no window */, IntPtr.Zero,
                        Path.GetDirectoryName(Setup.SelfPath), ref si, out pi)) throw new System.ComponentModel.Win32Exception();
                    var reading = Task.Run(async () =>
                    {
                        await pipe.WaitForConnectionAsync();
                        using (var r = new StreamReader(pipe, Encoding.UTF8)) return await r.ReadToEndAsync();
                    });
                    if (!reading.Wait(Timeout)) throw new TimeoutException("no answer");
                    var lines = reading.Result.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0 || lines[0] != "ok") throw new IOException(lines.Length == 0 ? "no answer" : lines[0]);
                    return lines.Skip(1).ToArray();
                }
                finally
                {
                    if (pi.process != IntPtr.Zero) { TerminateProcess(pi.process, 0); Native.CloseHandle(pi.process); Native.CloseHandle(pi.thread); }
                    if (primary != IntPtr.Zero) Native.CloseHandle(primary);
                }
            }
        }

        /// <summary>The other end: runs as the user and answers with "ok" and one path per line, or an error.</summary>
        public static int Answer(string pipeName)
        {
            string s;
            try { s = "ok\n" + string.Join("\n", WinClipboard.ReadFiles()); }
            catch (Exception e) { s = e.Message; }
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
            {
                pipe.Connect(Timeout);
                var b = new UTF8Encoding(false).GetBytes(s);
                pipe.Write(b, 0, b.Length);
                pipe.WaitForPipeDrain();
            }
            return 0;
        }

        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, int code);
    }

    /// <summary>
    /// Both programs run with more rights than the person at the screen (the agent even as SYSTEM).
    /// Files are read and written as that person, so the clipboard cannot be used to reach protected
    /// files, and their mapped network drives work.
    /// </summary>
    static class DesktopUser
    {
        public static T Run<T>(Func<string, T> withLocalAppData, bool always = false)
        {
            var own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Setup.IsAdmin && !always) return withLocalAppData(own);
            bool system;
            using (var me = WindowsIdentity.GetCurrent()) system = me.IsSystem;

            IntPtr token = IntPtr.Zero;
            try
            {
                token = ShellToken();
                if (token == IntPtr.Zero)
                {
                    if (system) throw new IOException("nikt nie jest tam zalogowany");
                    return withLocalAppData(own);
                }
                var folder = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"); // LocalAppData
                int hr = SHGetKnownFolderPath(ref folder, 0, token, out var p);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                string path = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
                using (var id = new WindowsIdentity(token))
                using (id.Impersonate())
                    return withLocalAppData(path);
            }
            finally { if (token != IntPtr.Zero) Native.CloseHandle(token); }
        }

        /// <summary>Token of the person at the screen, zero if nobody is logged in. The caller closes it.</summary>
        internal static IntPtr ShellToken()
        {
            IntPtr token = IntPtr.Zero;
            GetWindowThreadProcessId(GetShellWindow(), out int pid);
            if (pid != 0)
                try
                {
                    using (var shell = Process.GetProcessById(pid))
                        Native.OpenProcessToken(shell.Handle, 0x2 | 0x4 | 0x8, out token);
                }
                catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception) { }
            return token;
        }

        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out int pid);
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
    }
}
