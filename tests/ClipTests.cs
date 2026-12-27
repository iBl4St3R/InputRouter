// Clipboard sharing over loopback with fake clipboards, then a round trip through a real one (see Isolated).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using InputRouter;

static class ClipTests
{
    sealed class Fake : IClipStore
    {
        public volatile ClipData Now = new ClipData();
        public event Action<ClipData> Changed;
        public void Write(ClipData d) => Now = d;
        public void Copy(ClipData d) { Now = d; Changed(d); }
        public string Text => Now.Blobs.TryGetValue("#13", out var b) ? Encoding.Unicode.GetString(b) : null;
    }
    static ClipData Txt(string s) { var d = new ClipData(); d.Blobs["#13"] = Encoding.Unicode.GetBytes(s); return d; }
    static ClipData Files(params string[] f) => new ClipData { Files = f };
    static string L(string p) => @"\\?\" + p;

    public static void Run(Action<string, bool> check, Func<Func<bool>, int, bool> wait, bool bigFiles)
    {
        int port = bigFiles ? 24996 : 24997;
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string tmp = Path.Combine(Path.GetTempPath(), "irtest-" + Guid.NewGuid().ToString("N").Substring(0, 6)), src = Path.Combine(tmp, "src");
        Directory.CreateDirectory(src);
        Fake a = new Fake(), b = new Fake();
        var pa = new ClipPeer(a, false, Path.Combine(tmp, "a"));
        var pb = new ClipPeer(b, true, Path.Combine(tmp, "b"));
        var notes = new List<string>();
        pa.Notice += s => { lock (notes) notes.Add(s); };
        bool Noted(string s) { lock (notes) return notes.Any(n => n.Contains(s)); }
        const long Gb = 1L << 30;

        new Thread(() => new AgentServer(IPAddress.Loopback, port, key, () => new Sink(), pb).Run()) { IsBackground = true }.Start();
        Thread.Sleep(200);
        var cfg = new Config { Host = "127.0.0.1", Port = port, Key = key };
        var link = new Link(cfg);
        var cl = new ClipLink(link, cfg, pa);
        try
        {
            check("agent announces clipboard", wait(() => link.PeerHasClipboard, 3000));
            string one = Path.Combine(src, "one.txt");
            File.WriteAllText(one, "1");
            if (!bigFiles) {
            a.Copy(Txt("zażółć"));
            check("text goes over", wait(() => b.Text == "zażółć", 5000));
            b.Copy(Txt("back"));
            check("text comes back", wait(() => a.Text == "back", 3000));

            var img = new ClipData(); var px = new byte[33000000]; new Random(1).NextBytes(px); Array.Clear(px, 0, 20000000); img.Blobs["#8"] = px;
            var sw = Stopwatch.StartNew();
            b.Copy(img);
            check("4K picture comes back", wait(() => a.Now.Blobs.TryGetValue("#8", out var g) && g.SequenceEqual(px), 5000));
            Console.WriteLine("      " + sw.ElapsedMilliseconds + " ms");

            // 3000 small files, an empty folder, an empty file, a hidden one, a very long path, a locked file, a duplicate name
            string many = Path.Combine(src, "many"), other = Path.Combine(src, "other");
            for (int i = 0; i < 3000; i++)
            {
                if (i % 100 == 0) Directory.CreateDirectory(Path.Combine(many, "d" + i / 100));
                File.WriteAllText(Path.Combine(many, "d" + i / 100, "ż" + i + ".txt"), "file " + i);
            }
            Directory.CreateDirectory(Path.Combine(many, "empty"));
            File.WriteAllText(Path.Combine(many, "zero"), "");
            File.WriteAllText(Path.Combine(many, "hidden"), "h"); File.SetAttributes(Path.Combine(many, "hidden"), FileAttributes.Hidden | FileAttributes.ReadOnly);
            var deep = Path.Combine(many, new string('x', 120), new string('y', 120), new string('z', 120));
            Directory.CreateDirectory(L(deep)); File.WriteAllText(L(Path.Combine(deep, "deep.txt")), "deep");
            Directory.CreateDirectory(other);
            string two = Path.Combine(other, "one.txt"), locked = Path.Combine(src, "locked.bin");
            File.WriteAllText(two, "2"); File.WriteAllText(locked, "x");
            File.SetLastWriteTimeUtc(one, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));

            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                a.Copy(Files(many, one, two, locked));
                Thread.Sleep(500);
                check("files wait for the switch", b.Now.Files.Length == 0 && !Directory.Exists(Path.Combine(tmp, "b")));
                sw.Restart();
                pa.Focus(true, 10 * Gb);
                check("files arrive", wait(() => b.Now.Files.Length == 3, 60000));
                Console.WriteLine("      3000 files: " + sw.ElapsedMilliseconds + " ms");
                check("locked file is reported", wait(() => Noted("pominięto 1"), 3000));
            }
            var got = b.Now.Files;
            if (got.Length == 3)
            {
                string g0 = got[0];
                check("contents", Enumerable.Range(0, 3000).All(i => File.ReadAllText(Path.Combine(g0, "d" + i / 100, "ż" + i + ".txt")) == "file " + i));
                check("empty folder and file", Directory.Exists(Path.Combine(g0, "empty")) && new FileInfo(Path.Combine(g0, "zero")).Length == 0);
                check("attributes and time", File.GetAttributes(Path.Combine(g0, "hidden")).HasFlag(FileAttributes.Hidden) && File.GetLastWriteTimeUtc(got[1]).Year == 2020);
                check("long path", File.ReadAllText(L(Path.Combine(deep.Replace(many, g0), "deep.txt"))) == "deep");
                check("same names kept apart", File.ReadAllText(got[1]) == "1" && Path.GetFileName(got[2]) == "one (2).txt" && File.ReadAllText(got[2]) == "2");
            }

            return; }

