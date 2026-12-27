using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using static InputRouter.Native;

namespace InputRouter
{
    /// <summary>Runs on the controlled computer: accepts one authenticated controller and replays its input.</summary>
    sealed class AgentServer
    {
        readonly TcpListener _listener;
        readonly byte[] _key;
        readonly Func<IInputSink> _sink;
        readonly object _active = new object();
        readonly SemaphoreSlim _slots = new SemaphoreSlim(8);
        readonly ClipPeer _clip;
        SecureChannel _current;

        public AgentServer(IPAddress ip, int port, byte[] key, Func<IInputSink> sink, ClipPeer clip = null)
        {
            _key = key;
            _sink = sink;
            _clip = clip;
            _listener = new TcpListener(ip, port);
        }

        public void Run()
        {
            _listener.Start();
            while (true)
            {
                var tcp = _listener.AcceptTcpClient();
                if (!_slots.Wait(0)) { tcp.Close(); continue; }
                new Thread(() => { try { Serve(tcp); } finally { tcp.Close(); _slots.Release(); } })
                { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
            }
        }

        void Serve(TcpClient tcp)
        {
            string who = "?";
            try
            {
                who = tcp.Client.RemoteEndPoint.ToString();
                using (var ch = new SecureChannel(tcp, _key, server: true))
                {
                    var data = ch.Receive();
                    if (data.Length == Msg.Size && data[0] == Msg.TClipboard)
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.Normal;
                        _clip?.Run(ch);
                        return;
                    }
                    Interlocked.Exchange(ref _current, ch)?.Dispose(); // the newest controller wins
                    lock (_active)
                        using (var sink = _sink())
                        {
                            Log.Write("connected: " + who);
                            while (true)
                            {
                                sink.Prepare();
                                for (int i = 0; i + Msg.Size <= data.Length; i += Msg.Size)
                                {
                                    if (data[i] == Msg.TPing) ch.Send(Msg.Ping());
                                    else if (data[i] == Msg.TCaps) { if (_clip != null) ch.Send(Msg.Make(Msg.TCaps)); }
                                    else sink.Handle(data[i], BitConverter.ToInt32(data, i + 1), BitConverter.ToInt32(data, i + 5), data[i + 9]);
                                }
                                data = ch.Receive();
                            }
                        }
                }
            }
            catch (Exception e) { Log.Write("disconnected: " + who + " (" + e.Message + ")"); }
        }
    }

    interface IInputSink : IDisposable
    {
        void Prepare();
        void Handle(byte type, int a, int b, byte flags);
    }

    /// <summary>Replays input with SendInput. Used from a single thread that owns no windows.</summary>
    sealed class Injector : IInputSink
    {
        readonly Dictionary<int, int[]> _keys = new Dictionary<int, int[]>(); // id -> vk, scan, ext
        readonly HashSet<int> _buttons = new HashSet<int>();
        readonly Stopwatch _desk = new Stopwatch(), _tick = new Stopwatch();
        IntPtr _desktop;
        string _desktopName = "";
        int[] _oldMouse; int _oldSpeed;

        public void Prepare()
        {
            if (!_desk.IsRunning || _desk.ElapsedMilliseconds > 100) { FollowDesktop(); _desk.Restart(); }
            if (!_tick.IsRunning || _tick.ElapsedMilliseconds > 2000) { PointerSettings(); _tick.Restart(); }
        }

        /// <summary>The login screen and UAC prompts are on another desktop; move this thread there.</summary>
        void FollowDesktop()
        {
            var h = OpenInputDesktop(0, false, 0x10000000 /* GENERIC_ALL */);
            if (h == IntPtr.Zero) return;
            var name = DesktopName(h);
            if (name == _desktopName || !SetThreadDesktop(h)) { CloseDesktop(h); return; }
            if (_desktop != IntPtr.Zero) CloseDesktop(_desktop);
            _desktop = h;
            _desktopName = name;
        }

