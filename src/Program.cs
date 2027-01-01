using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace Launchpad
{
    internal static class MouseHook
    {
        const int WH_MOUSE_LL = 14;
        const int WM_MBUTTONDOWN = 0x0207;
        const int WM_RBUTTONDOWN = 0x0204;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONDBLCLK = 0x0203;
        const int WM_LBUTTONUP = 0x0202;
        const int WM_RBUTTONUP = 0x0205;
        const int WM_MBUTTONUP = 0x0208;
        static int eatUp;
        static Native.LowLevelProc proc;
        static IntPtr hook = IntPtr.Zero;
        static IntPtr target;
        static Thread thread;
        public static bool HookOk;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT
        {
            public int X;
            public int Y;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr GetMessageExtraInfo();

        /// <summary>True when the last mouse message came from touch or pen (promoted-mouse signature).</summary>
        static bool IsTouchInput()
        {
            long ex = GetMessageExtraInfo().ToInt64();
            return (ex & 0xFFFFFF00L) == 0xFF515700L;
        }

        /// <summary>Middle 40% x 40% of the primary working area: the "middle of the screen" hit zone.</summary>
        static bool InMiddleZone(int x, int y)
        {
            System.Drawing.Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int zx = wa.Width / 5, zy = wa.Height / 5;
            return x >= wa.Left + zx && x <= wa.Right - zx && y >= wa.Top + zy && y <= wa.Bottom - zy;
        }

        public static void Start(IntPtr formHandle)
        {
            target = formHandle;
            thread = new Thread(delegate()
            {
                try
                {
                    proc = HookProc;
                    IntPtr hMod = Native.GetModuleHandle(null);
                    hook = Native.SetWindowsHookEx(WH_MOUSE_LL, proc, hMod, 0);
                    HookOk = hook != IntPtr.Zero;
                    Application.Run();
                }
                catch { }
            });
            thread.IsBackground = true;
            thread.Name = "LaunchpadMouseHook";
            thread.Start();
        }

        static IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode < 0) return Native.CallNextHookEx(hook, nCode, wParam, lParam);
                int msg = wParam.ToInt32();
                bool open = LaunchpadForm.OpenFlag;
                if (eatUp != 0 && msg == eatUp) { eatUp = 0; return (IntPtr)1; }
                if (msg == WM_MBUTTONDOWN)
                {
                    // While open: close it and swallow this middle click. While closed: open it and
                    // let the press pass through to the app underneath.
                    Native.PostMessage(target, LaunchpadForm.WM_TRIGGER, IntPtr.Zero, IntPtr.Zero);
                    if (open) { eatUp = WM_MBUTTONUP; return (IntPtr)1; }
                }
                else if (!open && (msg == WM_RBUTTONDOWN || msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK))
                {
                    MSLLHOOKSTRUCT m = (MSLLHOOKSTRUCT)System.Runtime.InteropServices.Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    long sig = m.dwExtraInfo.ToInt64();
                    bool touch = IsTouchInput() || (sig & 0xFFFFFF00L) == 0xFF515700L;
                    if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONDBLCLK)
                    {
                        // A tap on a touch screen / pen digitizer opens the pad and is swallowed.
                        if (!touch) return Native.CallNextHookEx(hook, nCode, wParam, lParam);
                        Native.PostMessage(target, LaunchpadForm.WM_TRIGGER, IntPtr.Zero, IntPtr.Zero);
                        eatUp = WM_LBUTTONUP;
                        return (IntPtr)1;
                    }
                    // Right-click in the middle of the screen opens the pad instead of the desktop menu.
                    if (touch) return Native.CallNextHookEx(hook, nCode, wParam, lParam);
                    if (InMiddleZone(m.X, m.Y))
                    {
                        Native.PostMessage(target, LaunchpadForm.WM_TRIGGER, IntPtr.Zero, IntPtr.Zero);
                        eatUp = WM_RBUTTONUP;
                        return (IntPtr)1;
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }
    }

    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls; } catch { }
            LaunchpadForm.DemoNowPlaying = HasArg(args, "--npdemo");
            bool boot = HasArg(args, "--boot");
            bool showNow = HasArg(args, "--show") || !boot;
            bool createdNew;
            using (var mtx = new Mutex(true, "Local\\Launchpad_SingleInstance_v1", out createdNew))
            {
                if (!createdNew)
                {
                    try { EventWaitHandle.OpenExisting("Local\\Launchpad_Show_v1").Set(); } catch { }
                    return;
                }
                try { WallpaperAudio.RestoreIfLeftMuted(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log(e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log(e.ExceptionObject as Exception); };

                var form = new LaunchpadForm();
                IntPtr h = form.Handle;
                MouseHook.Start(h);

                // Tray icon: a visible, clickable handle on the app. Left-click opens the pad.
                NotifyIcon tray = null;
                try
                {
                    ContextMenuStrip trayMenu = new ContextMenuStrip();
                    trayMenu.Items.Add("Open Launchpad", null, delegate(object s, EventArgs e)
                    {
                        Native.PostMessage(h, LaunchpadForm.WM_SHOWMSG, IntPtr.Zero, IntPtr.Zero);
                    });
                    trayMenu.Items.Add("Exit Launchpad", null, delegate(object s, EventArgs e)
                    {
                        try { tray.Visible = false; tray.Dispose(); } catch { }
                        Application.Exit();
                    });
                    tray = new NotifyIcon();
                    tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    tray.Text = "Launchpad - middle-click, right-click centre, or click here";
                    tray.ContextMenuStrip = trayMenu;
                    tray.MouseClick += delegate(object s, MouseEventArgs me)
                    {
                        if (me.Button == MouseButtons.Left)
                            Native.PostMessage(h, LaunchpadForm.WM_SHOWMSG, IntPtr.Zero, IntPtr.Zero);
                    };
                    tray.Visible = true;
                }
                catch { }

                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\Launchpad_Show_v1");
                var waiter = new Thread(delegate()
                {
                    while (true)
                    {
                        try { showEvent.WaitOne(); }
                        catch { break; }
                        try { Native.PostMessage(h, LaunchpadForm.WM_SHOWMSG, IntPtr.Zero, IntPtr.Zero); }
                        catch { }
                    }
                });
                waiter.IsBackground = true;
                waiter.Start();

                if (showNow) form.PostShow();
                Application.Run(new ApplicationContext());
            }
        }

        static bool HasArg(string[] args, string a)
        {
            foreach (string s in args)
                if (string.Equals(s, a, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), DateTime.Now.ToString("s") + " " + ex + "\r\n");
            }
            catch { }
        }
    }
}
