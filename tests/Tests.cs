// Loopback test with real hooks. Takes over keyboard and mouse for about two seconds.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using InputRouter;
using static InputRouter.Native;

static class Tests
{
    sealed class Recorder : IInputSink
    {
        public static readonly List<string> Got = new List<string>();
        public void Prepare() { }
        public void Handle(byte t, int a, int b, byte f) { lock (Got) Got.Add(t + ":" + a + ":" + b + ":" + f); }
        public void Dispose() { lock (Got) Got.Add("closed"); }
    }
    static int _fail;
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + name); if (!ok) _fail++; }
    static bool Wait(Func<bool> f, int ms = 3000) { for (int i = 0; i < ms / 20; i++) { if (f()) return true; Thread.Sleep(20); } return f(); }
    static bool Got(string s) { lock (Recorder.Got) return Recorder.Got.Contains(s); }
    // Untagged, so the router treats it like a real keyboard.
    static void Press(int vk, int scan, bool up) { var k = Key(vk, scan, up ? KEYEVENTF_UP : 0); k.u.ki.extra = IntPtr.Zero; Send(k); Thread.Sleep(40); }
    static void Scroll() { Press(VK_SCROLL, 0x46, false); Press(VK_SCROLL, 0x46, true); }

    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == UserClipboard.Argument) return UserClipboard.Answer(args[1]);
        // These parts are independent and may run at the same time; only "input" takes over the keyboard and mouse.
        bool Part(string s) => args.Length == 0 || args.Contains(s);
        if (Part("clip")) ClipTests.Run(Check, Wait, false);
        if (Part("big")) ClipTests.Run(Check, Wait, true);
        if (Part("real")) { ClipTests.ActAsUser(Check); Check("Windows clipboard", Isolated.Run("real-isolated")); }
        if (args.Contains("real-isolated")) ClipTests.Real(Check, Wait);
        if (Part("old")) ClipTests.OldVersions(Check, Wait);
        if (!Part("input")) return Done();
        const int port = 24999, F24 = 0x87, F23 = 0x86;
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        new Thread(() => new AgentServer(IPAddress.Loopback, port, key, () => new Recorder()).Run()) { IsBackground = true }.Start();
        Thread.Sleep(200);

        var bad = new Link(new Config { Host = "127.0.0.1", Port = port, Key = new byte[32] });
        Check("wrong key rejected", Wait(() => bad.Status.Contains("klucz")) && !bad.Connected);
        bad.Dispose();

        var cfg = new Config { Host = "127.0.0.1", Port = port, Key = key };
        var link = new Link(cfg);
        Check("connects", Wait(() => link.Connected));
        bool led0 = Router.ScrollLedOn();
        var r = new Router(link);
        try
        {
            Thread.Sleep(100);
            Check("LED off at start (was " + led0 + ")", !Router.ScrollLedOn());
            Press(F24, 0x76, false);
            Scroll();
            Check("Scroll Lock -> other PC", Wait(() => r.Remote));
            Check("LED on", Wait(Router.ScrollLedOn));
            Press(F24, 0x76, true);
            Check("key held during switch is released here", (GetAsyncKeyState(F24) & 0x8000) == 0 && !Got("1:135:118:2"));
            Press(F23, 0x6E, false);
            Check("key goes to other PC", Wait(() => Got("1:134:110:0")));
            Check("and is blocked here", (GetAsyncKeyState(F23) & 0x8000) == 0);
            Scroll();
            Check("Scroll Lock -> this PC", Wait(() => !r.Remote));
            Check("LED off", Wait(() => !Router.ScrollLedOn()));
            Check("held keys released there", Wait(() => Got("5:0:0:0")));
            Press(F23, 0x6E, true);
            Scroll(); Wait(() => r.Remote);
            link.Reconfigure(new Config { Host = "127.0.0.1", Port = 24998, Key = key });
            Check("lost link returns control here", Wait(() => !r.Remote));
            Thread.Sleep(100);
            Check("LED off after lost link", !Router.ScrollLedOn());
            Scroll(); Thread.Sleep(200);
            Check("refuses to switch without link", !r.Remote && !Router.ScrollLedOn());
            link.Reconfigure(cfg);
            Check("reconnects", Wait(() => link.Connected, 8000));
            Thread.Sleep(5500);
            Check("idle link stays up", link.Connected);
        }
        finally { r.Dispose(); link.Dispose(); }

        // Real injection on this machine.
        var m0 = new int[3]; SystemParametersInfo(SPI_GETMOUSE, 0, m0, 0); SystemParametersInfo(SPI_GETMOUSESPEED, 0, out int s0, 0);
        var t = new Thread(() =>
        {
            var inj = new Injector();
            inj.Prepare();
            SetCursorPos(500, 500);
            GetCursorPos(out var p0); inj.Handle(Msg.TMove, 37, 21, 0); Thread.Sleep(50); GetCursorPos(out var p1);
            double sc = MouseScaleAt(p0);
            Check("move is not accelerated (" + (p1.X - p0.X) + "," + (p1.Y - p0.Y) + " at x" + sc + ")", Math.Abs(p1.X - p0.X - 37 * sc) <= 1 && Math.Abs(p1.Y - p0.Y - 21 * sc) <= 1);
            inj.Handle(Msg.TKey, F24, 0x76, 0); Thread.Sleep(30);
            Check("key injected", (GetAsyncKeyState(F24) & 0x8000) != 0);
            inj.Dispose(); Thread.Sleep(30);
            Check("key released on disconnect", (GetAsyncKeyState(F24) & 0x8000) == 0);
        });
        t.Start(); t.Join();
        var m1 = new int[3]; SystemParametersInfo(SPI_GETMOUSE, 0, m1, 0); SystemParametersInfo(SPI_GETMOUSESPEED, 0, out int s1, 0);
        Check("pointer settings restored", m0.SequenceEqual(m1) && s0 == s1);
        return Done();
    }
    static int Done() { Console.WriteLine(_fail == 0 ? "ALL OK" : _fail + " FAILED"); return _fail; }
}
