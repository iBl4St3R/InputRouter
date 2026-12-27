using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using static InputRouter.Native;

namespace InputRouter
{
    /// <summary>
    /// Services cannot touch the desktop, so this one only keeps an agent process running
    /// inside whichever session is on the physical screen (including the login screen).
    /// </summary>
    sealed class AgentService : ServiceBase
    {
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        Thread _thread;

        public AgentService() { ServiceName = Setup.ServiceName; }
        protected override void OnStart(string[] args) { _thread = new Thread(Loop) { IsBackground = true }; _thread.Start(); }
        protected override void OnStop() { _stop.Set(); _thread.Join(5000); }

        void Loop()
        {
            Process agent = null;
            uint session = uint.MaxValue;
            do
            {
                try
                {
                    uint now = WTSGetActiveConsoleSessionId();
                    if (agent != null && (agent.HasExited || now != session)) { Kill(agent); agent = null; }
                    if (agent == null && now != uint.MaxValue)
                    {
                        agent = StartIn(now);
                        session = now;
                        Log.Write("agent started in session " + now);
                    }
                }
                catch (Exception e) { Log.Write("service: " + e.Message); }
            } while (!_stop.WaitOne(1000));
            if (agent != null) Kill(agent);
        }

        static void Kill(Process p) { try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { } p.Dispose(); }

        static Process StartIn(uint session)
        {
            IntPtr token = IntPtr.Zero, dup = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), 0x2 | 0x8, out token)) throw new Win32Exception();
                if (!DuplicateTokenEx(token, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2, 1, out dup)) throw new Win32Exception();
                if (!SetTokenInformation(dup, 12 /* TokenSessionId */, ref session, 4)) throw new Win32Exception();
                var si = new STARTUPINFO { desktop = @"winsta0\default" };
                si.cb = Marshal.SizeOf(si);
                var exe = Setup.SelfPath;
                var cmd = new StringBuilder("\"" + exe + "\" --agent " + Process.GetCurrentProcess().Id);
                if (!CreateProcessAsUser(dup, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Setup.InstallDir, ref si, out var pi))
                    throw new Win32Exception();
                var p = Process.GetProcessById(pi.pid);
                var _ = p.Handle; // hold on to it so HasExited stays reliable
                CloseHandle(pi.thread);
                CloseHandle(pi.process);
                return p;
            }
            finally
            {
                if (dup != IntPtr.Zero) CloseHandle(dup);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }
    }
}
