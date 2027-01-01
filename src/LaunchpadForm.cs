using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace Launchpad
{
    internal sealed partial class LaunchpadForm : Form
    {
        public const int WM_APP = 0x8000;
        public const int WM_TRIGGER = WM_APP + 1;
        public const int WM_SHOWMSG = WM_APP + 2;
        static LaunchpadForm current;

        /// <summary>True while the pad is on screen. Derived from the window itself, so the global
        /// mouse hook can never disagree with what is visible (a stale flag used to swallow every
        /// trigger until the app was restarted).</summary>
        public static bool OpenFlag
        {
            get
            {
                LaunchpadForm f = current;
                try { return f != null && f.Visible; } catch { return false; }
            }
        }

        const int Cols = 5, Rows = 5, PageSize = 25, AnimFrames = 8;

        static readonly string[] Pills = { "All", "Pinned", "Browsers", "Dev & AI", "Social", "Media", "Games", "Tools" };

        static readonly string[] Quotes = {
            "Simplicity is the ultimate sophistication.",
            "The best way to predict the future is to invent it.",
            "Make it simple, but significant.",
            "Well begun is half done.",
            "First, solve the problem. Then, write the code.",
            "Design is intelligence made visible."
        };

        sealed class Hot
        {
            public RectangleF R;
            public Action Click;
            public Action<Point> RightClick;
            public int Cursor; // 0 default, 1 hand, 2 ibeam
        }

        sealed class MItem
        {
            public string Text;
            public Action Act;
            public bool Check;
            public bool Slot;
            public bool Sep;
        }

        sealed class MenuState
        {
            public string Kind;
            public List<MItem> Items = new List<MItem>();
            public RectangleF Anchor;
            public bool AlignRight;
            public RectangleF Rect;
            public List<RectangleF> Rects = new List<RectangleF>();
        }

        Settings set;
        List<AppEntry> library = new List<AppEntry>();
        Dictionary<string, AppEntry> libIndex = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        bool scanDone;
        DateTime scanAt = DateTime.MinValue;
        int scanGen;

        bool showWidgets;
        bool libraryMode;
        string pill = "All";
        string search = "";
        int page;
        int hoverHot = -1;
        MenuState menu;
        PointF lastMouse = new PointF(-10, -10);

        readonly List<Hot> hots = new List<Hot>();

        // visuals
        float s = 1f;
        Fonts fonts;
        Bitmap bgFull, bgBlur;
        int bgW, bgH;
        Bitmap frame;
        Graphics frameG;
        IntPtr frameDib;      // 32bpp DIB section the frame is drawn straight into
        IntPtr frameBits;     // its pixel memory (top-down, premultiplied 32bpp)
        float edgeRadNow = 34f;
        byte[] aaRow;
        IntPtr frameDc;       // memory DC holding it
        BackdropForm backdrop;
        bool liveActive;
        int animFrame = AnimFrames;
        Timer animTimer, secTimer;
        RectangleF pulseRect;
        int pulseFrame = 8;
        Timer pulseTimer;
        int tick;
        int quoteIdx = -1;
        DateTime shownAt = DateTime.MinValue;
        bool suppressDeactivate;
        volatile bool reallyExit;
        bool hiding;

        // live data
        MediaInfo media;
        int mediaGen;
        int weatherBusy;
        DateTime weatherAt = DateTime.MinValue;
        int discoverOffset;

        float margin, colW;

        public LaunchpadForm()
        {
            current = this;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = false;   // normal band, raised above the backdrop only: new apps always open in front
            KeyPreview = true;
            AllowDrop = true;
            Text = "Launchpad";
            Cursor = Cursors.Default;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

            set = Settings.Load();
            showWidgets = set.Widgets;
            libraryMode = set.LibraryMode;

            animTimer = new Timer();
            animTimer.Interval = 16;
            animTimer.Tick += delegate(object o, EventArgs e)
            {
                animFrame++;
                if (animFrame >= AnimFrames) { animFrame = AnimFrames; animTimer.Stop(); }
                Redraw();
            };

            secTimer = new Timer();
            secTimer.Interval = 1000;
            secTimer.Tick += secTimer_Tick;

            // click feedback: a short white pulse over the pressed control
            pulseTimer = new Timer();
            pulseTimer.Interval = 16;
            pulseTimer.Tick += delegate(object o, EventArgs e)
            {
                pulseFrame++;
                if (pulseFrame >= 8) { pulseFrame = 8; pulseTimer.Stop(); }
                Redraw();
            };

            InitNowPlaying();
            StartScan();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED (per-pixel alpha, updated via UpdateLayeredWindow)
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW (no alt-tab entry)
                return cp;
            }
        }

        // ------------------------------------------------------------------ scanning

        void StartScan()
        {
            scanAt = DateTime.Now;
            int gen = Interlocked.Increment(ref scanGen);
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<AppEntry> list;
                try { list = AppLibrary.Scan(); } catch { list = new List<AppEntry>(); }
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate { if (gen == scanGen) OnScanDone(list); }));
                }
                catch { }
            });
        }

        void OnScanDone(List<AppEntry> list)
        {
            // custom apps the user added by hand (Add app / drag & drop)
            foreach (CustomApp c in set.CustomApps)
            {
                if (c == null || string.IsNullOrEmpty(c.Target)) continue;
                bool exists = File.Exists(c.Target) || Directory.Exists(c.Target);
                if (!exists) continue;
                string key = "t:" + c.Target.ToLowerInvariant() + "|" + (c.Args ?? "").ToLowerInvariant();
                bool dup = false;
                foreach (AppEntry a in list)
                    if (string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (dup) continue;
                var e = new AppEntry
                {
                    Name = string.IsNullOrEmpty(c.Name) ? Path.GetFileNameWithoutExtension(c.Target) : c.Name,
                    Key = key,
                    Target = c.Target,
                    Args = c.Args ?? "",
                    IconLoc = string.IsNullOrEmpty(c.IconLoc) ? null : c.IconLoc
                };
                e.Category = AppLibrary.Categorize(e.Name, e.Target, e.Args);
                list.Add(e);
            }

            library = list;
            libIndex.Clear();
            foreach (AppEntry a in list) libIndex[a.Key] = a;
            scanDone = true;
            if (!set.Initialized)
            {
                List<string> pins = AppLibrary.ChooseDefaultPins(library, 25);
                set.SetPinned(pins);
                set.Initialized = true;
                set.Save();
            }
            if (Visible) Redraw();
        }

        List<AppEntry> PinnedApps()
        {
            var list = new List<AppEntry>();
            foreach (string k in set.PinnedKeys())
            {
                AppEntry a;
                if (libIndex.TryGetValue(k, out a)) list.Add(a);
            }
            return list;
        }

        List<AppEntry> VisibleApps()
        {
            string q = search.Trim().ToLowerInvariant();
            if (q.Length > 0)
            {
                var hits = new List<AppEntry>();
                foreach (AppEntry a in library)
                    if (a.Name.ToLowerInvariant().Contains(q)) hits.Add(a);
                hits.Sort(delegate(AppEntry x, AppEntry y)
                {
                    int sx = x.Name.ToLowerInvariant().StartsWith(q) ? 0 : 1;
                    int sy = y.Name.ToLowerInvariant().StartsWith(q) ? 0 : 1;
                    if (sx != sy) return sx - sy;
                    return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
                });
                return hits;
            }

            if (pill == "Pinned") return PinnedApps();

            List<AppEntry> src;
            if (libraryMode)
            {
                src = new List<AppEntry>(library);
                src.Sort(delegate(AppEntry x, AppEntry y) { return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase); });
            }
            else src = PinnedApps();

            if (pill != "All")
            {
                var filtered = new List<AppEntry>();
                foreach (AppEntry a in src)
                    if (a.Category == pill) filtered.Add(a);
                return filtered;
            }
            return src;
        }

        // ------------------------------------------------------------------ show / hide

        public void PostShow()
        {
            try { Native.PostMessage(Handle, WM_SHOWMSG, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        public void TogglePad()
        {
            if (Visible) HidePad();
            else ShowPad();
        }

        public void ShowPad()
        {
            if (Visible || hiding) return;
            suppressDeactivate = true;
            try
            {
                Rectangle bounds = WorkRect();
                if (bounds.Width < 200 || bounds.Height < 200) bounds = Screen.PrimaryScreen.Bounds;
                Bounds = bounds;
                search = "";
                pill = "All";
                page = 0;
                hoverHot = -1;
                menu = null;
                quoteIdx = (quoteIdx + 1 + new Random().Next(3)) % Quotes.Length;
                animFrame = 0;
                npDismissed = "";

                PrepareBackground();
                EnsureLive();

                Visible = true;
                RaiseAboveBackdrop();   // normal z-order band: top of the normal stack, above the backdrop
                Activate();
                Native.ForceForeground(Handle);
                Focus();
                animTimer.Start();
                secTimer.Start();
                shownAt = DateTime.Now;
                if ((DateTime.Now - weatherAt).TotalMinutes > 20) FetchWeather();
                if (DemoNowPlaying) DemoSeed(); else PollMedia();
                if (scanDone && (DateTime.Now - scanAt).TotalMinutes > 5) StartScan();
                Render();
            }
            catch (Exception ex) { LogError(ex); }
            finally { suppressDeactivate = false; }
        }

        /// <summary>Keep the pad just above its own backdrop window in the normal z-order band.
        /// Nothing is TOPMOST: any window that opens while the pad is up lands in front of it.</summary>
        void RaiseAboveBackdrop()
        {
            try
            {
                if (!Visible) return;
                Native.SetWindowPos(Handle, Native.HWND_TOP, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // NOSIZE|NOMOVE|NOACTIVATE
            }
            catch { }
        }

        public void HidePad()
        {
            if (!Visible || hiding) return;
            hiding = true;
            try
            {
                menu = null;
                ShutdownNowPlaying();
                animTimer.Stop();
                secTimer.Stop();
                try { pulseTimer.Stop(); } catch { }
                pulseFrame = 8;
                Interlocked.Increment(ref mediaGen);
                Visible = false;
                StopLive();
                DisposeBackground();
                try
                {
                    GC.Collect();
                    Native.EmptyWorkingSet(Native.GetCurrentProcess());
                }
                catch { }
            }
            catch { }
            finally { hiding = false; }
        }

        void DisposeBackground()
        {
            if (bgFull != null) { bgFull.Dispose(); bgFull = null; }
            if (bgBlur != null) { bgBlur.Dispose(); bgBlur = null; }
            DisposeFrame();
        }

        /// <summary>Working area of the primary screen: never covers the taskbar (or any docked app bar).</summary>
        Rectangle WorkRect()
        {
            Rectangle sb = Screen.PrimaryScreen.Bounds;
            Rectangle r = Rectangle.Intersect(sb, Screen.PrimaryScreen.WorkingArea);
            if (r.Width < 200 || r.Height < 200) r = sb;
            try
            {
                IntPtr tb = Native.FindWindow("Shell_TrayWnd", null);
                if (tb != IntPtr.Zero)
                {
                    Native.RECT t;
                    if (Native.GetWindowRect(tb, out t))
                    {
                        int tw = t.R - t.L, th = t.B - t.T;
                        if (tw > 0 && th > 0 && (tw < sb.Width / 2 || th < sb.Height / 2))
                        {
                            Rectangle tr = Rectangle.FromLTRB(t.L, t.T, t.R, t.B);
                            Rectangle inter = Rectangle.Intersect(r, tr);
                            if (inter.Width > 0 && inter.Height > 0)
                            {
                                // WorkingArea did not exclude it: carve it out explicitly.
                                if (tr.Left >= sb.Left + sb.Width / 2) r.Width = Math.Max(200, tr.Left - r.Left);                // right edge
                                else if (tr.Right <= sb.Left + sb.Width / 2) { int left = Math.Max(r.Left, tr.Right); r.Width = Math.Max(200, r.Right - left); r.X = left; } // left edge
                                else if (tr.Top >= sb.Top + sb.Height / 2) r.Height = Math.Max(200, tr.Top - r.Top);              // bottom edge
                                else if (tr.Bottom <= sb.Top + sb.Height / 2) { int top = Math.Max(r.Top, tr.Bottom); r.Height = Math.Max(200, r.Bottom - top); r.Y = top; }  // top edge
                            }
                        }
                    }
                }
            }
            catch { }
            return r;
        }

        // ------------------------------------------------------------------ live wallpaper backdrop (Lively)

        bool WantLive { get { return set.BackgroundMode == "live"; } }

        void StartLive()
        {
            StopLive();
            try
            {
                IntPtr host = Live.FindHost();
                if (host == IntPtr.Zero) return;
                if (backdrop == null) backdrop = new BackdropForm();
                backdrop.ShowFor(Bounds);
                if (!backdrop.AttachVideo(host))
                {
                    backdrop.HideBackdrop();
                    return;
                }
                liveActive = true;
                RaiseAboveBackdrop();   // the backdrop was just raised to the top of the band: put the pad back on top
            }
            catch { liveActive = false; }
        }

        void StopLive()
        {
            liveActive = false;
            try { if (backdrop != null) backdrop.HideBackdrop(); } catch { }
        }

        /// <summary>Live mode keeps the backdrop window alive; if the wallpaper host vanished, reconnect or fall back to artwork.</summary>
        void EnsureLive()
        {
            if (!WantLive)
            {
                if (liveActive) StopLive();
                return;
            }
            if (liveActive && backdrop != null && backdrop.Active && backdrop.Alive) return;
            StartLive();
            if (!liveActive && bgFull == null) BuildBackground();
            if (liveActive && bgFull != null) DisposeBackground();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!Visible || suppressDeactivate || hiding) return;
            if ((DateTime.Now - shownAt).TotalMilliseconds < 450) return;
            // The live backdrop bouncing activation inside this process is not the user leaving the pad.
            try
            {
                uint fgPid;
                Native.GetWindowProcessId(Native.GetForegroundWindow(), out fgPid);
                if (fgPid != 0 && fgPid == (uint)Process.GetCurrentProcess().Id) return;
            }
            catch { }
            HidePad();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HidePad();
                return;
            }
            base.OnFormClosing(e);
        }

        public void ExitApp()
        {
            reallyExit = true;
            HidePad();
            Application.Exit();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_TRIGGER) { TogglePad(); return; }
            if (m.Msg == WM_SHOWMSG) { ShowPad(); return; }
            base.WndProc(ref m);
        }

        // ------------------------------------------------------------------ timers

        void secTimer_Tick(object sender, EventArgs e)
        {
            if (!Visible) return;
            tick++;
            if (WantLive && (backdrop == null || !backdrop.Active || !backdrop.Alive))
            {
                EnsureLive();
            }
            if (tick % 2 == 0) PollMedia();   // while the layer is open its own 60 fps timer polls twice a second
            if (showWidgets && (DateTime.Now - weatherAt).TotalMinutes > 20 && weatherBusy == 0) FetchWeather();
            if (tick % 30 == 0 && (DateTime.Now - scanAt).TotalMinutes > 5) StartScan();
            Redraw();
        }

        void PollMedia()
        {
            if (DemoNowPlaying) return;
            int gen = Interlocked.Increment(ref mediaGen);
            ThreadPool.QueueUserWorkItem(delegate
            {
                MediaInfo mi = null;
                try { mi = Media.Query(); } catch { }
                if (mi == null) mi = new MediaInfo();
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate
                        {
                            if (gen != mediaGen || !Visible) return;
                            MediaInfo prev = media;
                            bool changed = prev == null || prev.Available != mi.Available || prev.Playing != mi.Playing
                                           || prev.Title != mi.Title || prev.Artist != mi.Artist;
                            AdoptMedia(mi);
                            if (changed && !npOpen) Redraw();
                        }));
                }
                catch { }
            });
        }

        void MediaCommand(int cmd)
        {
            int gen = mediaGen;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                try { ok = Media.Command(cmd); } catch { }
                if (!ok)
                {
                    try { Media.SendMediaKey(cmd); } catch { }
                }
                Thread.Sleep(350);
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate { if (Visible && gen == mediaGen) PollMedia(); }));
                }
                catch { }
            });
        }

        void FetchWeather()
        {
            if (Interlocked.Exchange(ref weatherBusy, 1) == 1) return;
            Weather.FetchAsync(delegate(string res)
            {
                Interlocked.Exchange(ref weatherBusy, 0);
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate
                        {
                            weatherAt = DateTime.Now;
                            if (res != null && res.Length > 0 && res != set.WeatherText)
                            {
                                set.WeatherText = res;
                                set.Save();
                            }
                            if (Visible) Redraw();
                        }));
                }
                catch { }
            });
        }

        // ------------------------------------------------------------------ background

        void PrepareBackground()
        {
            DisposeBackground();
            StopLive();
            if (WantLive) StartLive();
            if (!liveActive) BuildBackground();
        }

        void BuildBackground()
        {
            DisposeBackground();
            int W = ClientSize.Width, H = ClientSize.Height;
            if (W < 10 || H < 10) return;
            Image src = null;
            bool isSnapshot = false;
            try
            {
                switch (set.BackgroundMode)
                {
                    case "snapshot":
                        src = CaptureScreen(W, H);
                        isSnapshot = src != null;
                        break;
                    case "file":
                        if (!string.IsNullOrEmpty(set.BackgroundPath) && File.Exists(set.BackgroundPath))
                            src = LoadImageFile(set.BackgroundPath);
                        break;
                    case "wallpaper":
                        string wp = WallpaperPath();
                        if (wp != null) src = LoadImageFile(wp);
                        break;
                }
            }
            catch { src = null; }
            if (src == null)
            {
                try
                {
                    using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("bg-default.jpg"))
                        if (st != null) src = LoadImageStream(st);
                }
                catch { src = null; }
            }
            if (src == null) return;

            try
            {
                bgFull = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(bgFull))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float scale = Math.Max((float)W / src.Width, (float)H / src.Height);
                    float dw = src.Width * scale, dh = src.Height * scale;
                    g.DrawImage(src, (W - dw) / 2f, (H - dh) / 2f, dw, dh);
                }
                bgW = W; bgH = H;
                bgBlur = new Bitmap(Math.Max(1, W / 8), Math.Max(1, H / 8), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(bgBlur))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(bgFull, 0, 0, bgBlur.Width, bgBlur.Height);
                }
                if (isSnapshot)
                {
                    using (Graphics g = Graphics.FromImage(bgFull))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        g.DrawImage(bgBlur, 0, 0, W, H);
                    }
                }
            }
            catch { DisposeBackground(); }
            finally
            {
                if (src != null) src.Dispose();
            }
        }

        Bitmap CaptureScreen(int W, int H)
        {
            try
            {
                var bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(Bounds.X, Bounds.Y, 0, 0, new Size(W, H), CopyPixelOperation.SourceCopy);
                return bmp;
            }
            catch { return null; }
        }

        static Image LoadImageFile(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            using (var ms = new MemoryStream(bytes))
            using (Image img = Image.FromStream(ms))
                return new Bitmap(img);
        }

        static Image LoadImageStream(Stream st)
        {
            using (Image img = Image.FromStream(st))
                return new Bitmap(img);
        }

        static string WallpaperPath()
        {
            try
            {
                string p = null;
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                    if (k != null) p = k.GetValue("WallPaper") as string;
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                string t = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
                if (File.Exists(t)) return t;
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------ input

        int HitTest(Point p)
        {
            for (int i = hots.Count - 1; i >= 0; i--)
                if (hots[i].R.Contains(p)) return i;
            return -1;
        }

        int MenuIndexAt(PointF p)
        {
            if (menu == null) return -1;
            for (int i = 0; i < menu.Rects.Count; i++)
            {
                if (menu.Rects[i].Width <= 0) continue;
                if (menu.Rects[i].Contains(p)) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            lastMouse = new PointF(e.X, e.Y);
            if (menu != null)
            {
                int mi = MenuIndexAt(lastMouse);
                Cursor = (mi >= 0 && !menu.Items[mi].Sep) ? Cursors.Hand : Cursors.Default;
                Redraw();
                return;
            }
            int h = HitTest(e.Location);
            if (h != hoverHot)
            {
                hoverHot = h;
                Cursor = h >= 0 ? (hots[h].Cursor == 2 ? Cursors.IBeam : (hots[h].Cursor == 1 ? Cursors.Hand : Cursors.Default)) : Cursors.Default;
                Redraw();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            // the click that opened the pad must not land on it (the tail of a tap or a click
            // whose release arrives after the pad appeared)
            if ((DateTime.Now - shownAt).TotalMilliseconds < 320) return;
            PointF pt = new PointF(e.X, e.Y);
            if (menu != null)
            {
                if (e.Button == MouseButtons.Right) { CloseMenu(); return; }
                if (e.Button != MouseButtons.Left) return;
                if (menu.Rect.Width > 0 && !menu.Rect.Contains(pt)) { CloseMenu(); return; }
                int mi = MenuIndexAt(pt);
                if (mi >= 0 && !menu.Items[mi].Sep)
                {
                    Action act = menu.Items[mi].Act;
                    CloseMenu();
                    if (act != null) act();
                }
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                int h = HitTest(e.Location);
                if (h >= 0)
                {
                    Pulse(hots[h].R);
                    Action c = hots[h].Click;
                    if (c != null) c();
                }
                else HidePad();   // empty left click closes the pad from the grid and from the lyrics layer alike
            }
            else if (e.Button == MouseButtons.Right)
            {
                int h = HitTest(e.Location);
                if (h >= 0 && hots[h].RightClick != null) hots[h].RightClick(e.Location);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (npOpen) return;
            if (menu != null) return;
            if (e.Delta > 0) SetPage(page - 1);
            else if (e.Delta < 0) SetPage(page + 1);
        }

        void SetPage(int p)
        {
            List<AppEntry> apps = VisibleApps();
            int pages = Math.Max(1, (apps.Count + PageSize - 1) / PageSize);
            if (p < 0) p = 0;
            if (p > pages - 1) p = pages - 1;
            if (p != page) { page = p; hoverHot = -1; Redraw(); }
        }

        void LaunchFirst()
        {
            List<AppEntry> apps = VisibleApps();
            int i = page * PageSize;
            if (i < apps.Count) LaunchApp(apps[i]);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (npOpen) { NowPlayingKey(e); e.Handled = true; return; }
            if (menu != null && e.KeyCode == Keys.Escape) { CloseMenu(); e.Handled = true; return; }
            if (e.KeyCode == Keys.Escape)
            {
                if (search.Length > 0) { search = ""; page = 0; hoverHot = -1; Redraw(); }
                else HidePad();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Back)
            {
                if (search.Length > 0) { search = search.Substring(0, search.Length - 1); page = 0; hoverHot = -1; Redraw(); }
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                if (menu == null) LaunchFirst();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.PageUp) { SetPage(page - 1); e.Handled = true; }
            else if (e.KeyCode == Keys.Right || e.KeyCode == Keys.PageDown) { SetPage(page + 1); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.V)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string t = Clipboard.GetText();
                        if (!string.IsNullOrEmpty(t))
                        {
                            t = t.Replace("\r", " ").Replace("\n", " ").Trim();
                            if (t.Length > 40) t = t.Substring(0, 40);
                            search = t; page = 0; hoverHot = -1; Redraw();
                        }
                    }
                }
                catch { }
                e.Handled = true;
            }
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (npOpen) return;
            char ch = e.KeyChar;
            if (ch >= 32 && ch != 127)
            {
                if (search.Length < 40) { search += ch; page = 0; hoverHot = -1; Redraw(); }
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------------ actions

        void LaunchApp(AppEntry app)
        {
            HidePad();
            app.Launch();
        }

        // ------------------------------------------------------------------ add / remove apps

        static string KeyFor(string target, string args)
        {
            return "t:" + (target ?? "").ToLowerInvariant() + "|" + (args ?? "").ToLowerInvariant();
        }

        void PinKey(string key)
        {
            List<string> keys = set.PinnedKeys();
            if (!keys.Contains(key)) { keys.Add(key); set.SetPinned(keys); }
        }

        void PinApp(AppEntry app)
        {
            PinKey(app.Key);
            set.Save();
            hoverHot = -1;
            Redraw();
        }

        /// <summary>Removes an app from the Launchpad: unpins it, and deletes it outright if it was added by hand.</summary>
        void RemoveApp(AppEntry app)
        {
            List<string> keys = set.PinnedKeys();
            keys.RemoveAll(delegate(string k) { return string.Equals(k, app.Key, StringComparison.OrdinalIgnoreCase); });
            set.SetPinned(keys);

            bool custom = false;
            for (int i = set.CustomApps.Count - 1; i >= 0; i--)
            {
                CustomApp c = set.CustomApps[i];
                if (string.Equals(KeyFor(c.Target, c.Args), app.Key, StringComparison.OrdinalIgnoreCase))
                {
                    set.CustomApps.RemoveAt(i);
                    custom = true;
                }
            }
            if (custom)
            {
                library.RemoveAll(delegate(AppEntry a) { return string.Equals(a.Key, app.Key, StringComparison.OrdinalIgnoreCase); });
                libIndex.Remove(app.Key);
            }
            set.Save();
            hoverHot = -1;
            menu = null;
            Redraw();
        }

        bool AddAppFile(string f)
        {
            try
            {
                if (string.IsNullOrEmpty(f) || !File.Exists(f)) return false;
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string target = "", args = "", iconLoc = "", lnk = "";
                if (ext == ".lnk")
                {
                    lnk = f;
                    AppLibrary.ResolveShortcut(f, out target, out args, out iconLoc);
                }
                else target = f;
                if (string.IsNullOrEmpty(target)) return false;
                if (!target.StartsWith("shell:") && !target.StartsWith("{") && !File.Exists(target) && !Directory.Exists(target)) return false;

                string name = Path.GetFileNameWithoutExtension(f);
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                name = name.Trim();
                if (name.Length == 0) return false;

                string key = KeyFor(target, args);
                AppEntry existing;
                if (libIndex.TryGetValue(key, out existing)) { PinKey(existing.Key); return true; }

                set.CustomApps.Add(new CustomApp { Name = name, Target = target, Args = args, IconLoc = iconLoc });
                var e = new AppEntry
                {
                    Name = name,
                    Key = key,
                    Target = target,
                    Args = args,
                    IconLoc = string.IsNullOrEmpty(iconLoc) ? null : iconLoc,
                    LnkPath = lnk
                };
                e.Category = AppLibrary.Categorize(e.Name, e.Target, e.Args);
                library.Add(e);
                libIndex[key] = e;
                PinKey(key);
                return true;
            }
            catch { return false; }
        }

        bool AddAppFiles(string[] files)
        {
            if (files == null || files.Length == 0) return false;
            bool changed = false;
            foreach (string f in files)
                if (AddAppFile(f)) changed = true;
            if (changed)
            {
                set.Save();
                hoverHot = -1;
                Redraw();
            }
            return changed;
        }

        void PickApps()
        {
            suppressDeactivate = true;
            try
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title = "Add apps to Launchpad";
                    dlg.Filter = "Apps and shortcuts (*.exe;*.lnk;*.bat;*.cmd;*.url;*.msc)|*.exe;*.lnk;*.bat;*.cmd;*.url;*.msc|All files (*.*)|*.*";
                    dlg.CheckFileExists = true;
                    dlg.Multiselect = true;
                    DialogResult r = dlg.ShowDialog(this);
                            if (r == DialogResult.OK)
                        AddAppFiles(dlg.FileNames);
                }
            }
            catch { }
            finally { suppressDeactivate = false; }
            RefocusAfterDialog();
        }

        void RefocusAfterDialog()
        {
            if (!Visible) return;
            try
            {
                Activate();
                Native.ForceForeground(Handle);
                Focus();
                Redraw();
            }
            catch { }
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            try
            {
                e.Effect = (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)) ? DragDropEffects.Copy : DragDropEffects.None;
            }
            catch { e.Effect = DragDropEffects.None; }
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            try
            {
                string[] files = e.Data != null ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
                if (files != null) AddAppFiles(files);
            }
            catch { }
        }

        void OpenLocation(AppEntry app)
        {
            try
            {
                string f = (!string.IsNullOrEmpty(app.Target) && File.Exists(app.Target)) ? app.Target : app.LnkPath;
                if (!string.IsNullOrEmpty(f) && File.Exists(f))
                    Process.Start("explorer.exe", "/select,\"" + f + "\"");
            }
            catch { }
        }

        void CloseMenu()
        {
            menu = null;
            hoverHot = -1;
            Redraw();
        }

        void ToggleMenu(string kind, List<MItem> items, RectangleF anchor)
        {
            if (menu != null && menu.Kind == kind) { CloseMenu(); return; }
            menu = new MenuState { Kind = kind, Items = items, Anchor = anchor, AlignRight = true };
            hoverHot = -1;
            Redraw();
        }

        void OnBarButton(int idx, RectangleF r)
        {
            if (idx == 0)
            {
                libraryMode = !libraryMode;
                set.LibraryMode = libraryMode;
                set.Save();
                page = 0; hoverHot = -1; menu = null;
                Redraw();
            }
            else if (idx == 1)
            {
                var items = new List<MItem>();
                items.Add(new MItem { Text = "Live wallpaper (Lively)", Slot = true, Check = set.BackgroundMode == "live", Act = delegate { SetBackgroundMode("live", null); } });
                items.Add(new MItem { Text = "Built-in artwork", Slot = true, Check = set.BackgroundMode == "art", Act = delegate { SetBackgroundMode("art", null); } });
                items.Add(new MItem { Text = "Choose image...", Slot = true, Check = set.BackgroundMode == "file", Act = PickBackground });
                items.Add(new MItem { Text = "Current desktop wallpaper", Slot = true, Check = set.BackgroundMode == "wallpaper", Act = delegate { SetBackgroundMode("wallpaper", null); } });
                items.Add(new MItem { Text = "Desktop snapshot (blurred)", Slot = true, Check = set.BackgroundMode == "snapshot", Act = delegate { SetBackgroundMode("snapshot", null); } });
                ToggleMenu("background", items, r);
            }
            else if (idx == 2)
            {
                showWidgets = !showWidgets;
                set.Widgets = showWidgets;
                set.Save();
                menu = null; hoverHot = -1;
                Redraw();
            }
            else if (idx == 3)
            {
                // Lyrics tab: opens the Now Playing / lyrics layer (works with nothing playing too)
                if (media == null || !media.Available)
                {
                    PollMedia();
                    media = new MediaInfo { Available = true, Playing = false };
                    npKey = ""; npLrc = new Lyrics { Note = "Nothing playing right now" };
                }
                menu = null;
                EnterNowPlaying();
            }
            else if (idx == 4)
            {
                var items = new List<MItem>();
                items.Add(new MItem { Text = "Lock", Act = delegate { HidePad(); try { Native.LockWorkStation(); } catch { } } });
                items.Add(new MItem { Text = "Sleep", Act = delegate { HidePad(); try { Native.SetSuspendState(false, false, false); } catch { } } });
                items.Add(new MItem { Text = "Sign out", Act = delegate { HidePad(); RunShell("shutdown.exe", "/l"); } });
                items.Add(new MItem { Text = "Restart", Act = delegate { HidePad(); RunShell("shutdown.exe", "/r /t 0"); } });
                items.Add(new MItem { Text = "Shut down", Act = delegate { HidePad(); RunShell("shutdown.exe", "/s /t 0"); } });
                items.Add(new MItem { Sep = true });
                items.Add(new MItem { Text = "Exit Launchpad", Act = delegate { ExitApp(); } });
                ToggleMenu("power", items, r);
            }
        }

        static void RunShell(string file, string args)
        {
            try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden }); }
            catch { }
        }

        void SetBackgroundMode(string mode, string path)
        {
            set.BackgroundMode = mode;
            if (path != null) set.BackgroundPath = path;
            set.Save();
            suppressDeactivate = true;
            try
            {
                DisposeBackground();
                if (Visible) PrepareBackground();
            }
            finally { suppressDeactivate = false; }
            hoverHot = -1;
            Redraw();
            if (Visible) RefocusAfterDialog();
        }

        void PickBackground()
        {
            suppressDeactivate = true;
            try
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title = "Choose background image";
                    dlg.Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif";
                    dlg.CheckFileExists = true;
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        try
                        {
                            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                            if (ext == "") ext = ".jpg";
                            Directory.CreateDirectory(Settings.Dir);
                            string dest = Path.Combine(Settings.Dir, "background" + ext);
                            File.Copy(dlg.FileName, dest, true);
                            SetBackgroundMode("file", dest);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            finally { suppressDeactivate = false; }
            if (Visible)
            {
                Activate();
                Native.ForceForeground(Handle);
                Focus();
                Redraw();
            }
        }

        void ShowAppMenu(AppEntry app, Point pt)
        {
            var items = new List<MItem>();
            AppEntry captured = app;
            items.Add(new MItem { Text = "Open", Act = delegate { LaunchApp(captured); } });
            bool pinned = set.PinnedKeys().Contains(app.Key);
            if (pinned)
                items.Add(new MItem { Text = "Remove from Launchpad", Act = delegate { RemoveApp(captured); } });
            else
                items.Add(new MItem { Text = "Add to Launchpad", Act = delegate { PinApp(captured); } });
            string f = (!string.IsNullOrEmpty(app.Target) && File.Exists(app.Target)) ? app.Target : app.LnkPath;
            if (!string.IsNullOrEmpty(f) && File.Exists(f))
                items.Add(new MItem { Text = "Open file location", Act = delegate { OpenLocation(captured); } });
            menu = new MenuState { Kind = "app", Items = items, Anchor = new RectangleF(pt.X, pt.Y, 0, 0), AlignRight = false };
            hoverHot = -1;
            Redraw();
        }

        // ------------------------------------------------------------------ painting

        static Color C(int a, int r, int g, int b) { return Color.FromArgb(a, r, g, b); }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        // Layered (UpdateLayeredWindow) windows never get a useful WM_PAINT, so every state change
        // repaints synchronously through Redraw() instead of Invalidate().
        protected override void OnPaint(PaintEventArgs e) { }

        void Redraw()
        {
            if (!Visible || IsDisposed) return;
            try { Render(); }
            catch (Exception ex) { LogError(ex); }
        }

        /// <summary>Runs the click feedback pulse on a control rectangle.</summary>
        void Pulse(RectangleF r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            pulseRect = r;
            pulseFrame = 0;
            pulseTimer.Start();
        }

        static void LogError(Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.AppendAllText(Path.Combine(Settings.Dir, "error.log"), DateTime.Now.ToString("s") + " " + ex + "\r\n");
            }
            catch { }
        }

        void DisposeFrame()
        {
            if (frameG != null) { frameG.Dispose(); frameG = null; }
            if (frame != null) { frame.Dispose(); frame = null; }
            if (frameDc != IntPtr.Zero) { Native.DeleteDC(frameDc); frameDc = IntPtr.Zero; }
            if (frameDib != IntPtr.Zero) { Native.DeleteObject(frameDib); frameDib = IntPtr.Zero; }
            frameBits = IntPtr.Zero;
        }

        /// <summary>The frame is one persistent 32bpp DIB section: GDI+ draws into its memory and the
        /// same handle goes straight to UpdateLayeredWindow. The old path converted the GDI+ bitmap
        /// with GetHbitmap on every present, which cost 15-20 ms a frame during the lyric animation.</summary>
        void EnsureFrame(int W, int H)
        {
            if (frame != null && frameG != null && frame.Width == W && frame.Height == H) return;
            DisposeFrame();
            var bi = new Native.BITMAPINFO();
            bi.bmiHeader.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = W;
            bi.bmiHeader.biHeight = -H;             // top-down
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;
            bi.bmiHeader.biCompression = 0;         // BI_RGB
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr bits = IntPtr.Zero;
            frameDib = Native.CreateDIBSection(screenDc, ref bi, 0, out bits, IntPtr.Zero, 0);
            frameDc = Native.CreateCompatibleDC(screenDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
            frameBits = bits;
            if (frameDib != IntPtr.Zero && bits != IntPtr.Zero)
            {
                frame = new Bitmap(W, H, W * 4, System.Drawing.Imaging.PixelFormat.Format32bppPArgb, bits);
                frameG = Graphics.FromImage(frame);
                if (frameG != null) frameG.Clear(Color.FromArgb(0, 0, 0, 0));
            }
            else
            {
                // fallback: plain managed bitmap (Present converts it per frame)
                frame = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                frameG = Graphics.FromImage(frame);
            }
        }

        /// <summary>Hands the premultiplied ARGB frame to DWM as a per-pixel-alpha layered window.</summary>
        void Present()
        {
            if (frame == null || !IsHandleCreated) return;
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            try
            {
                bool direct = frameDib != IntPtr.Zero && frameDc != IntPtr.Zero;
                if (direct)
                {
                    frameG.Flush(FlushIntention.Sync);    // push pending GDI+ ops into the DIB before DWM reads it
                    AaCorners();
                    memDc = frameDc;
                }
                else
                {
                    memDc = Native.CreateCompatibleDC(screenDc);
                    hBmp = frame.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
                }
                IntPtr sel = Native.SelectObject(memDc, direct ? frameDib : hBmp);
                var dst = new Native.POINT(); dst.X = Bounds.X; dst.Y = Bounds.Y;
                var size = new Native.SIZE(); size.cx = frame.Width; size.cy = frame.Height;
                var src = new Native.POINT(); src.X = 0; src.Y = 0;
                var bf = new Native.BLENDFUNCTION();
                bf.BlendOp = 0; bf.BlendFlags = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref bf, 2);
                Native.SelectObject(memDc, sel);
            }
            catch { }
            finally
            {
                if (hBmp != IntPtr.Zero) { Native.DeleteObject(hBmp); if (memDc != IntPtr.Zero) Native.DeleteDC(memDc); }
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>Anti-aliased rounded corners for a per-pixel-alpha window. SetClip is binary,
        /// so the pixels in the four corner squares outside the arc are scaled by the exact
        /// coverage of the circle (premultiplied: R,G,B,A all multiplied, which is correct for
        /// Format32bppPArgb). Only the ~40x40 px corner squares are touched.</summary>
        void AaCorners()
        {
            if (frame == null || frameBits == IntPtr.Zero) return;
            int W = frame.Width, H = frame.Height, stride = W * 4;
            float rad = edgeRadNow;
            if (rad < 2f) return;
            int box = (int)Math.Ceiling(rad) + 2;
            if (box > W / 2) box = W / 2;
            if (box > H / 2) box = H / 2;
            if (aaRow == null || aaRow.Length < box * 4) aaRow = new byte[box * 4];
            float[] cx = { 0.5f + rad, W - 0.5f - rad, W - 0.5f - rad, 0.5f + rad };
            float[] cy = { 0.5f + rad, 0.5f + rad, H - 0.5f - rad, H - 0.5f - rad };
            int[] sx = { 0, W - box, W - box, 0 };
            int[] sy = { 0, 0, H - box, H - box };
            for (int c = 0; c < 4; c++)
            {
                for (int row = 0; row < box; row++)
                {
                    int y = sy[c] + row;
                    float py = y + 0.5f;
                    float dy = py - cy[c];
                    if (c < 2 && dy > 0f) continue;          // top corners: only above centre
                    if (c >= 2 && dy < 0f) continue;         // bottom corners: only below centre
                    IntPtr rowPtr = new IntPtr(frameBits.ToInt64() + (long)y * stride + (long)sx[c] * 4);
                    Marshal.Copy(rowPtr, aaRow, 0, box * 4);
                    bool any = false;
                    for (int col = 0; col < box; col++)
                    {
                        int x = sx[c] + col;
                        float dx = (x + 0.5f) - cx[c];
                        if (c == 0 || c == 3) { if (dx > 0f) continue; }
                        else { if (dx < 0f) continue; }
                        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                        float cov = rad - dist + 0.5f;
                        if (cov >= 1f) continue;
                        if (cov < 0f) cov = 0f;
                        int k = col * 4;
                        aaRow[k] = (byte)(int)(aaRow[k] * cov + 0.5f);
                        aaRow[k + 1] = (byte)(int)(aaRow[k + 1] * cov + 0.5f);
                        aaRow[k + 2] = (byte)(int)(aaRow[k + 2] * cov + 0.5f);
                        aaRow[k + 3] = (byte)(int)(aaRow[k + 3] * cov + 0.5f);
                        any = true;
                    }
                    if (any) Marshal.Copy(aaRow, 0, rowPtr, box * 4);
                }
            }
        }

        void Render()
        {
            int W = ClientSize.Width, H = ClientSize.Height;
            if (W < 50 || H < 50) return;
            EnsureFrame(W, H);
            Graphics g = frameG;
            g.ResetTransform();
            g.ResetClip();
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            hots.Clear();

            float ns = H / 900f;
            if (fonts == null || Math.Abs(ns - s) > 0.0005f)
            {
                if (fonts != null) fonts.Dispose();
                s = ns;
                fonts = new Fonts(s);
            }
            margin = 28f * s;
            colW = 214f * s;

            // Rounded silhouette for the whole overlay: pixels outside the rounded edge stay at
            // alpha 0, so the live wallpaper/desktop shows through the corners.
            float edgeRad = 34f * s;
            edgeRadNow = edgeRad;
            GraphicsPath edgePath = Ui.Round(new RectangleF(0.5f, 0.5f, W - 1f, H - 1f), edgeRad);
            g.SetClip(edgePath, CombineMode.Replace);

            float ease = animFrame >= AnimFrames ? 1f : (float)animFrame / AnimFrames;
            ease = 1f - (1f - ease) * (1f - ease);

            bool live = liveActive && WantLive;
            if (npOpen)
            {
                // the layer's cached base already carries the pad scrim (baked in) - skip the fill
            }
            else if (live)
            {
                // Live wallpaper shows through this scrim (backdrop window renders the Lively video below us).
                // Keep alpha > 0 across the whole client so every pixel hit-tests to the pad.
                int a0 = Math.Max(1, (int)(112f * ease));
                int a1 = Math.Max(1, (int)(56f * ease));
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(a0, 5, 7, 15), Color.FromArgb(a1, 5, 7, 15), LinearGradientMode.Vertical))
                    g.FillRectangle(lg, 0, 0, W, H);
            }
            else
            {
                if (bgFull == null) BuildBackground();
                if (bgFull == null)
                {
                    using (var b = new SolidBrush(Color.FromArgb(255, 10, 12, 22))) g.FillRectangle(b, 0, 0, W, H);
                    g.ResetClip();
                    edgePath.Dispose();
                    Present();
                    return;
                }

                // background photo
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(bgFull, 0, 0, W, H);

                // readability overlay
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.FromArgb(92, 4, 6, 14), Color.FromArgb(44, 4, 6, 14), LinearGradientMode.Vertical))
                    g.FillRectangle(lg, 0, 0, W, H);

                // fade-in
                if (ease < 1f)
                {
                    using (var b = new SolidBrush(Color.FromArgb((int)((1f - ease) * 210f), 0, 0, 0)))
                        g.FillRectangle(b, 0, 0, W, H);
                }
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;

            if (npOpen)
            {
                DrawNowPlayingLayer(g, W, H);
            }
            else
            {
                if (showWidgets) DrawWidgets(g, W, H);
                List<AppEntry> apps = VisibleApps();
                DrawGrid(g, W, H, apps);
                DrawPager(g, W, H, apps);
                DrawTopBar(g, W, H);
                DrawPills(g, W, H);
                DrawMenu(g, W, H);
            }

            // click feedback overlay (expanding, fading white)
            if (pulseFrame < 8 && pulseRect.Width > 0)
            {
                float pt = pulseFrame / 8f;
                float grow = 5f * s * pt;
                RectangleF prr = RectangleF.Inflate(pulseRect, grow, grow);
                int pa = (int)(110f * (1f - pt) * (1f - pt));
                if (pa > 0)
                {
                    using (GraphicsPath pp = Ui.Round(prr, Math.Min(prr.Width, prr.Height) * 0.26f))
                    using (var pb = new SolidBrush(Color.FromArgb(pa, 255, 255, 255)))
                        g.FillPath(pb, pp);
                }
            }

            // The clip above is pixel-stepped (SetClip is binary), so the corner arcs still look
            // jagged. AaCorners() in Present() re-multiplies the four corner slivers by exact
            // arc coverage once the frame is flushed - true anti-aliased corners on a layered window.
            g.ResetClip();

            // hairline highlight along the rounded silhouette
            using (var ep = new Pen(Color.FromArgb(46, 255, 255, 255), Math.Max(1f, 1.4f * s)))
                g.DrawPath(ep, edgePath);
            edgePath.Dispose();
            Present();
        }

        /// <summary>Frosted glass panel: blurred slice of the background + dark tint + hairline border. Live mode has no blur texture, so tint carries the glass.</summary>
        void Frost(Graphics g, RectangleF r, float rad, int tintAlpha, Color stroke)
        {
            using (GraphicsPath path = Ui.Round(r, rad))
            {
                if (bgBlur != null && bgW > 0 && bgH > 0)
                {
                    GraphicsState st = g.Save();
                    g.SetClip(path);
                    var src = new RectangleF(r.X * bgBlur.Width / bgW, r.Y * bgBlur.Height / bgH, r.Width * bgBlur.Width / bgW, r.Height * bgBlur.Height / bgH);
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(bgBlur, r, src, GraphicsUnit.Pixel);
                    g.Restore(st);
                }
                int ta = bgBlur != null ? tintAlpha : Math.Min(210, (int)(tintAlpha * 1.12f) + 14);
                using (var tb = new SolidBrush(Color.FromArgb(ta, 8, 10, 18)))
                    g.FillPath(tb, path);
                if (stroke.A > 0)
                    using (var pen = new Pen(stroke, 1f * s))
                        g.DrawPath(pen, path);
            }
        }

        void FrostCard(Graphics g, RectangleF r, float rad)
        {
            using (GraphicsPath sp = Ui.Round(new RectangleF(r.X, r.Y + 3f * s, r.Width, r.Height), rad))
            using (var sb = new SolidBrush(Color.FromArgb(64, 0, 0, 0)))
                g.FillPath(sb, sp);
            Frost(g, r, rad, 60, Color.FromArgb(42, 255, 255, 255));
        }

        void DrawTopBar(Graphics g, int W, int H)
        {
            float bh = 40f * s, by = 28f * s;
            float searchW = 372f * s;
            Font bf = fonts.Get(11f, true);
            string[] labels = { "Library Mode", "Background", "Widgets", "Lyrics", "Power" };
            string[] glyphs = { "grid", "image", "widgets", "note", "power" };
            float[] widths = new float[5];
            float gap = 8f * s, iconSz = 16f * s;
            float total = searchW;
            for (int i = 0; i < 5; i++)
            {
                widths[i] = 13f * s + iconSz + 6f * s + Ui.Measure(g, labels[i], bf).Width + 14f * s;
                total += gap + widths[i];
            }
            float x = (W - total) / 2f;

            // search box
            RectangleF sr = new RectangleF(x, by, searchW, bh);
            Frost(g, sr, bh / 2f, 96, Color.FromArgb(46, 255, 255, 255));
            Ui.Glyph(g, "search", new RectangleF(x + 13f * s, by + (bh - 17f * s) / 2f, 17f * s, 17f * s), Color.FromArgb(215, 255, 255, 255), 1.6f * s);
            float textX = x + 38f * s;
            Font sf = fonts.Get(12f, false);
            if (search.Length > 0)
            {
                Ui.Text(g, search, sf, Color.FromArgb(255, 255, 255, 255), new RectangleF(textX, by, searchW - 92f * s, bh), StringAlignment.Near, StringAlignment.Center, false, true);
                float tw = Ui.Measure(g, search, sf).Width;
                using (var cb = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
                    g.FillRectangle(cb, textX + Math.Min(tw, searchW - 104f * s) + 1.5f * s, by + bh / 2f - 9f * s, 1.4f * s, 18f * s);
            }
            else
            {
                Ui.Text(g, "Search apps...", sf, Color.FromArgb(155, 255, 255, 255), new RectangleF(textX, by, searchW - 92f * s, bh), StringAlignment.Near, StringAlignment.Center, false, false);
            }
            RectangleF er = new RectangleF(x + searchW - 42f * s, by + (bh - 20f * s) / 2f, 32f * s, 20f * s);
            using (GraphicsPath ep = Ui.Round(er, 5f * s))
            using (var pen = new Pen(Color.FromArgb(85, 255, 255, 255), 1f * s))
                g.DrawPath(pen, ep);
            Ui.Text(g, "ESC", fonts.Get(8.5f, true), Color.FromArgb(195, 255, 255, 255), er, StringAlignment.Center, StringAlignment.Center, false, false);
            float srx = sr.X, sry = sr.Y, srh = sr.Height;
            hots.Add(new Hot { R = sr, Cursor = 2, Click = delegate { } });

            x += searchW + gap;
            bool[] active = {
                libraryMode,
                set.BackgroundMode != "live",
                showWidgets,
                media != null && media.Available && media.Playing,
                menu != null && menu.Kind == "power"
            };
            for (int i = 0; i < 5; i++)
            {
                RectangleF br = new RectangleF(x, by, widths[i], bh);
                bool hov = hoverHot == hots.Count && menu == null;
                int tint = hov ? 92 : 64;
                Color stroke = Color.FromArgb(hov ? 84 : 46, 255, 255, 255);
                if (active[i]) stroke = Color.FromArgb(155, 255, 112, 104);
                Frost(g, br, bh / 2f, tint, stroke);
                if (active[i])
                {
                    using (GraphicsPath ap = Ui.Round(br, bh / 2f))
                    using (var ab = new SolidBrush(Color.FromArgb(26, 255, 96, 90)))
                        g.FillPath(ab, ap);
                }
                Color gc = active[i] ? Color.FromArgb(255, 255, 130, 120) : Color.FromArgb(238, 255, 255, 255);
                Ui.Glyph(g, glyphs[i], new RectangleF(x + 13f * s, by + (bh - iconSz) / 2f, iconSz, iconSz), gc, 1.5f * s);
                Ui.Text(g, labels[i], bf, Color.FromArgb(246, 255, 255, 255), new RectangleF(x + 13f * s + iconSz + 6f * s, by, widths[i] - 18f * s, bh), StringAlignment.Near, StringAlignment.Center, false, false);
                int bi = i;
                RectangleF bbr = br;
                hots.Add(new Hot { R = br, Cursor = 1, Click = delegate { OnBarButton(bi, bbr); } });
                x += widths[i] + gap;
            }
        }

        void DrawPills(Graphics g, int W, int H)
        {
            float ph = 27f * s, py = 28f * s + 40f * s + 15f * s;
            Font pf = fonts.Get(10.5f, true);
            float gap = 6f * s, total = 0;
            float[] ws = new float[Pills.Length];
            for (int i = 0; i < Pills.Length; i++)
            {
                ws[i] = Ui.Measure(g, Pills[i], pf).Width + 24f * s;
                total += ws[i] + (i > 0 ? gap : 0);
            }
            // trailing "+ Add app" pill
            float addGap = 14f * s;
            float addW = 11f * s + 5f * s + Ui.Measure(g, "Add app", pf).Width + 16f * s;
            total += addGap + addW;
            float x = (W - total) / 2f;
            for (int i = 0; i < Pills.Length; i++)
            {
                RectangleF pr = new RectangleF(x, py, ws[i], ph);
                bool sel = pill == Pills[i] && search.Length == 0;
                bool hov = hoverHot == hots.Count && menu == null;
                if (sel)
                {
                    using (GraphicsPath pp = Ui.Round(pr, ph / 2f))
                    using (var pb = new SolidBrush(Color.FromArgb(236, 246, 247, 251)))
                        g.FillPath(pb, pp);
                    Ui.Text(g, Pills[i], pf, Color.FromArgb(20, 22, 30), pr, StringAlignment.Center, StringAlignment.Center, false, false);
                }
                else
                {
                    Frost(g, pr, ph / 2f, hov ? 88 : 46, Color.FromArgb(hov ? 66 : 26, 255, 255, 255));
                    Ui.Text(g, Pills[i], pf, Color.FromArgb(hov ? 255 : 214, 255, 255, 255), pr, StringAlignment.Center, StringAlignment.Center, false, false);
                }
                string pv = Pills[i];
                hots.Add(new Hot { R = pr, Cursor = 1, Click = delegate { pill = pv; page = 0; hoverHot = -1; Redraw(); } });
                x += ws[i] + gap;
            }
            // "+ Add app"
            x += addGap - gap;
            RectangleF ar = new RectangleF(x, py, addW, ph);
            bool ahov = hoverHot == hots.Count && menu == null;
            Frost(g, ar, ph / 2f, ahov ? 100 : 54, Color.FromArgb(ahov ? 120 : 64, 255, 120, 110));
            float ps = 11f * s;
            Ui.Glyph(g, "plus", new RectangleF(ar.X + 11f * s, ar.Y + (ph - ps) / 2f, ps, ps), Color.FromArgb(ahov ? 255 : 235, 255, 128, 116), 1.8f * s);
            Ui.Text(g, "Add app", pf, Color.FromArgb(ahov ? 255 : 224, 255, 255, 255), new RectangleF(ar.X + 11f * s + 5f * s + ps, ar.Y, addW - 16f * s - ps, ph), StringAlignment.Near, StringAlignment.Center, false, false);
            hots.Add(new Hot { R = ar, Cursor = 1, Click = delegate { PickApps(); } });
        }

        void DrawGrid(Graphics g, int W, int H, List<AppEntry> apps)
        {
            float gx0 = margin + colW + 22f * s;
            float gx1 = W - gx0;
            float gy0 = 130f * s;
            float gy1 = H - 60f * s;
            float cw = (gx1 - gx0) / Cols;
            float ch = (gy1 - gy0) / Rows;
            int pages = Math.Max(1, (apps.Count + PageSize - 1) / PageSize);
            if (page >= pages) page = pages - 1;
            if (page < 0) page = 0;

            RectangleF area = new RectangleF(gx0, gy0, gx1 - gx0, gy1 - gy0);
            if (!scanDone)
            {
                Ui.Text(g, "Loading apps...", fonts.Get(14f, false), Color.FromArgb(205, 255, 255, 255), area, StringAlignment.Center, StringAlignment.Center, false, false);
                return;
            }
            if (apps.Count == 0)
            {
                string msg;
                if (search.Length > 0) msg = "No apps match \u201C" + search + "\u201D";
                else if (!libraryMode && pill == "All") msg = "Nothing pinned yet \u2014 use + Add app, or turn on Library Mode";
                else msg = "No apps here yet \u2014 use + Add app, or turn on Library Mode";
                Ui.Text(g, msg, fonts.Get(14f, false), Color.FromArgb(205, 255, 255, 255), area, StringAlignment.Center, StringAlignment.Center, false, false);
                return;
            }

            float ts = 60f * s;
            int start = page * PageSize;
            int end = Math.Min(apps.Count, start + PageSize);
            for (int i = start; i < end; i++)
            {
                int k = i - start;
                int col = k % Cols, row = k / Cols;
                float cx = gx0 + col * cw;
                float cy = gy0 + row * ch;
                float tx = cx + (cw - ts) / 2f;
                float ty = cy + (ch - ts - 24f * s) / 2f + 2f * s;
                AppEntry app = apps[i];
                bool hov = hoverHot == hots.Count && menu == null;
                DrawTile(g, app, tx, ty, ts, hov);
                Color lc = hov ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(240, 255, 255, 255);
                Ui.Text(g, app.Name, fonts.Get(11.5f, false), lc, new RectangleF(cx + 4f * s, ty + ts + 9f * s, cw - 8f * s, 18f * s), StringAlignment.Center, StringAlignment.Near, false, true);
                RectangleF cellR = new RectangleF(cx + 6f * s, cy + 4f * s, cw - 12f * s, ch - 8f * s);
                AppEntry captured = app;
                hots.Add(new Hot
                {
                    R = cellR,
                    Cursor = 1,
                    Click = delegate { LaunchApp(captured); },
                    RightClick = delegate(Point pt) { ShowAppMenu(captured, pt); }
                });
            }
        }

        void DrawTile(Graphics g, AppEntry app, float x, float y, float ts, bool hov)
        {
            float pad = hov ? 6f * s : 0f;
            RectangleF tr = new RectangleF(x - pad, y - pad, ts + pad * 2f, ts + pad * 2f);
            float rad = 16f * s;
            using (GraphicsPath sp = Ui.Round(new RectangleF(tr.X, tr.Y + 3f * s, tr.Width, tr.Height), rad))
            using (var sb = new SolidBrush(Color.FromArgb(hov ? 78 : 50, 0, 0, 0)))
                g.FillPath(sb, sp);
            Frost(g, tr, rad, hov ? 74 : 26, Color.FromArgb(hov ? 95 : 46, 255, 255, 255));

            Bitmap bmp = app.GetIcon();
            float isz = ts * 0.76f;
            float ix = x + (ts - isz) / 2f, iy = y + (ts - isz) / 2f;
            if (bmp != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(bmp, new RectangleF(ix, iy, isz, isz));
            }
            else
            {
                Color c0 = LetterColor(app.Name);
                using (GraphicsPath lp = Ui.Round(new RectangleF(ix, iy, isz, isz), 11f * s))
                using (var lb = new SolidBrush(Color.FromArgb(205, c0)))
                    g.FillPath(lb, lp);
                string ini = app.Name.Length > 0 ? app.Name.Substring(0, 1).ToUpperInvariant() : "?";
                Ui.Text(g, ini, fonts.Get(isz * 0.46f, true), Color.White, new RectangleF(ix, iy, isz, isz), StringAlignment.Center, StringAlignment.Center, false, false);
            }
        }

        static Color LetterColor(string name)
        {
            int h = 0;
            foreach (char ch in name) h = (h * 31 + ch) & 0x7fffffff;
            Color[] palette = {
                Color.FromArgb(86, 109, 255), Color.FromArgb(240, 92, 112), Color.FromArgb(245, 150, 60),
                Color.FromArgb(70, 180, 150), Color.FromArgb(150, 96, 240), Color.FromArgb(235, 100, 190),
                Color.FromArgb(64, 150, 235)
            };
            return palette[h % palette.Length];
        }

        void DrawPager(Graphics g, int W, int H, List<AppEntry> apps)
        {
            int pages = Math.Max(1, (apps.Count + PageSize - 1) / PageSize);
            if (pages <= 1) return;
            float cs = 42f * s;
            float cy = H / 2f - cs / 2f;
            DrawChevron(g, new RectangleF(16f * s, cy, cs, cs), "left", page > 0, page - 1);
            DrawChevron(g, new RectangleF(W - 16f * s - cs, cy, cs, cs), "right", page < pages - 1, page + 1);

            float dy = H - 36f * s;
            float dotW = 6f * s, actW = 20f * s, gap = 6f * s;
            float total = 0;
            for (int i = 0; i < pages; i++) total += (i == page ? actW : dotW) + (i < pages - 1 ? gap : 0);
            float x = (W - total) / 2f;
            for (int i = 0; i < pages; i++)
            {
                float w = i == page ? actW : dotW;
                RectangleF vr = new RectangleF(x, dy, w, 5f * s);
                using (GraphicsPath p = Ui.Round(vr, 2.5f * s))
                using (var b = new SolidBrush(Color.FromArgb(i == page ? 242 : 110, 255, 255, 255)))
                    g.FillPath(b, p);
                int pi = i;
                hots.Add(new Hot { R = new RectangleF(x - 3f * s, dy - 9f * s, w + 6f * s, 20f * s), Cursor = 1, Click = delegate { page = pi; hoverHot = -1; Redraw(); } });
                x += w + gap;
            }
        }

        void DrawChevron(Graphics g, RectangleF r, string glyph, bool enabled, int targetPage)
        {
            bool hov = enabled && hoverHot == hots.Count && menu == null;
            Frost(g, r, r.Width / 2f, hov ? 110 : 70, Color.FromArgb(enabled ? (hov ? 90 : 50) : 20, 255, 255, 255));
            float isz = r.Width * 0.44f;
            Ui.Glyph(g, glyph, new RectangleF(r.X + (r.Width - isz) / 2f, r.Y + (r.Height - isz) / 2f, isz, isz),
                Color.FromArgb(enabled ? (hov ? 255 : 225) : 80, 255, 255, 255), 2f * s);
            if (enabled)
                hots.Add(new Hot { R = r, Cursor = 1, Click = delegate { page = targetPage; hoverHot = -1; Redraw(); } });
        }

        // ------------------------------------------------------------------ widgets

        void DrawWidgets(Graphics g, int W, int H)
        {
            DateTime now = DateTime.Now;
            float xL = margin;
            float xR = W - margin - colW;

            // ---- date tile (left, top)
            float y = 136f * s;
            Font fSmall = fonts.Get(13.5f, true);
            string dn = now.ToString("ddd", CultureInfo.InvariantCulture);
            string mon = now.ToString("MMM", CultureInfo.InvariantCulture);
            Ui.Text(g, dn, fSmall, Color.FromArgb(255, 255, 104, 104), new RectangleF(xL, y, colW, 20f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            float dnW = Ui.Measure(g, dn, fSmall).Width;
            Ui.Text(g, mon, fSmall, Color.FromArgb(246, 255, 255, 255), new RectangleF(xL + dnW + 5f * s, y, colW - dnW, 20f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, now.Day.ToString(CultureInfo.InvariantCulture), fonts.Get(46f, true), Color.White, new RectangleF(xL - 2f * s, y + 16f * s, colW, 58f * s), StringAlignment.Near, StringAlignment.Near, false, false);

            DrawNowPlaying(g, xL, 222f * s);

            // ---- weather card
            RectangleF wR = new RectangleF(xL, 366f * s, colW, 64f * s);
            FrostCard(g, wR, 16f * s);
            string wline = "Tap to refresh";
            string wkind = "sun";
            if (!string.IsNullOrEmpty(set.WeatherText))
            {
                string[] parts = set.WeatherText.Split('|');
                if (parts.Length >= 3)
                {
                    string temp = parts[1];
                    if (temp.StartsWith("+")) temp = temp.Substring(1);
                    wline = parts[0] + " \u00B7 " + temp + "\u00B0C \u00B7 " + parts[2];
                    string dl = parts[2].ToLowerInvariant();
                    if (dl.Contains("rain") || dl.Contains("drizzle") || dl.Contains("shower") || dl.Contains("snow") || dl.Contains("storm")) wkind = "rain";
                    else if (dl.Contains("sun") || dl.Contains("clear")) wkind = "sun";
                    else wkind = "cloud";
                }
            }
            DrawWeatherGlyph(g, new RectangleF(xL + 14f * s, wR.Y + 19f * s, 26f * s, 26f * s), wkind);
            Ui.Text(g, "Weather", fonts.Get(11.5f, true), Color.FromArgb(240, 255, 255, 255), new RectangleF(xL + 50f * s, wR.Y + 12f * s, colW - 62f * s, 16f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, wline, fonts.Get(10f, false), Color.FromArgb(190, 255, 255, 255), new RectangleF(xL + 50f * s, wR.Y + 32f * s, colW - 62f * s, 15f * s), StringAlignment.Near, StringAlignment.Near, false, true);
            hots.Add(new Hot { R = wR, Cursor = 1, Click = delegate { weatherAt = DateTime.MinValue; FetchWeather(); } });

            DrawClock(g, xL, 440f * s, now);

            // ---- quote card (right, top)
            RectangleF qR = new RectangleF(xR, 150f * s, colW, 104f * s);
            FrostCard(g, qR, 18f * s);
            Ui.Text(g, "User Quotes", fonts.Get(10.5f, true), Color.FromArgb(238, 255, 255, 255), new RectangleF(xR + 14f * s, qR.Y + 12f * s, colW - 28f * s, 15f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            if (quoteIdx < 0) quoteIdx = DateTime.Now.DayOfYear % Quotes.Length;
            Ui.Text(g, "\u201C" + Quotes[quoteIdx % Quotes.Length] + "\u201D", fonts.Get(12.5f, false, true), Color.FromArgb(232, 255, 255, 255), new RectangleF(xR + 14f * s, qR.Y + 33f * s, colW - 28f * s, 60f * s), StringAlignment.Near, StringAlignment.Near, true, false);

            DrawDiscover(g, xR, 264f * s);

            // ---- battery card
            RectangleF bR = new RectangleF(xR, 368f * s, colW, 88f * s);
            FrostCard(g, bR, 18f * s);
            int pct = 100;
            bool onAc = true;
            try
            {
                Native.SYSTEM_POWER_STATUS ps;
                if (Native.GetSystemPowerStatus(out ps))
                {
                    onAc = ps.ACLineStatus == 1;
                    bool hasBat = (ps.BatteryFlag & 128) == 0 && ps.BatteryLifePercent <= 100;
                    pct = hasBat ? (int)ps.BatteryLifePercent : 100;
                }
            }
            catch { }
            bool low = pct <= 20 && !onAc;
            DrawBatteryGlyph(g, xR + 14f * s, bR.Y + 15f * s, 26f * s, 13f * s, pct / 100f, low);
            Ui.Text(g, "Battery", fonts.Get(10.5f, true), Color.FromArgb(235, 255, 255, 255), new RectangleF(xR + 46f * s, bR.Y + 13f * s, colW - 110f * s, 15f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, pct + "%", fonts.Get(20f, true), Color.White, new RectangleF(xR + 10f * s, bR.Y + 7f * s, colW - 24f * s, 26f * s), StringAlignment.Far, StringAlignment.Near, false, false);
            RectangleF bar = new RectangleF(xR + 14f * s, bR.Y + 60f * s, colW - 28f * s, 5f * s);
            using (GraphicsPath bp = Ui.Round(bar, 2.5f * s))
            using (var b = new SolidBrush(Color.FromArgb(62, 255, 255, 255)))
                g.FillPath(b, bp);
            float fw = Math.Max(bar.Height, bar.Width * Math.Max(0f, Math.Min(1f, pct / 100f)));
            using (GraphicsPath bp = Ui.Round(new RectangleF(bar.X, bar.Y, fw, bar.Height), 2.5f * s))
            using (var b = new SolidBrush(low ? Color.FromArgb(255, 255, 96, 90) : Color.FromArgb(236, 255, 255, 255)))
                g.FillPath(b, bp);
        }

        void DrawNowPlaying(Graphics g, float x, float y)
        {
            float h = 132f * s;
            RectangleF npR = new RectangleF(x, y, colW, h);
            FrostCard(g, npR, 18f * s);
            if (media != null && media.Available)
                hots.Add(new Hot { R = new RectangleF(x, y, colW, h - 34f * s), Cursor = 1, Click = delegate { if (media != null && media.Available) EnterNowPlaying(); } });

            // album cover: rounded square, centre-cropped from the art; a note tile while there is none
            float d = 56f * s;
            float dx = x + 14f * s, dy = y + 12f * s;
            RectangleF artR = new RectangleF(dx, dy, d, d);
            using (GraphicsPath ap = Ui.Round(artR, 12f * s))
            {
                if (npArt != null)
                {
                    GraphicsState gs = g.Save();
                    g.SetClip(ap, CombineMode.Intersect);
                    float aw = npArt.Width, ah = npArt.Height, side = Math.Min(aw, ah);
                    g.DrawImage(npArt, artR, new RectangleF((aw - side) / 2f, (ah - side) / 2f, side, side), GraphicsUnit.Pixel);
                    g.Restore(gs);
                    using (var ep = new Pen(Color.FromArgb(72, 255, 255, 255), 1f * s)) g.DrawPath(ep, ap);
                }
                else
                {
                    using (var ab = new SolidBrush(Color.FromArgb(235, 17, 18, 26))) g.FillPath(ab, ap);
                    Ui.Glyph(g, "note", new RectangleF(dx + d * 0.27f, dy + d * 0.27f, d * 0.46f, d * 0.46f), Color.FromArgb(205, 255, 255, 255), 1.8f * s);
                }
            }

            string title = "Nothing playing";
            string sub = "Now Playing";
            bool playing = false;
            if (media != null && media.Available)
            {
                title = string.IsNullOrEmpty(media.Title) ? (string.IsNullOrEmpty(media.Artist) ? "Unknown track" : media.Artist) : media.Title;
                sub = string.IsNullOrEmpty(media.Artist) ? "Now Playing" : media.Artist;
                playing = media.Playing;
            }
            Ui.Text(g, title, fonts.Get(13f, true), Color.FromArgb(250, 255, 255, 255), new RectangleF(x + 14f * s, y + 74f * s, colW - 28f * s, 18f * s), StringAlignment.Near, StringAlignment.Near, false, true);
            Ui.Text(g, sub, fonts.Get(10.5f, false), Color.FromArgb(190, 255, 255, 255), new RectangleF(x + 14f * s, y + 93f * s, colW - 28f * s, 15f * s), StringAlignment.Near, StringAlignment.Near, false, true);

            float cw = 30f * s, gap = 18f * s;
            float total = cw * 3 + gap * 2;
            float cx = x + (colW - total) / 2f;
            float cy = y + h - 26f * s;
            for (int i = 0; i < 3; i++)
            {
                RectangleF cr = new RectangleF(cx + i * (cw + gap), cy, cw, 20f * s);
                bool hov = hoverHot == hots.Count;
                if (hov)
                {
                    using (GraphicsPath hp2 = Ui.Round(new RectangleF(cr.X - 3f * s, cr.Y - 2f * s, cr.Width + 6f * s, cr.Height + 4f * s), 8f * s))
                    using (var hb = new SolidBrush(Color.FromArgb(44, 255, 255, 255)))
                        g.FillPath(hb, hp2);
                }
                string gl = i == 0 ? "prev" : (i == 1 ? (playing ? "pause" : "play") : "next");
                float gs = cr.Height - 2f * s;
                Ui.Glyph(g, gl, new RectangleF(cr.X + (cw - gs) / 2f, cr.Y + 1f * s, gs, gs), Color.FromArgb(hov ? 255 : 226, 255, 255, 255), 1.9f * s);
                int cmd = i;
                hots.Add(new Hot { R = new RectangleF(cr.X - 4f * s, cr.Y - 6f * s, cw + 8f * s, cr.Height + 12f * s), Cursor = 1, Click = delegate { MediaCommand(cmd); } });
            }
        }

        void DrawClock(Graphics g, float x, float y, DateTime now)
        {
            float h = 116f * s;
            RectangleF cR = new RectangleF(x, y, colW, h);
            FrostCard(g, cR, 18f * s);

            float r = 30f * s;
            float ccx = x + 46f * s, ccy = y + 58f * s;
            using (var pen = new Pen(Color.FromArgb(135, 255, 255, 255), 1.5f * s)) g.DrawEllipse(pen, ccx - r, ccy - r, r * 2f, r * 2f);
            for (int i = 0; i < 12; i++)
            {
                double a = i * Math.PI / 6.0;
                float r1 = r - 3f * s;
                float r0 = (i % 3 == 0) ? r - 10f * s : r - 6.5f * s;
                using (var tp = new Pen(Color.FromArgb(i % 3 == 0 ? 205 : 115, 255, 255, 255), (i % 3 == 0 ? 1.7f : 1f) * s))
                    g.DrawLine(tp, ccx + (float)Math.Sin(a) * r0, ccy - (float)Math.Cos(a) * r0, ccx + (float)Math.Sin(a) * r1, ccy - (float)Math.Cos(a) * r1);
            }
            float ha = (float)(((now.Hour % 12) + now.Minute / 60.0) / 12.0 * Math.PI * 2.0);
            float ma = (float)((now.Minute + now.Second / 60.0) / 60.0 * Math.PI * 2.0);
            float sa = (float)(now.Second / 60.0 * Math.PI * 2.0);
            using (var hp = new Pen(Color.FromArgb(246, 255, 255, 255), 2.8f * s))
            {
                hp.StartCap = LineCap.Round; hp.EndCap = LineCap.Round;
                g.DrawLine(hp, ccx, ccy, ccx + (float)Math.Sin(ha) * r * 0.45f, ccy - (float)Math.Cos(ha) * r * 0.45f);
            }
            using (var mp = new Pen(Color.FromArgb(246, 255, 255, 255), 1.9f * s))
            {
                mp.StartCap = LineCap.Round; mp.EndCap = LineCap.Round;
                g.DrawLine(mp, ccx, ccy, ccx + (float)Math.Sin(ma) * r * 0.70f, ccy - (float)Math.Cos(ma) * r * 0.70f);
            }
            using (var sp = new Pen(Color.FromArgb(255, 255, 104, 96), 1.3f * s))
                g.DrawLine(sp, ccx, ccy, ccx + (float)Math.Sin(sa) * r * 0.80f, ccy - (float)Math.Cos(sa) * r * 0.80f);
            using (var dot = new SolidBrush(Color.FromArgb(255, 255, 104, 96)))
                g.FillEllipse(dot, ccx - 2.4f * s, ccy - 2.4f * s, 4.8f * s, 4.8f * s);

            float tx = x + 88f * s;
            string hm = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            string sec = ":" + now.ToString("ss", CultureInfo.InvariantCulture);
            Font fTime = fonts.Get(25f, true), fSec = fonts.Get(13f, true);
            float hmW = Ui.Measure(g, hm, fTime).Width;
            Ui.Text(g, hm, fTime, Color.White, new RectangleF(tx, y + 22f * s, 110f * s, 32f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, sec, fSec, Color.FromArgb(175, 255, 255, 255), new RectangleF(tx + hmW + 2f * s, y + 37f * s, 44f * s, 16f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            string period = now.Hour < 5 ? "NIGHT" : now.Hour < 12 ? "MORNING" : now.Hour < 17 ? "AFTERNOON" : now.Hour < 21 ? "EVENING" : "NIGHT";
            Ui.Text(g, period, fonts.Get(9f, true), Color.FromArgb(200, 255, 255, 255), new RectangleF(tx, y + 58f * s, colW - 96f * s, 14f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, now.ToString("dddd", CultureInfo.InvariantCulture), fonts.Get(11f, false), Color.FromArgb(222, 255, 255, 255), new RectangleF(tx, y + 74f * s, colW - 92f * s, 16f * s), StringAlignment.Near, StringAlignment.Near, false, true);
        }

        void DrawDiscover(Graphics g, float x, float y)
        {
            float h = 94f * s;
            RectangleF dR = new RectangleF(x, y, colW, h);
            FrostCard(g, dR, 18f * s);
            Ui.Text(g, "DISCOVER APPS", fonts.Get(8.5f, true), Color.FromArgb(178, 255, 255, 255), new RectangleF(x + 14f * s, y + 11f * s, colW - 44f * s, 12f * s), StringAlignment.Near, StringAlignment.Near, false, false);

            RectangleF cr = new RectangleF(x + colW - 32f * s, y + 7f * s, 20f * s, 20f * s);
            bool chov = hoverHot == hots.Count;
            Ui.Glyph(g, "right", cr, Color.FromArgb(chov ? 255 : 185, 255, 255, 255), 1.9f * s);
            hots.Add(new Hot { R = new RectangleF(cr.X - 5f * s, cr.Y - 5f * s, cr.Width + 10f * s, cr.Height + 10f * s), Cursor = 1, Click = delegate { discoverOffset += 4; hoverHot = -1; Redraw(); } });

            var pool = new List<AppEntry>();
            foreach (AppEntry a in library)
                if (!set.PinnedKeys().Contains(a.Key)) pool.Add(a);
            if (pool.Count == 0) pool = new List<AppEntry>(library);
            if (pool.Count == 0) return;

            float ts = 30f * s;
            float step = (colW - 28f * s - ts) / 3f;
            for (int i = 0; i < 4; i++)
            {
                AppEntry app = pool[((discoverOffset + i) % pool.Count + pool.Count) % pool.Count];
                RectangleF tr = new RectangleF(x + 14f * s + i * step, y + 40f * s, ts, ts);
                bool hov = hoverHot == hots.Count;
                using (GraphicsPath tp = Ui.Round(tr, 8f * s))
                {
                    using (var tb = new SolidBrush(Color.FromArgb(hov ? 70 : 30, 255, 255, 255))) g.FillPath(tb, tp);
                    using (var pen = new Pen(Color.FromArgb(hov ? 90 : 40, 255, 255, 255), 1f * s)) g.DrawPath(pen, tp);
                }
                Bitmap bmp = app.GetIcon();
                float isz = ts * 0.72f;
                if (bmp != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, new RectangleF(tr.X + (ts - isz) / 2f, tr.Y + (ts - isz) / 2f, isz, isz));
                }
                else
                {
                    using (var lb = new SolidBrush(Color.FromArgb(205, LetterColor(app.Name))))
                        g.FillEllipse(lb, tr.X + 5f * s, tr.Y + 5f * s, ts - 10f * s, ts - 10f * s);
                }
                AppEntry captured = app;
                hots.Add(new Hot { R = tr, Cursor = 1, Click = delegate { LaunchApp(captured); } });
            }
        }

        void DrawWeatherGlyph(Graphics g, RectangleF r, string kind)
        {
            float x = r.X, y = r.Y, w = r.Width, h = r.Height;
            Color warm = Color.FromArgb(255, 255, 150, 120);
            Color white = Color.FromArgb(235, 255, 255, 255);
            if (kind == "sun")
            {
                using (var b = new SolidBrush(warm)) g.FillEllipse(b, x + w * 0.28f, y + h * 0.28f, w * 0.44f, h * 0.44f);
                using (var p = new Pen(warm, 1.8f * s))
                {
                    p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4.0;
                        g.DrawLine(p, x + w * (0.5f + (float)Math.Cos(a) * 0.40f), y + h * (0.5f + (float)Math.Sin(a) * 0.40f),
                                      x + w * (0.5f + (float)Math.Cos(a) * 0.50f), y + h * (0.5f + (float)Math.Sin(a) * 0.50f));
                    }
                }
            }
            else if (kind == "rain")
            {
                using (var b = new SolidBrush(white))
                {
                    g.FillEllipse(b, x + w * 0.14f, y + h * 0.24f, w * 0.42f, h * 0.40f);
                    g.FillEllipse(b, x + w * 0.36f, y + h * 0.12f, w * 0.44f, h * 0.52f);
                    g.FillEllipse(b, x + w * 0.52f, y + h * 0.30f, w * 0.36f, h * 0.34f);
                }
                using (var p = new Pen(Color.FromArgb(210, 150, 200, 255), 1.6f * s))
                {
                    p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    g.DrawLine(p, x + w * 0.28f, y + h * 0.72f, x + w * 0.22f, y + h * 0.92f);
                    g.DrawLine(p, x + w * 0.50f, y + h * 0.72f, x + w * 0.44f, y + h * 0.92f);
                    g.DrawLine(p, x + w * 0.72f, y + h * 0.72f, x + w * 0.66f, y + h * 0.92f);
                }
            }
            else
            {
                using (var b = new SolidBrush(white))
                {
                    g.FillEllipse(b, x + w * 0.12f, y + h * 0.34f, w * 0.42f, h * 0.40f);
                    g.FillEllipse(b, x + w * 0.32f, y + h * 0.18f, w * 0.44f, h * 0.54f);
                    g.FillEllipse(b, x + w * 0.52f, y + h * 0.38f, w * 0.36f, h * 0.36f);
                }
            }
        }

        void DrawBatteryGlyph(Graphics g, float x, float y, float w, float h, float frac, bool low)
        {
            Color c = low ? Color.FromArgb(255, 255, 96, 90) : Color.FromArgb(235, 255, 255, 255);
            using (var p = new Pen(c, 1.6f * s))
            using (GraphicsPath bp = Ui.Round(new RectangleF(x, y, w - 3f * s, h), 3.5f * s))
                g.DrawPath(p, bp);
            using (var b = new SolidBrush(c)) g.FillRectangle(b, x + w - 2.6f * s, y + h * 0.3f, 2.4f * s, h * 0.4f);
            float innerW = (w - 3f * s) - 6f * s;
            float fw = innerW * Math.Max(0f, Math.Min(1f, frac));
            if (fw > 0.5f)
                using (var b = new SolidBrush(c)) { using (GraphicsPath fp = Ui.Round(new RectangleF(x + 3f * s, y + 3f * s, fw, h - 6f * s), 1.5f * s)) g.FillPath(b, fp); }
        }

        // ------------------------------------------------------------------ menu

        void DrawMenu(Graphics g, int W, int H)
        {
            if (menu == null) return;
            Font mf = fonts.Get(11.5f, false);
            float pad = 8f * s, itemH = 32f * s, sep = 9f * s;
            float w = 150f * s;
            foreach (MItem it in menu.Items)
            {
                if (it.Sep) continue;
                float tw = Ui.Measure(g, it.Text, mf).Width + (it.Slot ? 52f * s : 34f * s);
                if (tw > w) w = tw;
            }
            if (menu.Kind == "power") w = Math.Max(w, 180f * s);
            if (menu.Kind == "background") w = Math.Max(w, 230f * s);
            float h = pad * 2f;
            foreach (MItem it in menu.Items) h += it.Sep ? sep : itemH;

            float ax = menu.AlignRight ? menu.Anchor.Right - w : menu.Anchor.X;
            float ay = menu.AlignRight ? menu.Anchor.Bottom + 7f * s : menu.Anchor.Y + 4f * s;
            if (ax < 8f * s) ax = 8f * s;
            if (ax + w > W - 8f * s) ax = W - 8f * s - w;
            if (ay + h > H - 8f * s) ay = H - 8f * s - h;
            if (ay < 8f * s) ay = 8f * s;
            menu.Rect = new RectangleF(ax, ay, w, h);

            using (GraphicsPath sp = Ui.Round(new RectangleF(ax, ay + 4f * s, w, h), 12f * s))
            using (var sb = new SolidBrush(Color.FromArgb(80, 0, 0, 0)))
                g.FillPath(sb, sp);
            Frost(g, menu.Rect, 12f * s, 152, Color.FromArgb(74, 255, 255, 255));

            menu.Rects.Clear();
            float y = ay + pad;
            foreach (MItem it in menu.Items)
            {
                if (it.Sep) { menu.Rects.Add(RectangleF.Empty); y += sep; continue; }
                RectangleF ir = new RectangleF(ax + 4f * s, y, w - 8f * s, itemH);
                bool hov = ir.Contains(lastMouse);
                if (hov)
                {
                    using (GraphicsPath hp = Ui.Round(ir, 8f * s))
                    using (var hb = new SolidBrush(Color.FromArgb(42, 255, 255, 255)))
                        g.FillPath(hb, hp);
                }
                float tx = ax + 14f * s;
                if (it.Slot || it.Check)
                {
                    if (it.Check)
                        Ui.Glyph(g, "check", new RectangleF(ax + 13f * s, y + (itemH - 15f * s) / 2f, 15f * s, 15f * s), Color.FromArgb(255, 255, 118, 108), 1.9f * s);
                    tx = ax + 38f * s;
                }
                Ui.Text(g, it.Text, mf, Color.FromArgb(244, 255, 255, 255), new RectangleF(tx, y, ax + w - tx - 8f * s, itemH), StringAlignment.Near, StringAlignment.Center, false, true);
                menu.Rects.Add(ir);
                y += itemH;
            }
        }
    }
}
