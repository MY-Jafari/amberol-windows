using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AmberolWpf.Helpers
{
    /// <summary>
    /// Native DWM and multi-monitor work-area helpers for the borderless window shell.
    /// </summary>
    public static class WindowShellHelper
    {
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        public const int WM_SYSCOMMAND = 0x0112;
        public const int SC_MAXIMIZE = 0xF030;

        public static bool IsWindows11OrGreater()
        {
            // Use the AllowsTransparency + 12px RectangleGeometry-clipped shell by default on both
            // Windows 10 and Windows 11 so 12px rounded corners and soft shadows match GNOME Amberol
            // reliably across all GPU/DWM configurations. Opt-in to native DWM shell via env var.
            if (string.Equals(
                Environment.GetEnvironmentVariable("AMBEROL_NATIVE_WIN11_SHELL"),
                "1",
                StringComparison.Ordinal))
            {
                return Environment.OSVersion.Version.Build >= 22000;
            }

            return false;
        }

        public static void EnableWin11RoundedCorners(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int preference = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
            }
            catch
            {
                // Ignore on older OS builds where DWMWA_WINDOW_CORNER_PREFERENCE is unsupported.
            }
        }

        public static Rect GetWorkAreaForWindow(Window window, double dipLeft, double dipTop, double dipWidth, double dipHeight)
        {
            var scale = GetDpiScale(window);
            var rc = new RECT
            {
                Left = (int)Math.Round(dipLeft * scale.X),
                Top = (int)Math.Round(dipTop * scale.Y),
                Right = (int)Math.Round((dipLeft + dipWidth) * scale.X),
                Bottom = (int)Math.Round((dipTop + dipHeight) * scale.Y)
            };

            IntPtr hMonitor = MonitorFromRect(ref rc, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    return new Rect(
                        info.rcWork.Left / scale.X,
                        info.rcWork.Top / scale.Y,
                        (info.rcWork.Right - info.rcWork.Left) / scale.X,
                        (info.rcWork.Bottom - info.rcWork.Top) / scale.Y);
                }
            }

            return SystemParameters.WorkArea;
        }

        public static bool IsRectOnAnyMonitor(Window window, double dipLeft, double dipTop, double dipWidth, double dipHeight)
        {
            var scale = GetDpiScale(window);
            var target = new Rect(dipLeft * scale.X, dipTop * scale.Y, dipWidth * scale.X, dipHeight * scale.Y);
            var workAreas = new List<Rect>();

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT lprcMonitor, IntPtr data) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref info))
                {
                    workAreas.Add(new Rect(
                        info.rcWork.Left,
                        info.rcWork.Top,
                        info.rcWork.Right - info.rcWork.Left,
                        info.rcWork.Bottom - info.rcWork.Top));
                }
                return true;
            }, IntPtr.Zero);

            foreach (var wa in workAreas)
            {
                var intersect = Rect.Intersect(wa, target);
                if (!intersect.IsEmpty && intersect.Width >= 80 && intersect.Height >= 80)
                {
                    return true;
                }
            }

            return false;
        }

        private static Point GetDpiScale(Visual visual)
        {
            var source = PresentationSource.FromVisual(visual);
            if (source?.CompositionTarget != null)
            {
                var m = source.CompositionTarget.TransformToDevice;
                return new Point(m.M11, m.M22);
            }

            var dpi = VisualTreeHelper.GetDpi(visual);
            return new Point(dpi.DpiScaleX, dpi.DpiScaleY);
        }

        public static void SetWindowBoundsAtomic(Window window, double dipLeft, double dipTop, double dipWidth, double dipHeight)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            var scale = GetDpiScale(window);
            int x = (int)Math.Round(dipLeft * scale.X);
            int y = (int)Math.Round(dipTop * scale.Y);
            int w = (int)Math.Round(dipWidth * scale.X);
            int h = (int)Math.Round(dipHeight * scale.Y);

            SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromRect([In] ref RECT lprc, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }
    }
}
