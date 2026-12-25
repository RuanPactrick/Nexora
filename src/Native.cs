using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Nexora
{
    static class Native
    {
        public static readonly IntPtr Tag = new IntPtr(0x4E455852); // "NEXR": marca a entrada injetada por este programa

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct MSLL { public POINT pt; public int data; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct KBLL { public int vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] public struct U { [FieldOffset(0)] public MOUSEINPUT m; [FieldOffset(0)] public KEYBDINPUT k; }
        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public U u; }
        [StructLayout(LayoutKind.Sequential)] public struct LASTINPUT { public uint size, time; }
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEKEYS { public uint size, flags, max, accel, ctrl, r1, r2; }

        public delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        public delegate bool MonProc(IntPtr m, IntPtr dc, ref RECT r, IntPtr p);
        public delegate void WinEventProc(IntPtr h, uint ev, IntPtr w, int o, int c, uint t, uint ms);

        [DllImport("user32", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint tid);
        [DllImport("user32")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32")] public static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
        [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string n);
        [DllImport("user32", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] i, int size);
        [DllImport("user32")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonProc p, IntPtr d);
        [DllImport("user32")] public static extern int GetSystemMetrics(int i);
        [DllImport("user32")] public static extern bool GetLastInputInfo(ref LASTINPUT l);
        [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint f);
        [DllImport("user32")] public static extern IntPtr SetWinEventHook(uint a, uint b, IntPtr m, WinEventProc p, uint pid, uint tid, uint f);
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfo(uint a, uint n, ref MOUSEKEYS k, uint f);
        [DllImport("user32")] public static extern bool LockWorkStation();
        [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int size);
        [DllImport("kernel32")] public static extern uint SetThreadExecutionState(uint f);

        [DllImport("user32", SetLastError = true)] public static extern bool OpenClipboard(IntPtr h);
        [DllImport("user32")] public static extern bool CloseClipboard();
        [DllImport("user32")] public static extern bool EmptyClipboard();
        [DllImport("user32")] public static extern bool IsClipboardFormatAvailable(uint f);
        [DllImport("user32")] public static extern IntPtr GetClipboardData(uint f);
        [DllImport("user32")] public static extern IntPtr SetClipboardData(uint f, IntPtr h);
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormat(string n);
        [DllImport("user32")] public static extern bool AddClipboardFormatListener(IntPtr h);
        [DllImport("kernel32")] public static extern IntPtr GlobalAlloc(uint f, UIntPtr n);
        [DllImport("kernel32")] public static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32")] public static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32")] public static extern UIntPtr GlobalSize(IntPtr h);
        [DllImport("kernel32")] public static extern IntPtr GlobalFree(IntPtr h);

        /// Monitores em pixels físicos, com o principal primeiro.
        public static Box[] Screens()
        {
            var l = new List<Box>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr m, IntPtr dc, ref RECT r, IntPtr p)
            {
                var b = new Box(r.L, r.T, r.R, r.B);
                if (b.L == 0 && b.T == 0) l.Insert(0, b); else l.Add(b);
                return true;
            }, IntPtr.Zero);
            if (l.Count == 0) l.Add(new Box(0, 0, 1920, 1080));
            return l.ToArray();
        }
    }
}
