using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Launchpad
{
    /// <summary>Finds the wallpaper host window (Lively / Wallpaper Engine style WorkerW with a video child).</summary>
    internal static class Live
    {
        static string Cls(IntPtr h)
        {
            try
            {
                var sb = new StringBuilder(256);
                Native.GetClassName(h, sb, 256);
                return sb.ToString();
            }
            catch { return ""; }
        }

        static bool IsExplorerWindow(IntPtr h)
        {
            try
            {
                uint pid;
                Native.GetWindowProcessId(h, out pid);
                if (pid == 0) return false;
                using (Process p = Process.GetProcessById((int)pid))
                    return string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public static IntPtr FindHost()
        {
            IntPtr best = IntPtr.Zero;
            int bestScore = 0;
            try
            {
                int sw = Math.Max(1, Screen.PrimaryScreen.Bounds.Width);
                int sh = Math.Max(1, Screen.PrimaryScreen.Bounds.Height);
                Native.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    try
                    {
                        if (!Native.IsWindowVisible(h)) return true;
                        if (Cls(h) != "WorkerW") return true;
                        if (!IsExplorerWindow(h)) return true;

                        Native.RECT hr;
                        if (!Native.GetWindowRect(h, out hr)) return true;
                        int hw = hr.R - hr.L, hh = hr.B - hr.T;
                        if (hw < sw / 2 || hh < sh / 2) return true;

                        bool hasDefView = false;
                        int score = 0;
                        Native.EnumChildWindows(h, delegate(IntPtr c, IntPtr l2)
                        {
                            string cc = Cls(c);
                            if (cc == "SHELLDLL_DefView") { hasDefView = true; return true; }
                            if (!Native.IsWindowVisible(c)) return true;
                            string lc = cc.ToLowerInvariant();
                            if (lc.Contains("mpv") || lc.Contains("video") || lc.Contains("player")) score += 4;
                            else score += 1;
                            return true;
                        }, IntPtr.Zero);

                        if (hasDefView) return true;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = h;
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return bestScore > 0 ? best : IntPtr.Zero;
        }
    }

    /// <summary>
    /// Click-through window placed under the launcher that mirrors the live wallpaper video via a
    /// DWM thumbnail. It lives in the normal z-order band, directly below the pad (never TOPMOST),
    /// so any app that opens while the pad is up appears in front of both. Lively keeps playing
    /// untouched; the thumbnail is a read-only view.
    /// </summary>
    internal sealed class BackdropForm : Form
    {
        IntPtr thumb = IntPtr.Zero;
        IntPtr source = IntPtr.Zero;

        public BackdropForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = false;
            Text = "LaunchpadBackdrop";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.UserPaint, true);
            BackColor = Color.Black;
        }

        public bool Active { get { return thumb != IntPtr.Zero && source != IntPtr.Zero; } }

        /// <summary>True while the thumbnail source window still exists (Lively restarts replace it).</summary>
        public bool Alive { get { return source != IntPtr.Zero && Native.IsWindow(source); } }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000080 | 0x08000000 | 0x00000020; // TOOLWINDOW | NOACTIVATE | TRANSPARENT
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST -> HTTRANSPARENT
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void ShowFor(Rectangle r)
        {
            Bounds = r;
            if (!Visible) Visible = true;
            Native.SetWindowPos(Handle, Native.HWND_TOP, r.X, r.Y, r.Width, r.Height, 0x0010 | 0x0040); // NOACTIVATE | SHOWWINDOW
        }

        public bool AttachVideo(IntPtr host)
        {
            Detach();
            if (host == IntPtr.Zero || !Native.IsWindow(host)) return false;
            IntPtr id;
            int hr = Native.DwmRegisterThumbnail(Handle, host, out id);
            if (hr != 0 || id == IntPtr.Zero) return false;
            thumb = id;
            source = host;
            UpdateThumb();
            return true;
        }

        public void UpdateThumb()
        {
            if (thumb == IntPtr.Zero || source == IntPtr.Zero) return;
            try
            {
                Native.RECT cr;
                if (!Native.GetClientRect(source, out cr)) return;
                double sw = cr.R - cr.L, sh = cr.B - cr.T;
                double dw = ClientSize.Width, dh = ClientSize.Height;
                if (sw < 8 || sh < 8 || dw < 8 || dh < 8) return;

                // Exact 1:1 mapping: the wallpaper host's client area is the desktop. The thumbnail
                // shows the slice of desktop that lies behind the pad, mapped onto the pad's own
                // rectangle. What the glass shows through is then the very same pixels as the
                // desktop around the rounded corners - no scaled, centred crop that would put a
                // mismatched wedge of wallpaper in each corner.
                Rectangle b = Bounds;
                Screen scr = Screen.FromRectangle(b);
                double fx = sw / Math.Max(1, scr.Bounds.Width);
                double fy = sh / Math.Max(1, scr.Bounds.Height);
                Native.POINT org = new Native.POINT();
                org.X = 0; org.Y = 0;
                Native.ClientToScreen(source, ref org);

                double sl = (b.X - org.X) * fx, st = (b.Y - org.Y) * fy;
                double sw2 = b.Width * fx, sh2 = b.Height * fy;
                double cl = Math.Max(sl, cr.L), ct = Math.Max(st, cr.T);
                double crr = Math.Min(sl + sw2, cr.R), cbb = Math.Min(st + sh2, cr.B);
                if (crr <= cl || cbb <= ct) return;

                var p = new Native.DWM_THUMBNAIL_PROPERTIES();
                p.dwFlags = 0x1 | 0x2 | 0x4 | 0x8 | 0x10; // DEST | SRC | OPACITY | VISIBLE | SRCCLIENTONLY
                p.rcDestination = new Native.RECT
                {
                    L = (int)Math.Round((cl - sl) / sw2 * dw),
                    T = (int)Math.Round((ct - st) / sh2 * dh),
                    R = (int)Math.Round((crr - sl) / sw2 * dw),
                    B = (int)Math.Round((cbb - st) / sh2 * dh)
                };
                p.rcSource = new Native.RECT
                {
                    L = (int)Math.Round(cl),
                    T = (int)Math.Round(ct),
                    R = (int)Math.Round(crr),
                    B = (int)Math.Round(cbb)
                };
                p.opacity = 255;
                p.fVisible = 1;
                p.fSourceClientAreaOnly = 1;
                Native.DwmUpdateThumbnailProperties(thumb, ref p);
            }
            catch { }
        }

        public void Detach()
        {
            if (thumb != IntPtr.Zero)
            {
                try { Native.DwmUnregisterThumbnail(thumb); } catch { }
                thumb = IntPtr.Zero;
            }
            source = IntPtr.Zero;
        }

        public void HideBackdrop()
        {
            Detach();
            if (Visible) Visible = false;
        }
    }
}