            pa.Focus(true, 10 * Gb);
            string big = Path.Combine(src, "big.bin");
            using (var f = File.Create(big)) { var blk = new byte[1 << 20]; var rnd = new Random(2); for (int i = 0; i < 600; i++) { rnd.NextBytes(blk); f.Write(blk, 0, blk.Length); } }
            var clock = Stopwatch.StartNew();
            a.Copy(Files(big));
            check("600 MB file", wait(() => b.Now.Files.Length == 1 && b.Now.Files[0].EndsWith("big.bin"), 60000) && Same(big, b.Now.Files[0]));
            Console.WriteLine("      " + clock.ElapsedMilliseconds + " ms incl. compare");

            a.Copy(Files(big)); Thread.Sleep(300);
            a.Copy(Txt("newer"));
            check("new copy replaces a running transfer", wait(() => b.Text == "newer", 3000));
            a.Copy(Files(big)); Thread.Sleep(300);
            b.Copy(Txt("theirs"));
            check("copying there cancels receiving", wait(() => a.Text == "theirs", 5000) && b.Text == "theirs");
            Thread.Sleep(1000);
            check("and it stays cancelled", b.Text == "theirs" && a.Text == "theirs");
            a.Copy(Files(big)); Thread.Sleep(300); pa.CancelTransfer(); Thread.Sleep(500);
            check("cancel from the menu", b.Now.Files.Length == 0);
            a.Copy(Files(big)); Thread.Sleep(300); pa.Disconnect();
            check("broken transfer restarts", wait(() => b.Now.Files.Length == 1, 20000) && Same(big, b.Now.Files[0]));
            check("incomplete files are removed", wait(() => Directory.GetDirectories(Path.Combine(tmp, "b")).Length <= 3, 15000));