        void PointerSettings()
        {
            // Movement already has the controller's speed and acceleration applied; do not apply them twice.
            // Not persisted: the user's own settings stay in the registry.
            var m = new int[3];
            if (SystemParametersInfo(SPI_GETMOUSE, 0, m, 0) && SystemParametersInfo(SPI_GETMOUSESPEED, 0, out int speed, 0)
                && (m[2] != 0 || speed != 10))
            {
                _oldMouse = m; _oldSpeed = speed;
                SystemParametersInfo(SPI_SETMOUSE, 0, new int[3], 0);
                SystemParametersInfo(SPI_SETMOUSESPEED, 0, (IntPtr)10, 0);
            }

            // Without a physical mouse Windows hides the pointer; Mouse Keys makes it visible.
            var mk = new MOUSEKEYS { size = 28 };
            if (GetSystemMetrics(19 /* SM_MOUSEPRESENT */) == 0 && SystemParametersInfo(SPI_GETMOUSEKEYS, 28, ref mk, 0) && (mk.flags & MKF_ON) == 0)
            {
                // Choose the NumLock state that is NOT in use, so the numpad keeps typing.
                bool num = (GetKeyState(VK_NUMLOCK) & 1) != 0;
                mk.flags = MKF_ON | MKF_AVAILABLE | (num ? 0 : MKF_REPLACENUMBERS);
                SystemParametersInfo(SPI_SETMOUSEKEYS, 28, ref mk, 0);
            }
        }

        public void Handle(byte type, int a, int b, byte flags)
        {
            bool up = (flags & Msg.Up) != 0;
            switch (type)
            {
                case Msg.TKey: KeyEvent(a, b, (flags & Msg.Extended) != 0, up); break;
                case Msg.TMove: Send(Mouse(a, b, 0, 1)); break;
                case Msg.TWheel: Send(Mouse(0, 0, a, (flags & Msg.Horizontal) != 0 ? 0x1000u : 0x800u)); break;
                case Msg.TButton: Button(a, up); break;
                case Msg.TReleaseAll: ReleaseAll(); break;
            }
        }

        void KeyEvent(int vk, int scan, bool ext, bool up)
        {
            int id = Msg.KeyId(vk, scan, ext);
            if (vk == VK_PACKET) { Send(Key(0, scan, KEYEVENTF_UNICODE | (up ? KEYEVENTF_UP : 0))); return; }
            scan &= 0xFF;
            if (up)
            {
                if (_keys.TryGetValue(id, out var k)) { vk = k[0]; _keys.Remove(id); }
            }
            else
            {
                // Windows ignores an injected Win+L, so lock explicitly.
                if (vk == 'L' && (_keys.ContainsKey(Msg.KeyId(VK_LWIN, 0x5B, true)) || _keys.ContainsKey(Msg.KeyId(VK_RWIN, 0x5C, true))))
                {
                    ReleaseAll();
                    LockWorkStation();
                    return;
                }
                _keys[id] = new[] { vk, scan, ext ? 1 : 0 };
            }
            Send(Key(vk, scan, (ext ? KEYEVENTF_EXTENDED : 0) | (up ? KEYEVENTF_UP : 0)));
        }

        void Button(int btn, bool up)
        {
            if (up) _buttons.Remove(btn); else _buttons.Add(btn);
            switch (btn)
            {
                case 1: Send(Mouse(0, 0, 0, up ? 4u : 2u)); break;
                case 2: Send(Mouse(0, 0, 0, up ? 0x10u : 8u)); break;
                case 4: Send(Mouse(0, 0, 0, up ? 0x40u : 0x20u)); break;
                case 5: case 6: Send(Mouse(0, 0, btn - 4, up ? 0x100u : 0x80u)); break;
            }
        }

        void ReleaseAll()
        {
            foreach (var k in new List<int[]>(_keys.Values)) Send(Key(k[0], k[1], KEYEVENTF_UP | (k[2] != 0 ? KEYEVENTF_EXTENDED : 0)));
            _keys.Clear();
            foreach (var b in new List<int>(_buttons)) Button(b, true);
        }

        public void Dispose()
        {
            ReleaseAll();
            if (_oldMouse != null)
            {
                SystemParametersInfo(SPI_SETMOUSE, 0, _oldMouse, 0);
                SystemParametersInfo(SPI_SETMOUSESPEED, 0, (IntPtr)_oldSpeed, 0);
            }
        }
    }

    static class Log
    {
        static readonly object L = new object();
        public static string File;
        public static void Write(string s)
        {
            if (File == null) return;
            try
            {
                lock (L)
                {
                    var f = new FileInfo(File);
                    if (f.Exists && f.Length > 500000) f.Delete();
                    System.IO.File.AppendAllText(File, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine);
                }
            }
            catch { }
        }
    }
}
