using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace InputRouter
{
    /// <summary>
    /// One end of the shared clipboard; both computers run the same code. It has its own connection, so
    /// large files never delay the mouse. Text and pictures are sent at once, files only when
    /// the other computer is being controlled - copying files for local use costs nothing.
    /// </summary>
    sealed class ClipPeer
    {
        // First byte of every frame.
        const byte FPing = 0, FBegin = 1, FData = 2, FEnd = 3, FAbort = 4, FCancel = 5, FFocus = 6, FNote = 7;
        const int Chunk = 128 * 1024;
        static readonly TimeSpan KeepStaged = TimeSpan.FromHours(1);

        sealed class ChannelException : Exception { public ChannelException(Exception e) : base(e.Message, e) { } }
        sealed class StoppedException : Exception { }

        readonly IClipStore _store;
        readonly bool _agent;
        readonly string _root; // tests only
        readonly object _lock = new object(), _running = new object(), _ctlSend = new object();
        readonly Queue<byte[]> _ctl = new Queue<byte[]>();
        readonly Dictionary<string, DateTime> _left = new Dictionary<string, DateTime>(); // staged files -> when they left the clipboard
        ClipData _pending;
        string _staged;
        SecureChannel _ch;
        int _gen, _refusedId, _lastId;
        bool _peerActive;
        long _maxBytes = 10L << 30;

        /// <summary>Text for the user; on the agent it travels to the controller.</summary>
        public event Action<string> Notice;
        /// <summary>Current file transfer, null when finished.</summary>
        public event Action<string> Progress;

        public ClipPeer(IClipStore store, bool agent, string stagingRoot = null)
        {
            _store = store;
            _agent = agent;
            _root = stagingRoot;
            store.Changed += OnLocalChange;
        }

        void OnLocalChange(ClipData d)
        {
            lock (_lock)
            {
                _gen++; // stops whatever is being transferred: it is out of date now
                _pending = d;
                Unstage();
                Monitor.PulseAll(_lock);
            }
        }

        void Unstage() { if (_staged != null) { _left[_staged] = DateTime.UtcNow; _staged = null; } }

        /// <summary>Controller only: which computer is in use and how much may be copied.</summary>
        public void Focus(bool remote, long maxBytes)
        {
            lock (_lock)
            {
                _peerActive = remote;
                _maxBytes = maxBytes;
                if (_ch != null) QueueFocus();
                Monitor.PulseAll(_lock);
            }
        }

        void QueueFocus() => Control(FFocus, new[] { (byte)(_peerActive ? 0 : 1) }.Concat(BitConverter.GetBytes(_maxBytes)).ToArray());

        public void CancelTransfer() { lock (_lock) { _gen++; _pending = null; Monitor.PulseAll(_lock); } }

        public void Disconnect() { lock (_lock) _ch?.Dispose(); }

        // ---------- Connection ----------

        /// <summary>Serves one connection until it breaks. A newer connection replaces the old one.</summary>
        public void Run(SecureChannel ch)
        {
            Disconnect();
            lock (_running)
            {
                lock (_lock) { _ch = ch; _ctl.Clear(); if (!_agent) QueueFocus(); }
                ch.SetTimeout(30000);
                var threads = new[] { new Thread(() => Guard(ch, SendLoop)), new Thread(() => Guard(ch, ControlLoop)) };
                foreach (var t in threads) { t.IsBackground = true; t.Start(); }
                try
                {
                    while (true)
                    {
                        var f = ReceiveFrame(ch);
                        if (f[0] == FBegin) ReceiveItem(ch, f);
                    }
                }
                finally
                {
                    ch.Dispose();
                    lock (_lock) { _ch = null; Monitor.PulseAll(_lock); }
                    foreach (var t in threads) t.Join();
                    Progress?.Invoke(null);
                }
            }
        }

        static void Guard(SecureChannel ch, Action<SecureChannel> loop)
        {
            try { loop(ch); }
            catch (Exception e)
            {
                if (!(e is ChannelException)) Log.Write("clipboard: " + e);
                ch.Dispose();
            }
        }

        static void SendFrame(SecureChannel ch, byte[] f) { try { ch.Send(f); } catch (Exception e) { throw new ChannelException(e); } }

        void Control(byte type, byte[] body) { lock (_lock) { _ctl.Enqueue(new[] { type }.Concat(body).ToArray()); Monitor.PulseAll(_lock); } }

        void FlushControl(SecureChannel ch)
        {
            lock (_ctlSend) // keeps them in order
                while (true)
                {
                    byte[] f;
                    lock (_lock) { if (_ctl.Count == 0) return; f = _ctl.Dequeue(); }
                    SendFrame(ch, f);
                }
        }

        void ControlLoop(SecureChannel ch)
        {
            while (true)
            {
                lock (_lock)
                {
                    if (_ch != ch) return;
                    if (_ctl.Count == 0) Monitor.Wait(_lock, 5000);
                    if (_ch != ch) return;
                    if (_ctl.Count == 0) _ctl.Enqueue(new[] { FPing });
                }
                FlushControl(ch);
                CleanStaging();
            }
        }

        /// <summary>Handles control frames on the way and returns the first one that belongs to a transfer.</summary>
        byte[] ReceiveFrame(SecureChannel ch)
        {
            while (true)
            {
                byte[] f;
                try { f = ch.Receive(); } catch (Exception e) { throw new ChannelException(e); }
                switch (f[0])
                {
                    case FBegin: case FData: case FEnd: case FAbort: return f;
                    case FNote: Notice?.Invoke(Encoding.UTF8.GetString(f, 1, f.Length - 1)); break;
                    case FCancel:
                        Volatile.Write(ref _refusedId, BitConverter.ToInt32(f, 1)); // must not touch _gen: that would stop receiving too
                        break;
                    case FFocus:
                        lock (_lock) { _peerActive = f[1] != 0; _maxBytes = BitConverter.ToInt64(f, 2); Monitor.PulseAll(_lock); }
                        break;
                }
            }
        }

        void Notify(string s)
        {
            if (_agent) { Log.Write("clipboard: " + s); Control(FNote, Encoding.UTF8.GetBytes(s)); }
            else Notice?.Invoke(s);
        }

        void CheckCurrent(int gen) { if (Volatile.Read(ref _gen) != gen) throw new StoppedException(); }

        // ---------- Sending ----------

        void SendLoop(SecureChannel ch)
        {
            while (true)
            {
                ClipData item; int gen;
                lock (_lock)
                {
                    while (_ch == ch && (_pending == null || (_pending.Files.Length > 0 && !_peerActive))) Monitor.Wait(_lock);
                    if (_ch != ch) return;
                    item = _pending;
                    gen = _gen;
                }
                try
                {
                    if (item.Files.Length == 0) SendItem(ch, item, gen, new List<Entry>(), 0);
                    else AsUser(_ => { int skipped = 0; var list = Scan(item.Files, gen, ref skipped); SendItem(ch, item, gen, list, skipped); return 0; });
                }
                catch (StoppedException) { }
                catch (Exception e) when (!(e is ChannelException)) { Notify("Nie udało się wysłać schowka: " + e.Message); }
                finally { Progress?.Invoke(null); }
                // Reached only while connected: after a lost connection the item is sent again.
                lock (_lock) if (_gen == gen) _pending = null;
            }
        }

        sealed class Entry { public string Path, Rel; public bool Dir; public long Size, Time; public int Attr; }

        List<Entry> Scan(string[] files, int gen, ref int skipped)
        {
            var list = new List<Entry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = new List<Entry>();
            foreach (var f in files)
            {
                // "D:\" has no name of its own; the same name may come from two folders (search results).
                string clean = f.TrimEnd('\\'), name = Path.GetFileName(clean), ext = Path.GetExtension(name);
                if (name == "" || name.EndsWith(":")) name = clean.Trim(':', '\\');
                string unique = name;
                for (int i = 2; !names.Add(unique); i++) unique = name.Substring(0, name.Length - ext.Length) + " (" + i + ")" + ext;
                roots.Add(new Entry { Path = Long(f), Rel = unique });
            }
            roots.Reverse();
            var todo = new Stack<Entry>(roots);
            while (todo.Count > 0)
            {
                CheckCurrent(gen);
                var e = todo.Pop();
                try
                {
                    var info = new FileInfo(e.Path);
                    e.Attr = (int)info.Attributes;
                    if (e.Attr == -1) { skipped++; continue; }
                    e.Dir = (info.Attributes & FileAttributes.Directory) != 0;
                    if (!e.Dir) { e.Size = info.Length; e.Time = info.LastWriteTimeUtc.Ticks; }
                    list.Add(e);
                    if (!e.Dir) continue;
                    foreach (var c in new DirectoryInfo(e.Path).GetFileSystemInfos())
                    {
                        // Links to folders can lead round in circles.
                        if ((c.Attributes & FileAttributes.Directory) != 0 && (c.Attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        todo.Push(new Entry { Path = Path.Combine(e.Path, c.Name), Rel = e.Rel + "\\" + c.Name });
                    }
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { skipped++; }
            }
            return list;
        }

        void SendItem(SecureChannel ch, ClipData item, int gen, List<Entry> list, int skipped)
        {
            if (item.Files.Length > 0 && list.Count == 0) throw new IOException("plików nie da się odczytać");
            long total = list.Sum(e => e.Size), max;
            lock (_lock) max = _maxBytes;
            if (total > max)
            {
                Notify("Skopiowane pliki mają " + Size(total) + ", a limit to " + Size(max) + ". Można go zmienić w opcjach.");
                return;
            }

            int id;
            lock (_lock) { CheckCurrent(gen); id = ++_lastId; }
            var clock = Stopwatch.StartNew();
            try
            {
                SendFrame(ch, new[] { FBegin }.Concat(BitConverter.GetBytes(id)).Concat(BitConverter.GetBytes(total)).Concat(BitConverter.GetBytes(list.Count)).ToArray());
                var progress = new Meter(this, "Wysyłanie plików", total);
                var chunks = new ChunkStream(this, ch, gen, id);
                var w = new BinaryWriter(chunks, Encoding.UTF8);
                w.Write(item.Blobs.Count);
                foreach (var b in item.Blobs)
                {
                    var packed = new MemoryStream();
                    using (var z = new DeflateStream(packed, CompressionLevel.Fastest, true)) z.Write(b.Value, 0, b.Value.Length);
                    w.Write(b.Key); w.Write(b.Value.Length); w.Write((int)packed.Length);
                    w.Write(packed.GetBuffer(), 0, (int)packed.Length);
                }
                var buf = new byte[Chunk];
                foreach (var e in list)
                {
                    w.Write(e.Rel); w.Write(e.Dir); w.Write(e.Time); w.Write(e.Attr);
                    if (!e.Dir && !SendFile(w, e.Path, buf, progress)) skipped++;
                }
                w.Flush();
                chunks.Finish();
                SendFrame(ch, new[] { FEnd });
            }
            catch (StoppedException) { SendFrame(ch, new[] { FAbort }); throw; }
            if (list.Count > 0) Finished(clock, skipped);
        }

        /// <summary>Contents go as length-prefixed pieces ending with 0, or -1 if the file turned out unreadable.</summary>
        static bool SendFile(BinaryWriter w, string path, byte[] buf, Meter progress)
        {
            FileStream s = null;
            try
            {
                while (true)
                {
                    int n;
                    try
                    {
                        if (s == null) s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                        n = s.Read(buf, 0, buf.Length);
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { w.Write(-1); return false; }
                    w.Write(n);
                    if (n == 0) return true;
                    w.Write(buf, 0, n);
                    progress.Add(n);
                }
            }
            finally { s?.Dispose(); }
        }

        void Finished(Stopwatch clock, int skipped)
        {
            if (skipped > 0) Notify("Pliki gotowe do wklejenia, ale pominięto " + skipped + " (brak dostępu lub zajęte).");
            else if (clock.ElapsedMilliseconds > 2000 && !_agent) Notify("Pliki gotowe do wklejenia.");
        }

        // ---------- Receiving ----------

        void ReceiveItem(SecureChannel ch, byte[] begin)
        {
            int id = BitConverter.ToInt32(begin, 1), count = BitConverter.ToInt32(begin, 13), gen;
            long total = BitConverter.ToInt64(begin, 5);
            lock (_lock) gen = _gen;
            var clock = Stopwatch.StartNew();
            var pull = new PullStream(this, ch, gen);
            string dir = null;
            bool kept = false;
            try
            {
                var d = new ClipData();
                var r = new BinaryReader(pull, Encoding.UTF8);
                if (count > 0) _store.Write(new ClipData()); // so that nothing old gets pasted in the meantime
                for (int n = r.ReadInt32(); n > 0; n--)
                {
                    var name = r.ReadString();
                    var data = new byte[r.ReadInt32()];
                    using (var z = new DeflateStream(new MemoryStream(ReadExact(r, r.ReadInt32())), CompressionMode.Decompress))
                        for (int got = 0, k; got < data.Length; got += k)
                            if ((k = z.Read(data, got, data.Length - got)) == 0) throw new InvalidDataException("uszkodzone dane");
                    d.Blobs[name] = data;
                }
                if (count > 0)
                    AsUser(root =>
                    {
                        Directory.CreateDirectory(root);
                        if (new DriveInfo(Path.GetPathRoot(root)).AvailableFreeSpace < total + (500L << 20))
                            throw new IOException("za mało miejsca na dysku (potrzeba " + Size(total) + ")");
                        dir = Path.Combine(root, Guid.NewGuid().ToString("N").Substring(0, 8));
                        Directory.CreateDirectory(dir);
                        d.Files = ReceiveFiles(r, dir, count, new Meter(this, "Odbieranie plików", total));
                        return 0;
                    });
                pull.ToEnd();
                lock (_lock)
                {
                    CheckCurrent(gen);
                    // From here on this clipboard mirrors the other one.
                    _gen++;
                    _pending = null;
                    Unstage();
                    _staged = dir;
                    kept = true;
                }
                _store.Write(d);
                if (count > 0 && d.Files.Length > 0) Finished(clock, 0);
            }
            catch (Exception e) when (!(e is ChannelException))
            {
                if (!pull.Ended)
                {
                    Control(FCancel, BitConverter.GetBytes(id));
                    pull.Drain();
                }
                if (!(e is StoppedException)) Notify("Nie udało się odebrać schowka: " + e.Message);
            }
            finally
            {
                if (dir != null && !kept) lock (_lock) _left[dir] = DateTime.MinValue; // incomplete: remove at once
                Progress?.Invoke(null);
            }
        }

        static string[] ReceiveFiles(BinaryReader r, string dir, int count, Meter progress)
        {
            var top = new List<string>();
            var buf = new byte[Chunk];
            while (count-- > 0)
            {
                string rel = r.ReadString();
                bool isDir = r.ReadBoolean();
                long time = r.ReadInt64();
                var attr = (FileAttributes)r.ReadInt32() & (FileAttributes.Hidden | FileAttributes.ReadOnly);
                foreach (var part in rel.Split('\\'))
                    if (part == "" || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("niedozwolona nazwa pliku");
                string path = Path.Combine(dir, rel), full = Long(path);
                bool ok = true;
                if (isDir) Directory.CreateDirectory(full);
                else
                {
                    using (var s = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
                        for (int n; (n = r.ReadInt32()) != 0;)
                        {
                            if (n < 0) { ok = false; break; }
                            if (n > buf.Length) throw new InvalidDataException("uszkodzone dane");
                            for (int got = 0, k; got < n; got += k)
                                if ((k = r.Read(buf, got, n - got)) == 0) throw new EndOfStreamException();
                            s.Write(buf, 0, n);
                            progress.Add(n);
                        }
                    if (!ok) File.Delete(full);
                    else
                    {
                        if (time > new DateTime(1601, 1, 2).Ticks) File.SetLastWriteTimeUtc(full, new DateTime(time, DateTimeKind.Utc));
                        if (attr != 0) File.SetAttributes(full, attr);
                    }
                }
                if (ok && rel.IndexOf('\\') < 0) top.Add(path);
            }
            return top.ToArray();
        }

        static byte[] ReadExact(BinaryReader r, int n)
        {
            var b = r.ReadBytes(n);
            if (b.Length != n) throw new EndOfStreamException();
            return b;
        }

        // ---------- Received files waiting to be pasted ----------

        T AsUser<T>(Func<string, T> withRoot) =>
            _root != null ? withRoot(_root) : DesktopUser.Run(local => withRoot(Path.Combine(local, "InputRouter", "Clip")));

        DateTime _nextClean;
        bool _listed;

        /// <summary>Files stay for an hour after leaving the clipboard, because a paste may still be reading them.</summary>
        void CleanStaging()
        {
            lock (_lock)
            {
                if (DateTime.UtcNow < _nextClean && !_left.ContainsValue(DateTime.MinValue)) return;
                _nextClean = DateTime.UtcNow.AddMinutes(1);
                if (_listed && _left.Count == 0) return;
            }
            try
            {
                AsUser(root =>
                {
                    if (!_listed && Directory.Exists(root)) // left over from the previous run
                        foreach (var d in Directory.GetDirectories(root))
                            lock (_lock) if (d != _staged && !_left.ContainsKey(d)) _left[d] = DateTime.UtcNow;
                    _listed = true;
                    List<string> old;
                    lock (_lock) old = _left.Where(x => DateTime.UtcNow - x.Value > KeepStaged).Select(x => x.Key).ToList();
                    foreach (var d in old)
                    {
                        lock (_lock) _left[d] = DateTime.UtcNow; // on failure try again in an hour
                        DeleteTree(new DirectoryInfo(Long(d)));
                        lock (_lock) _left.Remove(d);
                    }
                    return 0;
                });
            }
            catch (Exception) { } // e.g. nobody logged in, or a file still in use; tried again later
        }

        static void DeleteTree(DirectoryInfo d)
        {
            if (!d.Exists) return;
            foreach (var i in d.GetFileSystemInfos())
            {
                if ((i.Attributes & FileAttributes.ReadOnly) != 0) i.Attributes = FileAttributes.Normal;
                if (i is DirectoryInfo sub && (i.Attributes & FileAttributes.ReparsePoint) == 0) DeleteTree(sub);
                else i.Delete();
            }
            d.Delete();
        }

        // ---------- Helpers ----------

        /// <summary>Lifts the 260 character path limit.</summary>
        static string Long(string p) =>
            p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;

        static string Size(long b) =>
            b >= 1L << 30 ? (b / (double)(1L << 30)).ToString("0.0") + " GB" : (b / (double)(1L << 20)).ToString("0.0") + " MB";

        sealed class Meter
        {
            readonly ClipPeer _p; readonly string _what; readonly long _total;
            readonly Stopwatch _clock = Stopwatch.StartNew();
            long _done, _next = 500;
            public Meter(ClipPeer p, string what, long total) { _p = p; _what = what; _total = total; }
            public void Add(int n)
            {
                _done += n;
                if (_clock.ElapsedMilliseconds < _next) return;
                _next = _clock.ElapsedMilliseconds + 500;
                _p.Progress?.Invoke(_what + ": " + Math.Min(100, _done * 100 / Math.Max(1, _total)) + "% z " + Size(_total));
            }
        }

        /// <summary>Packs everything written to it into full frames, so thousands of small files are cheap.</summary>
        sealed class ChunkStream : WriteOnly
        {
            readonly ClipPeer _p; readonly SecureChannel _ch; readonly int _gen, _id;
            readonly byte[] _buf = new byte[1 + Chunk];
            int _n = 1;
            public ChunkStream(ClipPeer p, SecureChannel ch, int gen, int id) { _p = p; _ch = ch; _gen = gen; _id = id; _buf[0] = FData; }
            public override void Write(byte[] b, int off, int count)
            {
                while (count > 0)
                {
                    int k = Math.Min(count, _buf.Length - _n);
                    Buffer.BlockCopy(b, off, _buf, _n, k);
                    _n += k; off += k; count -= k;
                    if (_n == _buf.Length) Finish();
                }
            }
            public void Finish()
            {
                _p.CheckCurrent(_gen);
                if (Volatile.Read(ref _p._refusedId) == _id) throw new StoppedException();
                _p.FlushControl(_ch);
                if (_n > 1) SendFrame(_ch, _n == _buf.Length ? _buf : _buf.Take(_n).ToArray());
                _n = 1;
            }
        }

        /// <summary>The receiving end of <see cref="ChunkStream"/>.</summary>
        sealed class PullStream : ReadOnly
        {
            readonly ClipPeer _p; readonly SecureChannel _ch; readonly int _gen;
            byte[] _f = new byte[1];
            int _at = 1;
            public bool Ended { get; private set; }
            public PullStream(ClipPeer p, SecureChannel ch, int gen) { _p = p; _ch = ch; _gen = gen; }
            bool Next()
            {
                if (Ended) return false;
                _f = _p.ReceiveFrame(_ch);
                _at = 1;
                if (_f[0] == FData) return true;
                Ended = true;
                if (_f[0] == FAbort) throw new StoppedException();
                return false;
            }
            public override int Read(byte[] b, int off, int count)
            {
                while (_at == _f.Length)
                {
                    _p.CheckCurrent(_gen);
                    if (!Next()) return 0;
                }
                int k = Math.Min(count, _f.Length - _at);
                Buffer.BlockCopy(_f, _at, b, off, k);
                _at += k;
                return k;
            }
            public void ToEnd() { while (Next()) { } }
            public void Drain() { try { ToEnd(); } catch (StoppedException) { } }
        }

        abstract class Plain : Stream
        {
            public override bool CanRead => false;
            public override bool CanWrite => false;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Flush() { }
        }
        abstract class WriteOnly : Plain
        {
            public override bool CanWrite => true;
            public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        }
        abstract class ReadOnly : Plain
        {
            public override bool CanRead => true;
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        }
    }

    /// <summary>Controller side: keeps the clipboard connection open next to the input connection.</summary>
    sealed class ClipLink : IDisposable
    {
        readonly Link _link;
        readonly Config _cfg;
        readonly ClipPeer _peer;
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        volatile bool _stop;

        public ClipLink(Link link, Config cfg, ClipPeer peer)
        {
            _link = link; _cfg = cfg; _peer = peer;
            link.Changed += () => _wake.Set();
            new Thread(Run) { IsBackground = true, Name = "clip-link" }.Start();
        }

        /// <summary>Call after the settings change.</summary>
        public void Reconfigure() { _peer.Disconnect(); _wake.Set(); }

        void Run()
        {
            while (!_stop)
            {
                // Agents without clipboard support would mistake a second connection for a new controller.
                if (_cfg.Clipboard && _link.PeerHasClipboard)
                    try
                    {
                        using (var tcp = new TcpClient { SendBufferSize = 256 * 1024 }) // a short queue keeps the pointer smooth
                        {
                            if (!tcp.ConnectAsync(_cfg.Host, _cfg.Port).Wait(3000)) throw new TimeoutException();
                            using (var ch = new SecureChannel(tcp, _cfg.Key, server: false))
                            {
                                ch.Send(Msg.Make(Msg.TClipboard));
                                _peer.Run(ch);
                            }
                        }
                    }
                    catch (Exception) { } // the input link already reports connection problems
                _wake.WaitOne(2000);
            }
        }

        public void Dispose() { _stop = true; Reconfigure(); }
    }
}
