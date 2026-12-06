using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Blackframe
{
    public static class Native
    {
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        public delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint tid);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string n);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int L, T, R, B; }

        public static bool GetRect(IntPtr h, out RECT r) => DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf<RECT>()) == 0;

        public static List<WinInfo> ListWindows(IntPtr self)
        {
            var list = new List<WinInfo>();
            EnumWindows((h, l) =>
            {
                if (h == self || !IsWindowVisible(h) || IsIconic(h)) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                DwmGetWindowAttribute(h, 14, out int cloaked, 4);
                if (cloaked != 0) return true;
                if (!GetRect(h, out var r) || r.R - r.L < 160 || r.B - r.T < 120) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                var t = sb.ToString();
                if (t == "Program Manager") return true;
                list.Add(new WinInfo { Handle = h, Title = t });
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }
}
