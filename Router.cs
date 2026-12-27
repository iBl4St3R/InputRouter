using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using static InputRouter.Native;

namespace InputRouter
{
    /// <summary>
    /// Owns the low-level hooks on its own thread. Scroll Lock is always caught here, whichever
    /// computer is being controlled, and its LED mirrors the mode (lit = other computer).
    /// </summary>
    sealed class Router : IDisposable
    {
        readonly Link _link;
        readonly HookProc _keyProc, _mouseProc;   // fields keep the delegates alive for native code
        readonly Dictionary<int, bool> _owner = new Dictionary<int, bool>(); // held key -> went to the other PC?
        readonly HashSet<int> _localButtons = new HashSet<int>();
        readonly Thread _thread;
        Control _ctl;
        IntPtr _keyHook, _mouseHook;
        bool _remote, _scrollHeld;
        uint _scrollTime;
        POINT _savedPos;
        double _scale = 1, _restX, _restY;

        public bool Remote => _remote;
        public event Action ModeChanged;
        public event Action SwitchRefused;

        public Router(Link link)
        {
            _link = link;
            _keyProc = KeyProc;
            _mouseProc = MouseProc;
            var ready = new ManualResetEvent(false);
            Exception fail = null;
            _thread = new Thread(() =>
            {
                try
                {
                    _ctl = new Control();
                    var _ = _ctl.Handle;
                    _keyHook = Hook(WH_KEYBOARD_LL, _keyProc);
                    SyncLed();
                }
                catch (Exception e) { fail = e; ready.Set(); return; }
                // Windows silently drops hooks that once responded too slowly; refresh them.
                var t = new System.Windows.Forms.Timer { Interval = 30000 };
                t.Tick += (s, e) => Refresh();
                t.Start();
                ready.Set();
                Application.Run();
            }) { IsBackground = true, Name = "hooks", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.WaitOne();
            if (fail != null) throw fail;
            link.Changed += () => { if (!link.Connected) SetRemote(false); };
        }

        static IntPtr Hook(int id, HookProc p)
        {
            var h = SetWindowsHookEx(id, p, GetModuleHandle(null), 0);
            if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            return h;
        }

        void Refresh()
        {
            var old = _keyHook; _keyHook = Hook(WH_KEYBOARD_LL, _keyProc); UnhookWindowsHookEx(old);
            if (_mouseHook != IntPtr.Zero) { old = _mouseHook; _mouseHook = Hook(WH_MOUSE_LL, _mouseProc); UnhookWindowsHookEx(old); }
        }

        void Invoke(Action a) { try { _ctl.BeginInvoke(a); } catch (InvalidOperationException) { } }
        public void Toggle() => Invoke(() => Switch(!_remote));
        public void SetRemote(bool on) => Invoke(() => Switch(on));
        public void ForgetHeldKeys() => Invoke(() => { _owner.Clear(); _scrollHeld = false; });

        void Switch(bool on)
        {
            if (on && !_link.Connected) { SyncLed(); SwitchRefused?.Invoke(); return; }
            if (on == _remote) return;
            if (on)
            {
                GetCursorPos(out _savedPos);
                // Keep the frozen pointer away from screen edges, where movement would be clipped.
                var r = Screen.FromPoint(new Point(_savedPos.X, _savedPos.Y)).Bounds;
                r.Inflate(-Math.Min(300, r.Width / 3), -Math.Min(300, r.Height / 3));
                SetCursorPos(Math.Max(r.Left, Math.Min(r.Right, _savedPos.X)), Math.Max(r.Top, Math.Min(r.Bottom, _savedPos.Y)));
                GetCursorPos(out var frozen);
                _scale = MouseScaleAt(frozen);
                _restX = _restY = 0;
                _localButtons.Clear();
                foreach (var vk in new[] { 1, 2, 4, 5, 6 }) if (GetAsyncKeyState(vk) < 0) _localButtons.Add(vk);
                _mouseHook = Hook(WH_MOUSE_LL, _mouseProc);
                _remote = true;
            }
            else
            {
                _remote = false;
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
                SetCursorPos(_savedPos.X, _savedPos.Y);
                _link.Post(Msg.Make(Msg.TReleaseAll));
            }
            SyncLed();
            ModeChanged?.Invoke();
        }

        void SyncLed()
        {
            if (ScrollLedOn() != _remote)
                Send(Key(VK_SCROLL, 0x46, 0), Key(VK_SCROLL, 0x46, KEYEVENTF_UP));
        }

        /// <summary>GetKeyState is cached per thread, so ask from a fresh one to get the real state.</summary>
        internal static bool ScrollLedOn()
        {
            bool on = false;
            var t = new Thread(() => on = (GetKeyState(VK_SCROLL) & 1) != 0);
            t.Start(); t.Join();
            return on;
        }

        IntPtr KeyProc(int code, IntPtr w, IntPtr l)
        {
            if (code < 0) return CallNextHookEx(IntPtr.Zero, code, w, l);
            var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(KBDLLHOOKSTRUCT));
            if (k.extra == Tag) return CallNextHookEx(IntPtr.Zero, code, w, l);
            bool up = (k.flags & 0x80) != 0, ext = (k.flags & 1) != 0;

            // With Ctrl held the same key reports VK_CANCEL, hence the scan code check.
            if (k.vk == VK_SCROLL || (k.scan == 0x46 && !ext && k.vk != VK_PACKET))
            {
                if (up) _scrollHeld = false;
                else
                {
                    bool repeat = _scrollHeld && k.time - _scrollTime < 1100;
                    _scrollHeld = true;
                    _scrollTime = k.time;
                    if (!repeat) Toggle();
                }
                return (IntPtr)1;
            }

            // A key goes to the computer where it was pressed until released, so nothing gets stuck.
            int id = Msg.KeyId((int)k.vk, (int)k.scan, ext);
            bool toRemote = _remote;
            if (_owner.TryGetValue(id, out var owner) && (owner || up || GetAsyncKeyState((int)k.vk) < 0)) toRemote = owner;
            else if (up) toRemote = false;
            if (up) _owner.Remove(id); else _owner[id] = toRemote;

            if (!toRemote) return CallNextHookEx(IntPtr.Zero, code, w, l);
            if (_remote) // after switching back everything was already released there
                _link.Post(Msg.Make(Msg.TKey, (int)k.vk, (int)k.scan, (byte)((ext ? Msg.Extended : 0) | (up ? Msg.Up : 0))));
            return (IntPtr)1;
        }

