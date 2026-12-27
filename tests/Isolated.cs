// Runs a part of the tests in its own window station. Each has a separate clipboard, so neither the
// user's clipboard nor a running InputRouter is disturbed (or disturbs the test).
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using InputRouter;

static class Isolated
{
    public static bool Run(string part)
    {
        IntPtr old = GetProcessWindowStation(), station = CreateWindowStation(null, 0, 0x37F, IntPtr.Zero);
        if (station == IntPtr.Zero) throw new Win32Exception();
        if (!SetProcessWindowStation(station)) throw new Win32Exception();
        var desktop = CreateDesktop("default", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        int error = Marshal.GetLastWin32Error();
        SetProcessWindowStation(old);
        if (desktop == IntPtr.Zero) throw new Win32Exception(error);
        var si = new Native.STARTUPINFO { desktop = Native.DesktopName(station) + "\\default", flags = 0x100 /* std handles */ };
        si.cb = Marshal.SizeOf(si);
        si.hin = GetStdHandle(-10); si.hout = GetStdHandle(-11); si.herr = GetStdHandle(-12);
        var exe = Assembly.GetExecutingAssembly().Location;
        if (!CreateProcess(exe, new StringBuilder("\"" + exe + "\" " + part), IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref si, out var pi)) throw new Win32Exception();
        bool ended = WaitForSingleObject(pi.process, 30000) == 0;
        if (!ended) TerminateProcess(pi.process, 1);
        GetExitCodeProcess(pi.process, out int code);
        Native.CloseHandle(pi.thread); Native.CloseHandle(pi.process);
        Native.CloseDesktop(desktop); CloseWindowStation(station);
        return ended && code == 0;
    }

    [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowStation(string name, uint flags, uint access, IntPtr sa);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetProcessWindowStation(IntPtr h);
    [DllImport("user32.dll")] static extern bool CloseWindowStation(IntPtr h);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, uint flags, uint access, IntPtr sa);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, int code);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref Native.STARTUPINFO si, out Native.PROCESS_INFORMATION pi);
}
