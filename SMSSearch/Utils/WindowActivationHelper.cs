using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SMS_Search.Utils
{
    public static class WindowActivationHelper
    {
        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        public static void BringToForeground(Window window)
        {
            if (window == null) return;

            window.ShowInTaskbar = true;
            if (!window.IsVisible)
            {
                window.Show();
            }

            IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();

            if (window.WindowState == WindowState.Minimized || IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
                window.WindowState = WindowState.Normal;
            }

            IntPtr fgHwnd = GetForegroundWindow();
            uint currentThread = GetCurrentThreadId();
            uint fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;

            bool attached = false;
            try
            {
                if (fgThread != 0 && fgThread != currentThread)
                {
                    attached = AttachThreadInput(currentThread, fgThread, true);
                }

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(currentThread, fgThread, false);
                }
            }

            if (GetForegroundWindow() != hwnd)
            {
                bool wasTopmost = window.Topmost;
                window.Topmost = true;
                window.Topmost = wasTopmost;
            }

            window.Activate();
            window.Focus();
        }
    }
}