            pa.Focus(true, 100 << 20);
            a.Copy(Files(big));
            check("size limit", wait(() => Noted("limit"), 3000));
            b.Copy(Files(one)); // controlled computer: waits until we come back
            Thread.Sleep(500);
            check("their files wait too", a.Now.Files.Length == 1 && a.Now.Files[0] == big);
            pa.Focus(false, 10 * Gb);
            check("their files arrive", wait(() => a.Now.Files.Length == 1 && a.Now.Files[0] != big && File.ReadAllText(a.Now.Files[0]) == "1", 5000));
            check("input link survived", link.Connected);
        }
        finally { cl.Dispose(); link.Dispose(); Thread.Sleep(300); try { Clean(new DirectoryInfo(L(tmp))); } catch (IOException e) { Console.WriteLine("cleanup: " + e.Message); } }
    }

    public static void Real(Action<string, bool> check, Func<Func<bool>, int, bool> wait)
    {
        // Runs as STA so the .NET clipboard classes can act as "another program".
        var t = new Thread(() =>
        {
            ClipData seen = null; int events = 0;
            using (var c = new WinClipboard())
                {
                    c.Changed += d => { seen = d; events++; };
                    using (var bmp = new System.Drawing.Bitmap(64, 32))
                    {
                        bmp.SetPixel(3, 4, System.Drawing.Color.Red);
                        for (int i = 0; ; i++) // any program may find the clipboard in use for a moment
                            try { System.Windows.Forms.Clipboard.SetImage(bmp); break; }
                            catch (System.Runtime.InteropServices.ExternalException) when (i < 3) { Thread.Sleep(100); }
                    }
                    check("real: picture noticed", wait(() => seen != null && (seen.Blobs.ContainsKey("#8") || seen.Blobs.ContainsKey("#17")), 3000));
                    var pic = seen; events = 0;
                    c.Write(pic); Thread.Sleep(400);
                    using (var back = (System.Drawing.Bitmap)System.Windows.Forms.Clipboard.GetImage())
                        check("real: picture pasted", back != null && back.Width == 64 && back.Height == 32 && back.GetPixel(3, 4).R == 255);
                    using (var bmp = new System.Drawing.Bitmap(64, 32)) using (var ms = new MemoryStream())
                    {
                        bmp.SetPixel(3, 4, System.Drawing.Color.Red);
                        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        var only = new ClipData(); only.Blobs["PNG"] = ms.ToArray();
                        c.Write(only); Thread.Sleep(200);
                        using (var back = (System.Drawing.Bitmap)System.Windows.Forms.Clipboard.GetImage())
                            check("real: PNG alone can be pasted anywhere", back != null && back.GetPixel(3, 4).G == 0 && back.GetPixel(3, 4).R == 255 && back.GetPixel(6, 4).G == 255);
                    }
                    int[] h = { 40, 4, 1, 1 | 32 << 16, 3, 16, 0, 0, 0, 0 }, mask = { 0xFF0000, 0xFF00, 0xFF };
                    byte[] Dib(params int[] v) => v.SelectMany(BitConverter.GetBytes).ToArray();
                    var good = WinClipboard.PlainDib(Dib(h.Concat(mask).Concat(new[] { 1, 2, 3, 4 }).ToArray()));
                    var twice = WinClipboard.PlainDib(Dib(h.Concat(mask).Concat(mask).Concat(new[] { 1 }).ToArray()));
                    check("colour masks removed, once or twice", good.Length == 56 && good[40] == 1 && good[52] == 4 && twice.Length == 56 && twice[40] == 1 && twice[44] == 0);
                    var self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    c.Write(new ClipData { Files = new[] { self, @"C:\Windows" } }); Thread.Sleep(400);
                    var list = System.Windows.Forms.Clipboard.GetFileDropList();
                    check("real: files pasted", list.Count == 2 && list[0] == self && list[1] == @"C:\Windows");
                    check("real: own writes ignored", events == 0);
                    System.Windows.Forms.Clipboard.SetFileDropList(list);
                    check("real: files noticed", wait(() => seen.Files.Length == 2 && seen.Files[0] == self, 3000));
                    check("real: files read by a separate process", AsSeenByHelper().SequenceEqual(list.Cast<string>()));
                    // Explorer's own "Copy": the contents are produced only when somebody asks this thread for them.
                    seen = null;
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                    shell.NameSpace(Path.GetDirectoryName(self)).ParseName(Path.GetFileName(self)).InvokeVerb("copy");
                    for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 4000 && (seen == null || seen.Files.Length == 0); Thread.Sleep(10))
                        System.Windows.Forms.Application.DoEvents();
                    check("real: Explorer copy noticed", seen != null && seen.Files.Length == 1 && seen.Files[0] == self);
                    // Emptied first and filled a moment later: the empty state must not be reported in between.
                    Thread.Sleep(300); events = 0;
                    Empty(); Thread.Sleep(300);
                    check("real: a moment of emptiness is not reported", events == 0);
                    System.Windows.Forms.Clipboard.SetFileDropList(list);
                    check("real: files after emptiness noticed", wait(() => events == 1 && seen.Files.Length == 2, 3000));
                    Empty();
                    check("real: a lasting emptiness is reported", wait(() => events == 2 && seen.Files.Length == 0 && seen.Blobs.Count == 0, 5000));
                    System.Windows.Forms.Clipboard.SetText("ąę");
                    check("real: text noticed", wait(() => seen.Blobs.TryGetValue("#13", out var x) && Encoding.Unicode.GetString(x).StartsWith("ąę\0"), 3000));
                }
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
    }

    static string[] AsSeenByHelper()
    {
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0x2 | 0x4 | 0x8, out var t)) throw new System.ComponentModel.Win32Exception();
        try { return UserClipboard.Files(t); } finally { Native.CloseHandle(t); }
    }

    // Clipboard.Clear() would leave an object without contents there instead.
    static void Empty() { for (int i = 0; !OpenClipboard(IntPtr.Zero) && i < 50; i++) Thread.Sleep(20); EmptyClipboard(); CloseClipboard(); }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr w);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EmptyClipboard();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool CloseClipboard();

    public static void ActAsUser(Action<string, bool> check)
    {
        var me = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        check("acting as the desktop user", DesktopUser.Run(p =>
        {
            string f = Path.Combine(Path.GetTempPath(), "irtest-user-" + Process.GetCurrentProcess().Id);
            File.WriteAllText(f, "x"); File.Delete(f);
            using (var i = System.Security.Principal.WindowsIdentity.GetCurrent())
                return p == me && i.ImpersonationLevel == System.Security.Principal.TokenImpersonationLevel.Impersonation;
        }, always: true));
    }

    public static void OldVersions(Action<string, bool> check, Func<Func<bool>, int, bool> wait)
    {
        const int port = 24995;
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        new Thread(() => new AgentServer(IPAddress.Loopback, port, key, () => new Sink()).Run()) { IsBackground = true }.Start();
        Thread.Sleep(200);
        var bad = new Link(new Config { Host = "127.0.0.1", Port = port, Key = new byte[32] });
        check("wrong key rejected", wait(() => bad.Status.Contains("klucz"), 3000) && !bad.Connected);
        bad.Dispose();
        var cfg = new Config { Host = "127.0.0.1", Port = port, Key = key };
        var link = new Link(cfg);
        int drops = 0; link.Changed += () => { if (!link.Connected) drops++; };
        var clip = new ClipLink(link, cfg, new ClipPeer(new Fake(), false, Path.GetTempPath() + "irtest-none"));
        check("connects to an agent without clipboard", wait(() => link.Connected, 3000));
        Thread.Sleep(6000);
        check("and the input link stays undisturbed", link.Connected && !link.PeerHasClipboard && drops == 0);
        clip.Dispose(); link.Dispose();
        using (var tcp = new System.Net.Sockets.TcpClient("127.0.0.1", port))
        using (var ch = new SecureChannel(tcp, key, server: false))
        {
            ch.Send(Msg.Ping()); // what an old controller says first
            check("old controller is served", ch.Receive()[0] == Msg.TPing);
        }
    }

    static bool Same(string x, string y)
    {
        using (var h = System.Security.Cryptography.SHA256.Create()) using (var f = File.OpenRead(x)) using (var g = File.OpenRead(y))
            return h.ComputeHash(f).SequenceEqual(h.ComputeHash(g));
    }
    static void Clean(DirectoryInfo d)
    {
        foreach (var i in d.GetFileSystemInfos()) { i.Attributes = FileAttributes.Normal; if (i is DirectoryInfo s) Clean(s); else i.Delete(); }
        d.Delete();
    }
    sealed class Sink : IInputSink { public void Prepare() { } public void Handle(byte t, int a, int b, byte f) { } public void Dispose() { } }
}
