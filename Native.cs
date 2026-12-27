using System;
using System.Runtime.InteropServices;
using System.Text;

namespace InputRouter
{
    static class Native
    {
        // Marks the input we inject ourselves so our own hook ignores it.
        public static readonly IntPtr Tag = (IntPtr)0x49525431;

        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int VK_SCROLL = 0x91, VK_NUMLOCK = 0x90, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_PACKET = 0xE7;

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public uint vk, scan, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint data, flags, time; public IntPtr extra; }

        [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public INPUTUNION u; }

        public const uint KEYEVENTF_EXTENDED = 1, KEYEVENTF_UP = 2, KEYEVENTF_UNICODE = 4;

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);

        public static bool Send(params INPUT[] inputs) =>
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT))) == inputs.Length;

        public static INPUT Key(int vk, int scan, uint flags) =>
            new INPUT { type = 1, u = new INPUTUNION { ki = new KEYBDINPUT { vk = (ushort)vk, scan = (ushort)scan, flags = flags, extra = Tag } } };

        public static INPUT Mouse(int dx, int dy, int data, uint flags) =>
            new INPUT { type = 0, u = new INPUTUNION { mi = new MOUSEINPUT { dx = dx, dy = dy, data = (uint)data, flags = flags, extra = Tag } } };

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);

        /// <summary>Windows multiplies relative mouse movement by the scaling of the monitor under the pointer.</summary>
        public static double MouseScaleAt(POINT p) =>
            GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out uint x, out _) == 0 ? x / 96.0 : 1.0;

        // ---- Desktops (login screen / UAC live on a separate one)
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetThreadDesktop(IntPtr h);
        [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder sb, int len, out int needed);

        public static string DesktopName(IntPtr h)
        {
            var sb = new StringBuilder(256);
            return GetUserObjectInformation(h, 2, sb, 512, out _) ? sb.ToString() : "";
        }

        // ---- Pointer settings
        public const uint SPI_GETMOUSE = 3, SPI_SETMOUSE = 4, SPI_GETMOUSESPEED = 0x70, SPI_SETMOUSESPEED = 0x71, SPI_GETMOUSEKEYS = 0x36, SPI_SETMOUSEKEYS = 0x37;
        public const uint MKF_ON = 1, MKF_AVAILABLE = 2, MKF_REPLACENUMBERS = 0x80;
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEKEYS { public uint size, flags, maxSpeed, timeToMax, ctrlSpeed, r1, r2; }
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint a, uint p, int[] v, uint ini);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint a, uint p, out int v, uint ini);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint a, uint p, IntPtr v, uint ini);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint a, uint p, ref MOUSEKEYS v, uint ini);

        // ---- Starting a process in the active console session (service only)
        [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DuplicateTokenEx(IntPtr t, uint access, IntPtr attr, int level, int type, out IntPtr dup);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool SetTokenInformation(IntPtr t, int cls, ref uint v, int len);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFO
        {
            public int cb; public string reserved, desktop, title;
            public int x, y, w, h, cx, cy, fill, flags; public short show, cbRes2; public IntPtr res2, hin, hout, herr;
        }
        [StructLayout(LayoutKind.Sequential)] public struct PROCESS_INFORMATION { public IntPtr process, thread; public int pid, tid; }
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    }
}