        IntPtr MouseProc(int code, IntPtr w, IntPtr l)
        {
            if (code < 0 || !_remote) return CallNextHookEx(IntPtr.Zero, code, w, l);
            var m = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
            short hi = (short)(m.data >> 16);
            int btn = 0; bool up = false;
            switch ((int)w)
            {
                case 0x200:
                    if ((m.flags & 1) != 0) return CallNextHookEx(IntPtr.Zero, code, w, l); // another program moving the pointer
                    GetCursorPos(out var cur);
                    // Undo this monitor's scaling (the other PC applies its own) and carry the fractions over.
                    _restX += (m.pt.X - cur.X) / _scale;
                    _restY += (m.pt.Y - cur.Y) / _scale;
                    int dx = (int)_restX, dy = (int)_restY;
                    _restX -= dx;
                    _restY -= dy;
                    if (dx != 0 || dy != 0) _link.Post(Msg.Make(Msg.TMove, dx, dy));
                    return (IntPtr)1;
                case 0x20A: _link.Post(Msg.Make(Msg.TWheel, hi)); return (IntPtr)1;
                case 0x20E: _link.Post(Msg.Make(Msg.TWheel, hi, 0, Msg.Horizontal)); return (IntPtr)1;
                case 0x201: btn = 1; break;
                case 0x202: btn = 1; up = true; break;
                case 0x204: btn = 2; break;
                case 0x205: btn = 2; up = true; break;
                case 0x207: btn = 4; break;
                case 0x208: btn = 4; up = true; break;
                case 0x20B: btn = 4 + hi; break;
                case 0x20C: btn = 4 + hi; up = true; break;
                default: return CallNextHookEx(IntPtr.Zero, code, w, l);
            }
            if (up && _localButtons.Remove(btn)) return CallNextHookEx(IntPtr.Zero, code, w, l);
            _link.Post(Msg.Make(Msg.TButton, btn, 0, up ? Msg.Up : (byte)0));
            return (IntPtr)1;
        }

        public void Dispose()
        {
            _ctl.Invoke((Action)(() =>
            {
                Switch(false);
                UnhookWindowsHookEx(_keyHook);
                Application.ExitThread();
            }));
            _thread.Join(1000);
        }
    }
}
