using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace Launchpad
{
    /// <summary>The in-pad Now Playing / lyrics layer (opened from the Lyrics button in the top bar,
    /// the Now Playing card, or automatically when "Auto-open" is switched on).
    /// Track data comes from Windows SMTC (no Spotify token), lyrics from LRCLIB (no key, no account).
    /// The tint is derived from the album art; the panel uses the same glass cards as the grid.</summary>
    internal sealed partial class LaunchpadForm
    {
        // ---- state
        public static bool DemoNowPlaying;   // --npdemo: paints the layer with a fake track (screenshots / tests)
        bool npOpen;
        int npMuteTick;
        bool npEntering;
        int npEnterFrame;
        Timer npTimer;
        string npKey = "";
        string npDismissed = "";        // track key the operator closed the layer on (auto-open stays off for that track)
        Lyrics npLrc;
        int npLrcGen;
        Bitmap npArt;
        Bitmap npBg;
        int npBgW, npBgH;
        Bitmap npAurora;
        int npAurW, npAurH;
        Bitmap npBase;           // npBg + aurora composed, full size, blitted 1:1 every frame
        int npBaseW, npBaseH;
        DateTime npBaseAt = DateTime.MinValue;
        Bitmap npHalo; Color npHaloCol; int npHaloA;
        Bitmap npHaloBig; int npHaloBigD; Color npHaloBigCol = Color.Empty;
        Bitmap npVinyl; int npVinylD;
        Bitmap npLabel; int npLabelD; Bitmap npLabelFor;
        Color npAccent = Color.FromArgb(255, 255, 96, 88);
        Color npDeep = Color.FromArgb(255, 16, 14, 24);
        // ---- playback clock: position at npClkAtUtc, advancing at npClkRate (0 while paused).
        // Every media poll re-anchors it: a jump snaps (seek, new playhead), small disagreement is
        // blended in, so the lyric timeline never steps backwards or jumps between polls.
        double npClkT, npClkRate, npDur;
        DateTime npClkAtUtc = DateTime.MinValue;
        bool npClkInit;
        double npLrcDur = -1;           // duration the current lyrics were fetched with
        int npPollTick;
        double npLineSeen = -1;
        DateTime npLineAt = DateTime.MinValue;
        const double LineLead = 0.10;   // seconds a line is raised before its timestamp (legibility, not drift)

        void InitNowPlaying()
        {
            npTimer = new Timer();
            npTimer.Interval = 16; // 60 fps while the layer is visible (timer resolution is raised in EnterNowPlaying)
            npTimer.Tick += delegate(object o, EventArgs e)
            {
                if (!npOpen || !Visible) { npTimer.Stop(); return; }
                if (npEntering && npEnterFrame < 16) npEnterFrame++;
                // the wallpaper can restart or start a new track while the layer is open: keep its
                // new audio sessions muted too (cheap enumeration, about once a second)
                if ((npMuteTick++ % 45) == 0) WallpaperAudio.MuteWallpaper();
                // while the layer is open the media clock is re-read about twice a second so the
                // interpolated position is corrected before it can drift
                if (++npPollTick >= 30) { npPollTick = 0; PollMedia(); }
                Redraw();
            };
        }

        // ------------------------------------------------------------------ track plumbing

        static string TrackKey(MediaInfo m)
        {
            if (m == null) return "";
            return ((m.Title ?? "") + "\u0001" + (m.Artist ?? "")).Trim().ToLowerInvariant();
        }

        string TitleOf()
        {
            if (media == null) return "";
            if (!string.IsNullOrEmpty(media.Title)) return media.Title;
            return media.Artist ?? "";
        }

        string ArtistOf()
        {
            if (media == null) return "";
            return media.Artist ?? "";
        }

        double NpPosition()
        {
            double p = npClkT;
            if (npClkRate > 0 && npClkAtUtc != DateTime.MinValue)
                p += (DateTime.UtcNow - npClkAtUtc).TotalSeconds * npClkRate;
            if (npDur > 0 && p > npDur) p = npDur;
            if (p < 0) p = 0;
            return p;
        }

        /// <summary>Called on the UI thread with every fresh media snapshot.</summary>
        void AdoptMedia(MediaInfo mi)
        {
            if (mi == null) return;
            media = mi;
            if (mi.Available && (mi.Title.Length > 0 || mi.Artist.Length > 0))
            {
                string key = TrackKey(mi);
                if (key != npKey)
                {
                    npKey = key;
                    npLrc = null;
                    npLrcDur = -1;
                    npLineSeen = -1;
                    npLineAt = DateTime.MinValue;
                    npDur = mi.Duration;
                    npClkInit = false;
                    if (key != npDismissed) npDismissed = "";
                    DisposeArt();
                    if (npBg != null) { npBg.Dispose(); npBg = null; }
                    if (npBase != null) { npBase.Dispose(); npBase = null; }
                    FetchArt(key);
                    FetchLyrics(key, mi);
                }
                else if (npLrc != null && npLrcDur <= 1 && mi.Duration > 1)
                {
                    // the first snapshot after a track change usually has no duration yet: fetch again
                    // now that the player reports one, so LRCLIB can match the right version
                    FetchLyrics(key, mi);
                }
            }
            if (mi.Available)
            {
                DateTime nowUtc = DateTime.UtcNow;
                double rate = mi.Rate > 0.05 ? mi.Rate : 1.0;
                if (mi.Duration > 0) npDur = mi.Duration;
                // position now: the snapshot advanced by the time since the player stamped it
                double sample = mi.Position;
                if (mi.Playing && mi.PositionAtUtc != DateTime.MinValue)
                {
                    double age = (nowUtc - mi.PositionAtUtc).TotalSeconds;
                    if (age > 0) sample += Math.Min(age, 5.0) * rate;
                }
                if (!npClkInit)
                {
                    npClkT = sample; npClkAtUtc = nowUtc;
                    npClkRate = mi.Playing ? rate : 0;
                    npClkInit = true;
                }
                else
                {
                    double elapsed = Math.Max(0.0, (nowUtc - npClkAtUtc).TotalSeconds);
                    double est = npClkT + npClkRate * elapsed;
                    double diff = sample - est;
                    double tol = 0.65 + 0.4 * elapsed * Math.Max(rate, 1.0);
                    if (Math.Abs(diff) > tol) npClkT = sample;        // seek, repeat-one restart, new playhead
                    else npClkT = est + diff * 0.5;                   // fine correction, no visible step
                    npClkAtUtc = nowUtc;
                    npClkRate = mi.Playing ? rate : 0;
                }
                if (npDur > 0 && npClkT > npDur) npClkT = npDur;
                if (npClkT < 0) npClkT = 0;
            }
            // Auto-open is opt-in (Settings > AutoLyrics / the Auto-open chip in the layer).
            if (set.AutoLyrics && mi.Playing && Visible && !npOpen && npKey.Length > 0 && npKey != npDismissed)
                EnterNowPlaying();
        }

        /// <summary>--npdemo only: seed a fake track + bundled art so the layer can be inspected without music.</summary>
        void DemoSeed()
        {
            media = new MediaInfo
            {
                Available = true, Playing = true,
                Title = "Blinding Lights", Artist = "The Weeknd", Album = "After Hours",
                Duration = 200, Position = 20
            };
            npKey = "demo";
            npDur = 200; npClkT = 20; npClkAtUtc = DateTime.UtcNow; npClkRate = 1; npClkInit = true;
            npLrc = null; npLrcDur = 0; npLineSeen = -1;
            try
            {
                using (Stream st = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("bg-default.jpg"))
                    if (st != null) npArt = new Bitmap(st);
            }
            catch { }
            if (npArt != null) ExtractColors(npArt);
            if (npBg != null) { npBg.Dispose(); npBg = null; }
            if (npBase != null) { npBase.Dispose(); npBase = null; }
            FetchLyrics("demo", media);
            EnterNowPlaying();
        }

        void FetchArt(string key)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                byte[] bytes = null;
                // a thumbnail can be missing for a moment right after a track change (the player
                // has not published it yet): retry a few times before giving up on this track
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        MediaInfo full = Media.Query(true);
                        if (full != null && full.Art != null && full.Art.Length > 0) { bytes = full.Art; break; }
                    }
                    catch { }
                    if (key != npKey) return;
                    Thread.Sleep(650);
                }
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate
                        {
                            if (key != npKey) return;
                            SetArt(bytes);
                        }));
                }
                catch { }
            });
        }

        void FetchLyrics(string key, MediaInfo mi)
        {
            int gen = Interlocked.Increment(ref npLrcGen);
            npLrcDur = mi.Duration;
            double wantDur = mi.Duration;
            string t = mi.Title, a = mi.Artist, al = mi.Album;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Lyrics l = null;
                try { l = LyricsApi.Fetch(t, a, al, wantDur); }
                catch { }
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate
                        {
                            if (gen != npLrcGen || key != npKey) return;
                            npLrc = l ?? new Lyrics();
                            if (npLrc.Note.Length == 0 && !npLrc.Synced && npLrc.Plain.Length == 0 && !npLrc.Instrumental)
                                npLrc.Note = "No lyrics found for this track";
                            if (npOpen) Redraw();
                        }));
                }
                catch { }
            });
        }

        void DisposeArt()
        {
            if (npArt != null) { try { npArt.Dispose(); } catch { } npArt = null; }
            npLabelFor = null;   // the cached disc label was built from the old art
        }

        void SetArt(byte[] bytes)
        {
            DisposeArt();
            if (bytes != null && bytes.Length > 0)
            {
                try
                {
                    using (var ms = new MemoryStream(bytes))
                    using (Image img = Image.FromStream(ms))
                        npArt = new Bitmap(img);
                }
                catch { npArt = null; }
            }
            if (npArt != null) ExtractColors(npArt);
            if (npBg != null) { npBg.Dispose(); npBg = null; }
            if (npBase != null) { npBase.Dispose(); npBase = null; }
            if (npOpen) { BuildNowPlayingBackground(); Redraw(); }
            else if (Visible) Redraw();   // the grid's now-playing widget shows the same cover
        }

        void ExtractColors(Bitmap bmp)
        {
            try
            {
                using (var small = new Bitmap(16, 16, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(bmp, 0, 0, 16, 16);
                    }
                    double r = 0, gg = 0, bb = 0; int n = 0;
                    int br = 0, bgc = 0, bb2 = 0;
                    double bestSat = -1;
                    for (int y = 0; y < 16; y++)
                    {
                        for (int x = 0; x < 16; x++)
                        {
                            Color c = small.GetPixel(x, y);
                            int mx = Math.Max(c.R, Math.Max(c.G, c.B));
                            int mn = Math.Min(c.R, Math.Min(c.G, c.B));
                            double sat = mx <= 0 ? 0 : (double)(mx - mn) / mx;
                            r += c.R; gg += c.G; bb += c.B; n++;
                            if (sat > bestSat && mx > 40) { bestSat = sat; br = c.R; bgc = c.G; bb2 = c.B; }
                        }
                    }
                    if (n == 0) return;
                    int ar = (int)(r / n), ag = (int)(gg / n), ab = (int)(bb / n);
                    npDeep = Color.FromArgb(255, Math.Min(46, ar / 4 + 10), Math.Min(40, ag / 4 + 8), Math.Min(56, ab / 4 + 16));
                    if (bestSat > 0.15)
                        npAccent = Color.FromArgb(255, (int)(br * 0.72 + ar * 0.28), (int)(bgc * 0.72 + ag * 0.28), (int)(bb2 * 0.72 + ab * 0.28));
                    else
                        npAccent = Color.FromArgb(255, Math.Min(235, ar + 20), Math.Min(235, ag + 20), Math.Min(235, ab + 24));
                }
            }
            catch { }
        }

        /// <summary>Layer backdrop: a soft dark scrim over the pad's own background (live wallpaper or
        /// artwork, same as the grid) plus one accent glow tinted from the album art. Stays translucent,
        /// so the layer reads as part of the pad instead of a solid slab over it.</summary>
        void BuildNowPlayingBackground()
        {
            int W = ClientSize.Width, H = ClientSize.Height;
            if (W < 50 || H < 50) return;
            if (npBg != null)
            {
                if (npBgW == W && npBgH == H) return;
                npBg.Dispose(); npBg = null;
            }
            var bmp = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                // the pad's own live scrim (112 -> 56) first, untouched: the layer sits on top of the
                // pad exactly as it did when both were painted one after the other
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, W, H),
                    Color.FromArgb(112, 5, 7, 15), Color.FromArgb(56, 5, 7, 15), LinearGradientMode.Vertical))
                    g.FillRectangle(lg, 0, 0, W, H);
                // then the layer scrim, same family, a touch denser for lyric text
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, W, H),
                    Color.FromArgb(150, 5, 7, 15), Color.FromArgb(104, 5, 7, 15), LinearGradientMode.Vertical))
                    g.FillRectangle(lg, 0, 0, W, H);
                // dynamic gradient tinted from the album art: the accent colour sweeping across the
                // pad and falling to the deep tone at the bottom right, so the layer wears the
                // colours of the track that is playing
                using (var lg = new LinearGradientBrush(new Rectangle(0, 0, W, H), Color.Black, Color.Black, 28f))
                {
                    var cb = new ColorBlend(3);
                    cb.Colors = new Color[] {
                        Color.FromArgb(112, npAccent),
                        Color.FromArgb(58, Shift(npAccent)),
                        Color.FromArgb(92, npDeep) };
                    cb.Positions = new float[] { 0f, 0.5f, 1f };
                    lg.InterpolationColors = cb;
                    g.FillRectangle(lg, 0, 0, W, H);
                }
                // accent glow behind the lyrics panel (right of centre)
                using (var gp = new GraphicsPath())
                {
                    float gx = W * 0.62f, gy = H * 0.46f, gr = H * 0.62f;
                    gp.AddEllipse(gx - gr, gy - gr, gr * 2, gr * 2);
                    using (var pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb(74, npAccent);
                        pg.SurroundColors = new Color[] { Color.FromArgb(0, npAccent) };
                        g.FillPath(pg, gp);
                    }
                }
                // smaller album-side tint so the left card sits in the same light
                using (var gp = new GraphicsPath())
                {
                    float gx = W * 0.16f, gy = H * 0.42f, gr = H * 0.44f;
                    gp.AddEllipse(gx - gr, gy - gr, gr * 2, gr * 2);
                    using (var pg = new PathGradientBrush(gp))
                    {
                        pg.CenterColor = Color.FromArgb(46, npDeep);
                        pg.SurroundColors = new Color[] { Color.FromArgb(0, npDeep) };
                        g.FillPath(pg, gp);
                    }
                }
            }
            npBg = bmp; npBgW = W; npBgH = H;
        }

        /// <summary>Glass card for the layer: shadow, dark body, faint accent wash, hairline. Same language
        /// as FrostCard on the grid, tuned for text over bright live wallpaper.</summary>
        void NpGlass(Graphics g, RectangleF r, float rad)
        {
            using (GraphicsPath sp = Ui.Round(new RectangleF(r.X, r.Y + 4f * s, r.Width, r.Height), rad))
            using (var sb = new SolidBrush(Color.FromArgb(78, 0, 0, 0)))
                g.FillPath(sb, sp);
            using (GraphicsPath p = Ui.Round(r, rad))
            using (var b = new SolidBrush(Color.FromArgb(126, 9, 11, 20)))
                g.FillPath(b, p);
            using (GraphicsPath p = Ui.Round(r, rad))
            using (var lg = new LinearGradientBrush(new RectangleF(r.X, r.Y, r.Width, r.Height),
                Color.FromArgb(30, npAccent), Color.FromArgb(0, npAccent), 35f))
                g.FillPath(lg, p);
            using (GraphicsPath p = Ui.Round(r, rad))
            using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1.1f * s))
                g.DrawPath(pen, p);
        }

        // ------------------------------------------------------------------ enter / leave

        bool npHiRes;

        void EnterNowPlaying()
        {
            if (npOpen) return;
            if (media == null || !media.Available) return;
            npOpen = true;
            if (npArt == null && npKey.Length > 0 && npKey != "demo") FetchArt(npKey);
            WallpaperAudio.MuteWallpaper();   // the video wallpaper's own sound steps aside for the lyrics
            npMuteTick = 0;
            npEntering = true;
            npEnterFrame = 0;
            npLineSeen = -1;
            npLineAt = DateTime.MinValue;
            hoverHot = -1;
            menu = null;
            pulseFrame = 8;                 // a pulse started on the grid button must not flash in the layer
            if (npBg == null) BuildNowPlayingBackground();
            // 1 ms system timer resolution while the layer animates: without it WM_TIMER is
            // quantised to 15.6 ms and a 16 ms interval lands at 47 ms (21 fps, not 60)
            try { if (!npHiRes) { Native.timeBeginPeriod(1); npHiRes = true; } } catch { }
            npTimer.Start();
            Redraw();
        }

        void NpHiResOff()
        {
            if (!npHiRes) return;
            npHiRes = false;
            try { Native.timeEndPeriod(1); } catch { }
        }

        void LeaveNowPlaying(bool dismiss)
        {
            if (!npOpen) return;
            npOpen = false;
            WallpaperAudio.UnmuteWallpaper();
            npEntering = false;
            npTimer.Stop();
            NpHiResOff();
            if (dismiss && npKey.Length > 0) npDismissed = npKey;
            hoverHot = -1;
            Redraw();
        }

        /// <summary>Called from HidePad: the layer must not keep a timer or a frame alive.</summary>
        /// <summary>Loop button: Off -> Loop all -> Loop one -> Off, pushed to the player over SMTC.</summary>
        void NpCycleRepeat()
        {
            int cur = media != null ? media.Repeat : 0;
            if (cur < 0) cur = 0;
            int next = cur == 0 ? 2 : (cur == 2 ? 1 : 0);
            if (media != null) media.Repeat = next;   // instant feedback; the poll confirms it
            Redraw();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Media.SetRepeat(next); } catch { }
                Thread.Sleep(350);
                try
                {
                    if (IsHandleCreated)
                        BeginInvoke(new Action(delegate { if (Visible) PollMedia(); }));
                }
                catch { }
            });
        }

        void ShutdownNowPlaying()
        {
            npOpen = false;
            npEntering = false;
            WallpaperAudio.UnmuteWallpaper();
            try { if (npTimer != null) npTimer.Stop(); } catch { }
            NpHiResOff();
            DisposeArt();
            if (npBg != null) { try { npBg.Dispose(); } catch { } npBg = null; }
            if (npAurora != null) { try { npAurora.Dispose(); } catch { } npAurora = null; }
            if (npBase != null) { try { npBase.Dispose(); } catch { } npBase = null; }
            if (npHalo != null) { try { npHalo.Dispose(); } catch { } npHalo = null; }
            if (npHaloBig != null) { try { npHaloBig.Dispose(); } catch { } npHaloBig = null; }
            if (npVinyl != null) { try { npVinyl.Dispose(); } catch { } npVinyl = null; }
            if (npLabel != null) { try { npLabel.Dispose(); } catch { } npLabel = null; npLabelFor = null; }
            if (npKey.Length > 0) npDismissed = npKey;   // closing the pad = done with this track's auto-open
        }

        /// <summary>Offset in force for the current track: its own value when one was tuned, else the base
        /// from settings.ini. Positive = lyrics later.</summary>
        double OffsetNow()
        {
            return set.OffsetFor(npKey);
        }

        bool HasOwnOffset()
        {
            return npKey.Length > 0 && set.HasTrackOffset(npKey);
        }

        /// <summary>The offset chips tune the track that is playing and remember the value per track:
        /// different uploads of the same song drift by different amounts.</summary>
        void NpOffsetBy(double d)
        {
            double v = Math.Max(-15.0, Math.Min(15.0, Math.Round(OffsetNow() + d, 1)));
            set.SetTrackOffset(npKey, v);
            set.Save();
            Redraw();
        }

        void NpOffsetReset()
        {
            if (!HasOwnOffset()) return;
            set.ClearTrackOffset(npKey);
            set.Save();
            Redraw();
        }

        bool NowPlayingKey(KeyEventArgs e)
        {
            if (!npOpen) return false;
            if (e.KeyCode == Keys.Escape) { LeaveNowPlaying(true); return true; }
            if (e.KeyCode == Keys.Space) { MediaCommand(1); return true; }
            if (e.KeyCode == Keys.R) { NpCycleRepeat(); return true; }
            if (e.KeyCode == Keys.OemOpenBrackets) { NpOffsetBy(-0.5); return true; }
            if (e.KeyCode == Keys.OemCloseBrackets) { NpOffsetBy(0.5); return true; }
            return true; // swallow page keys etc. while the layer is up
        }

        // ------------------------------------------------------------------ drawing

        static Color Shift(Color c)
        {
            return Color.FromArgb(255, c.B, c.R, c.G);
        }

        static void Blob(Graphics g, float cx, float cy, float r, Color c)
        {
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(cx - r, cy - r, r * 2, r * 2);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = c;
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, c.R, c.G, c.B) };
                    g.FillPath(pg, gp);
                }
            }
        }

        /// <summary>Full-pad base for the layer: the pad scrim, the accent glows and the slow aurora,
        /// composed once into one bitmap. The aurora drifts so slowly that rebuilding it about once a
        /// second is indistinguishable from continuous motion - and every frame after that is a plain
        /// 1:1 blit. (A scaled GDI+ blit of a full-screen bitmap turned out to be the single most
        /// expensive thing this layer could do: 74 ms for one frame.)</summary>
        void DrawLayerBase(Graphics g, int W, int H, double t)
        {
            bool rebuild = npBase == null || npBaseW != W || npBaseH != H
                           || (DateTime.UtcNow - npBaseAt).TotalMilliseconds > 800.0;
            if (rebuild)
            {
                if (npBg == null) BuildNowPlayingBackground();
                if (npBase == null || npBaseW != W || npBaseH != H)
                {
                    if (npBase != null) npBase.Dispose();
                    npBase = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
                    npBaseW = W; npBaseH = H;
                }
                int aw = Math.Max(64, W / 5), ah = Math.Max(48, H / 5);
                if (npAurora == null || npAurW != aw || npAurH != ah)
                {
                    if (npAurora != null) npAurora.Dispose();
                    npAurora = new Bitmap(aw, ah, PixelFormat.Format32bppPArgb);
                    npAurW = aw; npAurH = ah;
                }
                using (Graphics ag = Graphics.FromImage(npAurora))
                {
                    ag.Clear(Color.FromArgb(0, 0, 0, 0));
                    ag.SmoothingMode = SmoothingMode.AntiAlias;
                    Blob(ag,
                        aw * (0.58f + 0.10f * (float)Math.Sin(t * 0.23)),
                        ah * (0.44f + 0.12f * (float)Math.Cos(t * 0.17)),
                        ah * 0.66f, Color.FromArgb(58, npAccent));
                    Blob(ag,
                        aw * (0.28f + 0.09f * (float)Math.Cos(t * 0.19)),
                        ah * (0.60f + 0.10f * (float)Math.Sin(t * 0.13 + 1.7)),
                        ah * 0.58f, Color.FromArgb(40, Shift(npAccent)));
                    Blob(ag,
                        aw * (0.84f + 0.07f * (float)Math.Sin(t * 0.11 + 2.1)),
                        ah * (0.72f + 0.08f * (float)Math.Cos(t * 0.29)),
                        ah * 0.44f, Color.FromArgb(34, 255, 255, 255));
                }
                using (Graphics bg = Graphics.FromImage(npBase))
                {
                    bg.Clear(Color.FromArgb(0, 0, 0, 0));
                    bg.CompositingQuality = CompositingQuality.HighSpeed;
                    bg.InterpolationMode = InterpolationMode.NearestNeighbor;
                    bg.PixelOffsetMode = PixelOffsetMode.None;
                    if (npBg != null) bg.DrawImage(npBg, 0, 0, W, H);   // 1:1
                    bg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    bg.PixelOffsetMode = PixelOffsetMode.Half;
                    bg.DrawImage(npAurora, new Rectangle(0, 0, W, H), 0, 0, aw, ah, GraphicsUnit.Pixel);
                }
                npBaseAt = DateTime.UtcNow;
            }
            if (npBase != null)
            {
                GraphicsState gs = g.Save();
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.None;
                g.CompositingMode = CompositingMode.SourceCopy;   // frame is still empty: copy, don't blend
                g.DrawImage(npBase, 0, 0, W, H);
                g.Restore(gs);
            }
        }

        /// <summary>Flare: the accent light surges for a moment on every lyric change - a cached radial
        /// sprite stretched across the stage. Cheap, and gone in under half a second.</summary>
        void DrawFlare(Graphics g, int W, int H, float pop)
        {
            if (pop <= 0.02f) return;
            Bitmap halo = HaloSprite(npAccent, (int)(18 + 118 * pop));
            float fw = W * 0.62f, fh = H * 0.84f;
            GraphicsState gs = g.Save();
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(halo,
                new Rectangle((int)(W * 0.60f - fw / 2f), (int)(H * 0.46f - fh / 2f), (int)fw, (int)fh),
                new Rectangle(0, 0, halo.Width, halo.Height), GraphicsUnit.Pixel);
            g.Restore(gs);
        }

        /// <summary>Slow drifting dust motes, deterministic from the clock so no state is kept.</summary>
        void DrawDust(Graphics g, int W, int H, double t)
        {
            using (var lo = new SolidBrush(Color.FromArgb(26, 255, 255, 255)))
            using (var hi = new SolidBrush(Color.FromArgb(58, 255, 255, 255)))
            {
                for (int i = 0; i < 28; i++)
                {
                    uint hsh = unchecked((uint)(i * 2654435761u));
                    float px = ((hsh & 0xFFFF) / 65535f) * W;
                    float by = (((hsh >> 16) & 0xFFFF) / 65535f) * H;
                    float speed = 5f + (i % 9) * 1.7f;
                    float y = (float)((by - t * speed) % H); if (y < 0) y += H;
                    px += (float)Math.Sin(t * 0.55 + i * 0.7) * 16f * s;
                    float rr = (1.3f + (i % 5) * 0.55f) * s;
                    g.FillEllipse((i % 3 == 0) ? hi : lo, px, y, rr, rr);
                }
            }
        }

        /// <summary>Small radial-gradient sprite (centre colour -> transparent rim), rebuilt only when
        /// the colour or the alpha bucket changes. Scaled up on the frame with bilinear, which is
        /// invisible on a glow and about a tenth of the cost of a full-resolution PathGradientBrush.</summary>
        Bitmap HaloSprite(Color c, int a)
        {
            a = Math.Max(0, Math.Min(255, a));
            int bucket = (a + 15) / 16 * 16;   // alpha steps of 16: at most a couple of rebuilds per fade
            if (npHalo != null && npHaloCol == c && npHaloA == bucket) return npHalo;
            if (npHalo != null) npHalo.Dispose();
            const int N = 96;
            npHalo = new Bitmap(N, N, PixelFormat.Format32bppPArgb);
            using (Graphics gg = Graphics.FromImage(npHalo))
            using (var gp = new GraphicsPath())
            {
                gg.SmoothingMode = SmoothingMode.AntiAlias;
                gp.AddEllipse(0, 0, N - 1, N - 1);
                using (var pg = new PathGradientBrush(gp))
                {
                    pg.CenterColor = Color.FromArgb(Math.Max(0, Math.Min(255, bucket)), c.R, c.G, c.B);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, c.R, c.G, c.B) };
                    gg.FillPath(pg, gp);
                }
            }
            npHaloCol = c; npHaloA = bucket;
            return npHalo;
        }

        /// <summary>The disc halo at its final diameter, built once per diameter and accent colour from
        /// the small radial sprite.</summary>
        Bitmap HaloDisc(Color c, int d)
        {
            if (npHaloBig != null && npHaloBigD == d && npHaloBigCol == c) return npHaloBig;
            Bitmap small = HaloSprite(c, 64);
            if (npHaloBig == null || npHaloBigD != d)
            {
                if (npHaloBig != null) npHaloBig.Dispose();
                npHaloBig = new Bitmap(d, d, PixelFormat.Format32bppPArgb);
                npHaloBigD = d;
            }
            using (Graphics gg = Graphics.FromImage(npHaloBig))
            {
                gg.Clear(Color.FromArgb(0, 0, 0, 0));
                gg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                gg.PixelOffsetMode = PixelOffsetMode.Half;
                gg.DrawImage(small, new Rectangle(0, 0, d, d), 0, 0, small.Width, small.Height, GraphicsUnit.Pixel);
            }
            npHaloBigCol = c;
            return npHaloBig;
        }

        /// <summary>Static part of the record - dark vinyl body and its grooves - drawn once per size
        /// and blitted 1:1 every frame.</summary>
        Bitmap VinylPlate(int d)
        {
            if (npVinyl != null && npVinylD == d) return npVinyl;
            if (npVinyl != null) npVinyl.Dispose();
            npVinyl = new Bitmap(d, d, PixelFormat.Format32bppPArgb);
            using (Graphics gg = Graphics.FromImage(npVinyl))
            {
                gg.Clear(Color.FromArgb(0, 0, 0, 0));
                gg.SmoothingMode = SmoothingMode.AntiAlias;
                float r = d / 2f;
                using (var vb = new SolidBrush(Color.FromArgb(232, 9, 10, 17)))
                    gg.FillEllipse(vb, 0, 0, d - 1, d - 1);
                for (int i = 0; i < 5; i++)
                {
                    float rr2 = r * (0.97f - i * 0.065f);
                    using (var pen = new Pen(Color.FromArgb(22 + i * 7, 255, 255, 255), 1f * s))
                        gg.DrawEllipse(pen, r - rr2, r - rr2, rr2 * 2, rr2 * 2);
                }
            }
            npVinylD = d;
            return npVinyl;
        }

        /// <summary>Circular label for the record: the album art centre-cropped, or the accent gradient
        /// with a note glyph when there is no art. Clipped once here, so the frame loop never has to
        /// clip under rotation again (a rotated clipped blit measured 14 ms a frame).</summary>
        Bitmap LabelPlate(int d)
        {
            if (npLabel != null && npLabelD == d && ReferenceEquals(npLabelFor, npArt)) return npLabel;
            if (npLabel != null) npLabel.Dispose();
            npLabel = new Bitmap(d, d, PixelFormat.Format32bppPArgb);
            using (Graphics gg = Graphics.FromImage(npLabel))
            using (var cp = new GraphicsPath())
            {
                gg.Clear(Color.FromArgb(0, 0, 0, 0));
                gg.SmoothingMode = SmoothingMode.AntiAlias;
                cp.AddEllipse(0, 0, d - 1, d - 1);
                gg.SetClip(cp);
                if (npArt != null)
                {
                    float sw = npArt.Width, sh = npArt.Height, side = Math.Min(sw, sh);
                    gg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    gg.DrawImage(npArt, new Rectangle(0, 0, d, d),
                        new RectangleF((sw - side) / 2f, (sh - side) / 2f, side, side), GraphicsUnit.Pixel);
                }
                else
                {
                    using (var pb = new LinearGradientBrush(new RectangleF(0, 0, d, d),
                        Color.FromArgb(200, npAccent), Color.FromArgb(190, npDeep), 45f))
                        gg.FillPath(pb, cp);
                    Ui.Text(gg, "\u266B", fonts.Get(56f, true), Color.FromArgb(210, 255, 255, 255),
                        new RectangleF(0, 0, d, d), StringAlignment.Center, StringAlignment.Center, false, false);
                }
            }
            npLabelD = d; npLabelFor = npArt;
            return npLabel;
        }

        /// <summary>The album art as a slow spinning record: vinyl body with grooves, a centre-cropped
        /// art label that turns while playing, and an accent halo that flares on each lyric change.</summary>
        void DrawDisc(Graphics g, RectangleF area, double t, bool playing, float glow)
        {
            float d = Math.Min(area.Width, area.Height);
            float cx = area.X + area.Width / 2f, cy = area.Y + area.Height / 2f;
            float r = d / 2f;

            // halo: cached at its final size, blitted 1:1 (scaling a sprite up every frame cost 2-3 ms)
            int hd = (int)Math.Ceiling(r * 2.90f);
            Bitmap halo = HaloDisc(npAccent, hd);
            g.DrawImageUnscaled(halo, (int)Math.Floor(cx - hd / 2f), (int)Math.Floor(cy - hd / 2f));

            // vinyl body + grooves (cached plate, 1:1 blit)
            int pd = (int)Math.Round(r * 2f);
            Bitmap plate = VinylPlate(pd);
            g.DrawImageUnscaled(plate, (int)Math.Floor(cx - pd / 2f), (int)Math.Floor(cy - pd / 2f));

            // rotating art label: circle mask baked into a cached bitmap, then a plain rotate-blit
            float ar = r * 0.68f;
            int ld = (int)Math.Round(ar * 2f);
            Bitmap label = LabelPlate(ld);
            float ang = playing ? (float)((t * 24.0) % 360.0) : 0f;
            GraphicsState ds = g.Save();
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TranslateTransform(cx, cy);
            if (ang != 0f) g.RotateTransform(ang);
            g.DrawImage(label, new RectangleF(-ld / 2f, -ld / 2f, ld, ld));
            g.Restore(ds);

            // hub
            using (var sb = new SolidBrush(Color.FromArgb(238, 11, 12, 19)))
                g.FillEllipse(sb, cx - r * 0.105f, cy - r * 0.105f, r * 0.21f, r * 0.21f);
            using (var sw2 = new SolidBrush(Color.FromArgb(214, 236, 236, 242)))
                g.FillEllipse(sw2, cx - r * 0.034f, cy - r * 0.034f, r * 0.068f, r * 0.068f);
            using (var rp = new Pen(Color.FromArgb((int)(84 + 150 * glow), npAccent), 1.6f * s))
                g.DrawEllipse(rp, cx - r, cy - r, r * 2, r * 2);
        }

        void DrawNowPlayingLayer(Graphics g, int W, int H)
        {
            DateTime now = DateTime.Now;
            double pos = NpPosition();              // audio position on the progress bar
            double lpos = pos - OffsetNow();         // position inside the lyric timeline (+offset = lyrics later)
            double t = now.TimeOfDay.TotalSeconds;
            float ease = npEntering ? Math.Min(1f, npEnterFrame / 16f) : 1f;
            ease = 1f - (1f - ease) * (1f - ease);

            // which lyric line is current (decided before the glow so the aurora reacts this frame)
            Lyrics lyr = npLrc;
            int idx = -1;
            bool synced = lyr != null && lyr.Synced;
            if (synced)
            {
                List<LrcLine> L = lyr.Lines;
                for (int i = 0; i < L.Count; i++)
                    if (L[i].T <= lpos + LineLead) idx = i;
                    else break;
                if (idx != (int)npLineSeen) { npLineSeen = idx; npLineAt = now; }
            }
            else if (npLineSeen != -900) { npLineSeen = -900; npLineAt = DateTime.MinValue; }
            float since = (synced && npLineAt != DateTime.MinValue) ? (float)(now - npLineAt).TotalSeconds : 9f;
            float pop = (float)Math.Exp(-since * 8.5);          // 1 right after a line change -> 0

            // ---- backdrop: cached base (scrim + accents + slow aurora), lyric-change flare, dust
            DrawLayerBase(g, W, H, t);
            DrawFlare(g, W, H, pop);
            DrawDust(g, W, H, t);

            float slide = (1f - ease) * 26f * s;
            bool playing = media != null && media.Playing;

            // ---- the record (left), with title / artist / album under it
            float discSz = Math.Min(286f * s, H * 0.34f);
            float dcx = margin + 92f * s + discSz / 2f;
            float dcy = H * 0.41f + slide;
            DrawDisc(g, new RectangleF(dcx - discSz / 2f, dcy - discSz / 2f, discSz, discSz), t, playing, pop);

            float capW = discSz + 170f * s;
            float capX = dcx - capW / 2f;
            float capY = dcy + discSz / 2f + 26f * s;
            string capTitle = TitleOf();
            if (capTitle.Length == 0) capTitle = "Nothing playing";
            Ui.Text(g, capTitle, fonts.GetScript(18f, capTitle), Color.FromArgb(255, 255, 255, 255),
                new RectangleF(capX, capY, capW, 28f * s), StringAlignment.Center, StringAlignment.Near, false, true);
            string capArtist = ArtistOf();
            if (capArtist.Length > 0)
                Ui.Text(g, capArtist, fonts.GetScript(13.5f, capArtist), Color.FromArgb(214, 255, 255, 255),
                    new RectangleF(capX, capY + 30f * s, capW, 20f * s), StringAlignment.Center, StringAlignment.Near, false, true);
            string capAlbum = media != null ? (media.Album ?? "") : "";
            if (capAlbum.Length > 0)
                Ui.Text(g, capAlbum, fonts.GetScript(11.5f, capAlbum), Color.FromArgb(150, 255, 255, 255),
                    new RectangleF(capX, capY + 52f * s, capW, 18f * s), StringAlignment.Center, StringAlignment.Near, false, true);

            // ---- the lyric stage (right): no box, text floats over the aurora
            float lx0 = dcx + discSz * 0.5f + 104f * s;
            float lw = W - lx0 - margin - 34f * s;
            float cx = lx0 + lw / 2f;
            float cy = H * 0.455f + slide;

            DrawLyricsBlock(g, cx, cy, lw, lpos, idx, lyr, pop);

            // ---- transport (below the stage), bare glyphs with a soft glow on hover
            float bw = 42f * s, bgap = 26f * s;
            float bx = cx - (bw * 3 + bgap * 2) / 2f, by = H - 126f * s, bh = 32f * s;
            int repeat = media != null ? media.Repeat : -1;
            for (int i = 0; i < 4; i++)
            {
                // 0 prev, 1 play/pause, 2 next sit centred; 3 loop is a toggle to the right of them
                RectangleF cr = i < 3
                    ? new RectangleF(bx + i * (bw + bgap), by, bw, bh)
                    : new RectangleF(bx + 3 * (bw + bgap), by, bw, bh);
                bool hov = hoverHot == hots.Count;
                if (hov)
                {
                    using (var gp = new GraphicsPath())
                    {
                        float gr = 30f * s;
                        gp.AddEllipse(cr.X + bw / 2f - gr, cr.Y + bh / 2f - gr, gr * 2, gr * 2);
                        using (var pg = new PathGradientBrush(gp))
                        {
                            pg.CenterColor = Color.FromArgb(70, npAccent);
                            pg.SurroundColors = new Color[] { Color.FromArgb(0, npAccent) };
                            g.FillPath(pg, gp);
                        }
                    }
                }
                if (i == 3)
                {
                    bool on = repeat == 1 || repeat == 2;
                    Color lc = on ? Color.FromArgb(hov ? 255 : 235, npAccent)
                                  : Color.FromArgb(hov ? 255 : 190, 255, 255, 255);
                    Ui.Glyph(g, repeat == 1 ? "loop1" : "loop", new RectangleF(cr.X + (bw - bh) / 2f, cr.Y, bh, bh), lc, 1.9f * s);
                    hots.Add(new Hot { R = new RectangleF(cr.X - 8f * s, cr.Y - 8f * s, cr.Width + 16f * s, cr.Height + 16f * s), Cursor = 1, Click = delegate { NpCycleRepeat(); } });
                    continue;
                }
                string gl = i == 0 ? "prev" : (i == 1 ? (playing ? "pause" : "play") : "next");
                Ui.Glyph(g, gl, new RectangleF(cr.X + (bw - bh) / 2f, cr.Y, bh, bh),
                    Color.FromArgb(hov ? 255 : (i == 1 ? 246 : 226), 255, 255, 255), 2.1f * s);
                int cmd = i;
                hots.Add(new Hot { R = new RectangleF(cr.X - 8f * s, cr.Y - 8f * s, cr.Width + 16f * s, cr.Height + 16f * s), Cursor = 1, Click = delegate { MediaCommand(cmd); } });
            }

            // ---- progress line
            float barX = margin + 42f * s, barW = W - 2f * barX, barY = H - 44f * s, barH = 4f * s;
            using (GraphicsPath bp = Ui.Round(new RectangleF(barX, barY, barW, barH), 2f * s))
            using (var tb = new SolidBrush(Color.FromArgb(52, 255, 255, 255)))
                g.FillPath(tb, bp);
            float frac = npDur > 1 ? (float)Math.Max(0f, Math.Min(1f, pos / npDur)) : 0f;
            if (frac > 0.0005f)
            {
                float fw = Math.Max(barH, barW * frac);
                using (GraphicsPath bp = Ui.Round(new RectangleF(barX, barY, fw, barH), 2f * s))
                using (var pb = new SolidBrush(Color.FromArgb(240, 255, 255, 255)))
                    g.FillPath(pb, bp);
                using (var kb = new SolidBrush(Color.White))
                    g.FillEllipse(kb, barX + barW * frac - 4.2f * s, barY + barH / 2f - 4.2f * s, 8.4f * s, 8.4f * s);
            }
            Ui.Text(g, FmtTime(pos), fonts.Get(10.5f, true), Color.FromArgb(208, 255, 255, 255), new RectangleF(barX, barY - 21f * s, 80f * s, 16f * s), StringAlignment.Near, StringAlignment.Near, false, false);
            Ui.Text(g, npDur > 1 ? FmtTime(npDur) : "", fonts.Get(10.5f, true), Color.FromArgb(165, 255, 255, 255), new RectangleF(barX + barW - 80f * s, barY - 21f * s, 80f * s, 16f * s), StringAlignment.Far, StringAlignment.Near, false, false);

            // ---- lyrics offset chips (bottom right, just above the progress line)
            float obw = 64f * s, obh = 30f * s, ogap = 8f * s, orw = 132f * s;
            float oy = H - 100f * s;
            float ox = W - margin - 42f * s - orw - ogap - obw * 2 - ogap;
            for (int i = 0; i < 2; i++)
            {
                RectangleF orr = new RectangleF(ox + i * (obw + ogap), oy, obw, obh);
                bool hov = hoverHot == hots.Count;
                Frost(g, orr, obh / 2f, hov ? 112 : 62, Color.FromArgb(hov ? 84 : 42, 255, 255, 255));
                Ui.Text(g, i == 0 ? "\u2212" : "+", fonts.Get(15f, true), Color.FromArgb(240, 255, 255, 255), orr, StringAlignment.Center, StringAlignment.Center, false, false);
                double d = i == 0 ? -0.5 : 0.5;
                hots.Add(new Hot { R = orr, Cursor = 1, Click = delegate { NpOffsetBy(d); } });
            }
            double effOff = OffsetNow();
            bool ownOff = HasOwnOffset();
            string offTxt = string.Format(CultureInfo.InvariantCulture, "Offset {0}{1:0.0}s", effOff >= 0 ? "+" : "", effOff);
            RectangleF offR = new RectangleF(ox + 2f * (obw + ogap), oy, orw, obh);
            Color offCol = ownOff ? Color.FromArgb(235, npAccent) : Color.FromArgb(210, 255, 255, 255);
            Ui.Text(g, offTxt, fonts.Get(10.5f, true), offCol, offR, StringAlignment.Near, StringAlignment.Center, false, false);
            if (ownOff)
            {
                // the value belongs to this track; a click on the label returns it to the shared base
                float ow = Ui.Measure(g, offTxt, fonts.Get(10.5f, true)).Width;
                hots.Add(new Hot { R = new RectangleF(offR.X - 4f * s, offR.Y, ow + 12f * s, offR.Height), Cursor = 1, Click = delegate { NpOffsetReset(); } });
            }

            // ---- back chip (top-left)
            RectangleF chip = new RectangleF(margin + 12f * s, 26f * s, 122f * s, 40f * s);
            bool chov = hoverHot == hots.Count;
            Frost(g, chip, chip.Height / 2f, chov ? 120 : 84, Color.FromArgb(chov ? 96 : 58, 255, 255, 255));
            Ui.Text(g, "\u2039  Home", fonts.Get(12f, true), Color.FromArgb(248, 255, 255, 255), chip, StringAlignment.Center, StringAlignment.Center, false, false);
            hots.Add(new Hot { R = chip, Cursor = 1, Click = delegate { LeaveNowPlaying(true); } });

            // ---- auto-open chip (top-right)
            RectangleF ac = new RectangleF(W - margin - 12f * s - 164f * s, 26f * s, 164f * s, 40f * s);
            bool ahov = hoverHot == hots.Count;
            Frost(g, ac, ac.Height / 2f, ahov ? 120 : 84, set.AutoLyrics ? Color.FromArgb(155, 255, 112, 104) : Color.FromArgb(ahov ? 96 : 58, 255, 255, 255));
            Ui.Text(g, "Auto-open  " + (set.AutoLyrics ? "On" : "Off"), fonts.Get(11.5f, true), Color.FromArgb(246, 255, 255, 255), ac, StringAlignment.Center, StringAlignment.Center, false, false);
            hots.Add(new Hot { R = ac, Cursor = 1, Click = delegate { set.AutoLyrics = !set.AutoLyrics; set.Save(); Redraw(); } });

            // entrance soft fade
            if (ease < 1f)
            {
                using (var fb = new SolidBrush(Color.FromArgb((int)((1f - ease) * 120f), 0, 0, 0)))
                    g.FillRectangle(fb, 0, 0, W, H);
            }
        }

        static string FmtTime(double sec)
        {
            int t = (int)Math.Max(0, sec);
            return (t / 60) + ":" + (t % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>Rough singing time of a lyric line in seconds, independent of language: one unit per
        /// kana / Han / Hangul / Thai / Lao / Khmer / Myanmar character (those scripts are syllabic or
        /// near enough), one unit per three letters of an alphabetic word. Used only as an upper bound
        /// for the karaoke sweep, so the line finishes when it is sung instead of when the next line
        /// happens to start. Returns 0 for an instrumental marker (a line of notes), which keeps the
        /// sweep spread over the whole gap.</summary>
        static double SungSeconds(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            double units = 0, letters = 0, digits = 0;
            bool inWord = false, onlyMarks = true;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (IsNoteMark(c)) { if (inWord) { units += WordUnits(letters); letters = 0; inWord = false; } continue; }
                onlyMarks = false;
                if (IsSyllableScript(c))
                {
                    if (inWord) { units += WordUnits(letters); letters = 0; inWord = false; }
                    units += 1.0;
                    continue;
                }
                if (char.IsDigit(c)) { digits++; continue; }
                if (char.IsLetter(c)) { letters += 1; inWord = true; continue; }
                if (inWord) { units += WordUnits(letters); letters = 0; inWord = false; }
            }
            if (inWord) units += WordUnits(letters);
            units += digits * 1.2;                       // "1 2 3 4" in a chorus is sung
            if (onlyMarks || units <= 0) return 0;
            return units * 0.30;
        }

        static double WordUnits(double letters)
        {
            double u = Math.Max(1.0, Math.Round(letters / 3.0));
            return u;
        }

        static bool IsNoteMark(char c)
        {
            return c == '\u266A' || c == '\u266B' || c == '\u2026' || c == '.' || c == '\u00B7' || c == '-' ||
                   char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c);
        }

        static bool IsSyllableScript(char c)
        {
            return (c >= 0x3040 && c <= 0x30FF) || (c >= 0x31F0 && c <= 0x31FF) ||   // kana
                   (c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF) ||   // Han
                   (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF) ||   // Hangul
                   (c >= 0x0E00 && c <= 0x0EFF) || (c >= 0x1000 && c <= 0x109F) ||   // Thai, Lao, Myanmar
                   (c >= 0x1780 && c <= 0x17FF);                                     // Khmer
        }

        void DrawLyricsBlock(Graphics g, float cx, float cy, float lw, double pos, int idx, Lyrics lyr, float pop)
        {
            if (lyr == null)
            {
                float pulse = 0.55f + 0.35f * (float)Math.Sin(DateTime.Now.TimeOfDay.TotalSeconds * 3.2);
                Ui.Text(g, "Finding lyrics\u2026", fonts.Get(24f, true), Color.FromArgb((int)(200 * pulse), 255, 255, 255), new RectangleF(cx - lw / 2f, cy - 20f * s, lw, 44f * s), StringAlignment.Center, StringAlignment.Center, false, false);
                return;
            }
            if (lyr.Instrumental)
            {
                Ui.Text(g, "\u266A", fonts.Get(54f, true), Color.FromArgb(220, 255, 255, 255), new RectangleF(cx - lw / 2f, cy - 120f * s, lw, 70f * s), StringAlignment.Center, StringAlignment.Center, false, false);
                Ui.Text(g, "Instrumental", fonts.Get(24f, true), Color.FromArgb(185, 255, 255, 255), new RectangleF(cx - lw / 2f, cy - 30f * s, lw, 40f * s), StringAlignment.Center, StringAlignment.Center, false, false);
                return;
            }
            if (!lyr.Synced)
            {
                if (lyr.Plain.Length == 0)
                {
                    string note = lyr.Note.Length > 0 ? lyr.Note : "No lyrics found for this track";
                    Ui.Text(g, "\u266A", fonts.Get(54f, true), Color.FromArgb(220, 255, 255, 255), new RectangleF(cx - lw / 2f, cy - 130f * s, lw, 70f * s), StringAlignment.Center, StringAlignment.Center, false, false);
                    Ui.Text(g, note, fonts.Get(22f, true), Color.FromArgb(190, 255, 255, 255), new RectangleF(cx - lw / 2f, cy - 40f * s, lw, 44f * s), StringAlignment.Center, StringAlignment.Center, false, false);
                    string sub = TitleOf().Length > 0
                        ? TitleOf() + (ArtistOf().Length > 0 ? "  \u00B7  " + ArtistOf() : "")
                        : "Play a song in Spotify, a browser or any player \u2014 its lyrics show up here";
                    Ui.Text(g, sub, fonts.GetScript(13f, sub), Color.FromArgb(150, 255, 255, 255), new RectangleF(cx - lw / 2f, cy + 8f * s, lw, 24f * s), StringAlignment.Center, StringAlignment.Center, false, true);
                    return;
                }
                // plain lyrics: blocks scroll through by track progress, current block bright
                string[] raw = lyr.Plain.Replace("\r", "").Split('\n');
                var lines = new List<string>();
                foreach (string r in raw) { string t = r.Trim(); if (t.Length > 0) lines.Add(t); }
                if (lines.Count == 0) return;
                double fr = npDur > 1 ? Math.Max(0, Math.Min(0.999, pos / npDur)) : 0;
                int curPlain = (int)(fr * lines.Count);
                DrawLineStack(g, cx, cy - 14f * s, lw, lines, curPlain);
                Ui.Text(g, "UNSYNCED  \u00B7  shown in order, not timed to this version", fonts.Get(10f, true),
                    Color.FromArgb(132, 255, 255, 255), new RectangleF(cx - lw / 2f, cy + 190f * s, lw, 18f * s),
                    StringAlignment.Center, StringAlignment.Center, false, false);
                return;
            }

            List<LrcLine> L = lyr.Lines;
            float shift = pop * 42f * s;           // the whole stack rises as the new line lands
            Color white = Color.FromArgb(255, 255, 255, 255);

            // soft accent streak behind the stage on every line change
            if (pop > 0.02f && idx >= 0)
            {
                float sw2 = lw * 0.92f, sh2 = 104f * s;
                var sr = new RectangleF(cx - sw2 / 2f, cy - sh2 / 2f, sw2, sh2);
                using (var lg = new LinearGradientBrush(sr, Color.Black, Color.Black, 0f))
                {
                    var cb = new ColorBlend(3);
                    int sa = (int)(74 * pop);
                    cb.Colors = new Color[] { Color.FromArgb(0, npAccent), Color.FromArgb(sa, npAccent), Color.FromArgb(0, npAccent) };
                    cb.Positions = new float[] { 0f, 0.5f, 1f };
                    lg.InterpolationColors = cb;
                    g.FillRectangle(lg, sr);
                }
            }

            if (idx < 0)
            {
                // intro: the first lines wait below the centre, the first one closest to it
                for (int k = 0; k < 4 && k < L.Count; k++)
                {
                    float yy = cy + k * 96f * s;
                    int fs = k == 0 ? 36 : (k == 1 ? 29 : (k == 2 ? 25 : 22));
                    int al = k == 0 ? 236 : (k == 1 ? 190 : (k == 2 ? 132 : 86));
                    Ui.Text(g, L[k].Text, fonts.GetScript(fs, L[k].Text), Color.FromArgb(al, 255, 255, 255),
                        new RectangleF(cx - lw / 2f, yy - 22f * s, lw, 44f * s), StringAlignment.Center, StringAlignment.Center, false, true);
                }
                return;
            }

            // ---- neighbours: above shrinks away, below waits
            for (int k = 1; k <= 3; k++)
            {
                int up = idx - k, dn = idx + k;
                if (up >= 0)
                {
                    float[] ys = { 0f, 106f * s, 160f * s, 206f * s };
                    int[] fs = { 0, 29, 25, 22 };
                    int[] al = { 0, 104, 72, 48 };
                    Ui.Text(g, L[up].Text, fonts.GetScript(fs[k], L[up].Text), Color.FromArgb(al[k], 255, 255, 255),
                        new RectangleF(cx - lw / 2f, cy - ys[k] + shift - 22f * s, lw, 44f * s), StringAlignment.Center, StringAlignment.Center, false, true);
                }
                if (dn < L.Count)
                {
                    float[] ys = { 0f, 104f * s, 158f * s, 204f * s };
                    int[] fs = { 0, 30, 25, 22 };
                    int[] al = { 0, 152, 108, 70 };
                    Ui.Text(g, L[dn].Text, fonts.GetScript(fs[k], L[dn].Text), Color.FromArgb(al[k], 255, 255, 255),
                        new RectangleF(cx - lw / 2f, cy + ys[k] + shift - 22f * s, lw, 44f * s), StringAlignment.Center, StringAlignment.Center, false, true);
                }
            }

            // ---- current line: big, springs in, breathes, karaoke-swept with a light front
            LrcLine cur = L[idx];
            double nextT = idx + 1 < L.Count ? L[idx + 1].T : (npDur > cur.T + 0.5 ? npDur : cur.T + 4.0);
            // a line is sung for about as long as its text takes. Without this cap, a long instrumental
            // gap before the next timestamp made the sweep crawl through the silence for seconds.
            double span = nextT - cur.T;
            double sung = SungSeconds(cur.Text);
            if (sung > 0 && sung < span) span = Math.Max(0.45, sung);
            float sweep = span > 0.02 ? (float)Math.Max(0f, Math.Min(1f, (pos - cur.T) / span)) : 1f;
            float breath = 0.016f * (float)Math.Sin(pos * 5.4);
            float k2 = 1f + 0.12f * pop + breath;

            string text = cur.Text;
            Font cf = fonts.GetScript(50f, text);
            float mw = Ui.Measure(g, text, cf).Width;
            float fit = 1f;
            float maxW = lw - 14f * s;
            if (mw * k2 > maxW && mw > 0) fit = maxW / (mw * k2);   // fit after the pop scale, so no ellipsis
            float ks = k2 * fit;
            float cyCur = cy + shift;

            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cyCur);
            g.ScaleTransform(ks, ks);
            RectangleF tr = new RectangleF(-lw / 2f, -36f * s, lw, 72f * s);
            Ui.Text(g, text, cf, Color.FromArgb(198, 255, 255, 255), tr, StringAlignment.Center, StringAlignment.Center, false, true);
            if (sweep > 0.002f)
            {
                GraphicsState st2 = g.Save();
                float cw = lw * sweep + 4f;
                float cxp = Ui.IsRtl(text) ? lw / 2f - lw * sweep : -lw / 2f - 4f;
                g.SetClip(new RectangleF(cxp, -70f * s, cw, 140f * s), CombineMode.Intersect);
                Ui.Text(g, text, cf, white, tr, StringAlignment.Center, StringAlignment.Center, false, true);
                g.Restore(st2);
            }
            g.Restore(st);

            // light front riding the sweep edge
            float twp = mw * fit * ks;
            if (sweep > 0.015f && sweep < 0.99f && twp > 40f)
            {
                float left = cx - twp / 2f;
                float fx = Ui.IsRtl(text) ? (left + twp * (1f - sweep)) : (left + twp * sweep);
                float fw = 30f * s, fh = 84f * s * k2;
                var fr = new RectangleF(fx - fw / 2f, cyCur - fh / 2f, fw, fh);
                using (var lg = new LinearGradientBrush(fr, Color.Black, Color.Black, 0f))
                {
                    var cb = new ColorBlend(3);
                    cb.Colors = new Color[] { Color.FromArgb(0, npAccent), Color.FromArgb((int)(118 + 70 * pop), npAccent), Color.FromArgb(0, npAccent) };
                    cb.Positions = new float[] { 0f, 0.5f, 1f };
                    lg.InterpolationColors = cb;
                    using (var fb = new SolidBrush(Color.FromArgb(84, npAccent)))
                    using (var gp = new GraphicsPath())
                    {
                        gp.AddEllipse(fx - 5f * s, cyCur - 5f * s, 10f * s, 10f * s);
                        g.FillRectangle(lg, fr);
                        g.FillPath(fb, gp);
                    }
                }
            }

            // accent underline grows with the line, dot at its head
            float uw = twp * 0.5f;
            float ux = cx - uw / 2f, uy = cyCur + 46f * s * k2;
            using (var ub = new SolidBrush(Color.FromArgb((int)(200 * (0.32f + 0.68f * sweep)), npAccent)))
                g.FillRectangle(ub, ux, uy, Math.Max(8f * s, uw * sweep), 3f * s);
            if (sweep > 0.01f && sweep < 0.99f)
                using (var db = new SolidBrush(Color.FromArgb(235, npAccent)))
                    g.FillEllipse(db, ux + uw * sweep - 3.5f * s, uy - 2f * s, 7f * s, 7f * s);
        }

        void DrawLineStack(Graphics g, float cx, float cy, float lw, List<string> lines, int cur)
        {
            for (int k = -3; k <= 3; k++)
            {
                int i = cur + k;
                if (i < 0 || i >= lines.Count) continue;
                float y = cy + k * 56f * s;
                int al = k == 0 ? 255 : (Math.Abs(k) == 1 ? 178 : (Math.Abs(k) == 2 ? 116 : 64));
                int fs = k == 0 ? 36 : (Math.Abs(k) == 1 ? 26 : 21);
                Ui.Text(g, lines[i], fonts.GetScript(fs, lines[i]), Color.FromArgb(al, 255, 255, 255),
                    new RectangleF(cx - lw / 2f, y - 24f * s, lw, 48f * s), StringAlignment.Center, StringAlignment.Center, false, true);
            }
        }
    }
}
