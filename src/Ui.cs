using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Launchpad
{
    internal sealed class Fonts : IDisposable
    {
        readonly float s;
        readonly Dictionary<string, Font> cache = new Dictionary<string, Font>();

        public Fonts(float scale) { s = scale; }

        public Font Get(float px, bool bold) { return Get(px, bold, false); }

        public Font Get(float px, bool bold, bool italic)
        {
            string k = px.ToString("0.0") + (bold ? "b" : "r") + (italic ? "i" : "");
            Font f;
            if (cache.TryGetValue(k, out f)) return f;
            FontStyle st = FontStyle.Bold; // operator preference: all UI text bold
            if (italic) st |= FontStyle.Italic;
            f = new Font("Segoe UI", px * s, st, GraphicsUnit.Pixel);
            cache[k] = f;
            return f;
        }

        static readonly HashSet<string> installed = LoadInstalled();

        static HashSet<string> LoadInstalled()
        {
            var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { foreach (FontFamily ff in FontFamily.Families) h.Add(ff.Name); }
            catch { }
            return h;
        }

        static bool Has(string family) { return installed.Contains(family); }

        /// <summary>Script-aware font: lyrics can be in any language, so the line is drawn with a family
        /// that actually has those glyphs (CJK, Hangul, Indic, Thai...), bold when the family has bold.</summary>
        public Font GetScript(float px, string text)
        {
            // 0 latin, 1 japanese, 2 chinese, 3 korean, 4 indic, 5 thai, 6 right-to-left (Arabic/Hebrew),
            // 7 khmer, 8 myanmar, 9 lao
            int script = Ui.ScriptOf(text);
            string[] prefs;
            switch (script)
            {
                case 1: prefs = new string[] { "Yu Gothic UI", "Meiryo UI", "MS Gothic", "Microsoft YaHei UI", "Segoe UI" }; break;
                case 2: prefs = new string[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Yu Gothic UI", "Segoe UI" }; break;
                case 3: prefs = new string[] { "Malgun Gothic", "Gulim", "Microsoft YaHei UI", "Segoe UI" }; break;
                case 4: prefs = new string[] { "Nirmala UI", "Mangal", "Segoe UI" }; break;
                case 5: prefs = new string[] { "Leelawadee UI", "Tahoma", "Segoe UI" }; break;
                // Tahoma ships with Arabic and Hebrew on every Windows and has a real bold
                case 6: prefs = new string[] { "Tahoma", "Segoe UI", "Arial" }; break;
                case 7: prefs = new string[] { "Khmer UI", "Leelawadee UI", "Segoe UI" }; break;
                case 8: prefs = new string[] { "Myanmar Text", "Segoe UI" }; break;
                case 9: prefs = new string[] { "Leelawadee UI", "Tahoma", "Segoe UI" }; break;
                default: prefs = new string[] { "Segoe UI" }; break;
            }
            string fam = "Segoe UI";
            foreach (string p in prefs) { if (Has(p)) { fam = p; break; } }
            string k = px.ToString("0.0") + "|" + fam;
            Font f;
            if (cache.TryGetValue(k, out f)) return f;
            FontStyle st = FontStyle.Bold;
            try
            {
                using (var ff = new FontFamily(fam))
                    if (!ff.IsStyleAvailable(FontStyle.Bold)) st = FontStyle.Regular;
            }
            catch { st = FontStyle.Bold; fam = "Segoe UI"; }
            try { f = new Font(fam, px * s, st, GraphicsUnit.Pixel); }
            catch { f = new Font("Segoe UI", px * s, FontStyle.Bold, GraphicsUnit.Pixel); }
            cache[k] = f;
            return f;
        }

        public void Dispose()
        {
            foreach (Font f in cache.Values) f.Dispose();
            cache.Clear();
        }
    }

    internal static class Ui
    {
        /// <summary>Dominant script of a line: 0 latin/other, 1 kana, 2 Han, 3 Hangul, 4 Indic, 5 Thai,
        /// 6 right-to-left (Arabic/Hebrew), 7 Khmer, 8 Myanmar, 9 Lao.</summary>
        public static int ScriptOf(string t)
        {
            if (string.IsNullOrEmpty(t)) return 0;
            int kana = 0, han = 0, han2 = 0, rtl = 0, indic = 0, thai = 0, khmer = 0, myanmar = 0, lao = 0;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (c < 0x0590) continue;
                if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x31F0 && c <= 0x31FF)) kana++;
                else if (c >= 0x4E00 && c <= 0x9FFF) han++;
                else if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF) || (c >= 0x3130 && c <= 0x318F)) han2++;
                else if ((c >= 0x0600 && c <= 0x06FF) || (c >= 0x0750 && c <= 0x077F) || (c >= 0xFB50 && c <= 0xFDFF) || (c >= 0xFE70 && c <= 0xFEFF) || (c >= 0x0590 && c <= 0x05FF)) rtl++;
                else if (c >= 0x0900 && c <= 0x0DFF) indic++;
                else if (c >= 0x0E00 && c <= 0x0E7F) thai++;
                else if (c >= 0x0E80 && c <= 0x0EFF) lao++;
                else if (c >= 0x1000 && c <= 0x109F) myanmar++;
                else if (c >= 0x1780 && c <= 0x17FF) khmer++;
            }
            if (kana > 0) return 1;
            if (han2 > 0) return 3;
            if (han > 0) return 2;
            if (indic > 0) return 4;
            if (thai > 0) return 5;
            if (khmer > 0) return 7;
            if (myanmar > 0) return 8;
            if (lao > 0) return 9;
            if (rtl > 0) return 6;
            return 0;
        }

        public static bool IsRtl(string t) { return ScriptOf(t) == 6; }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0.6f)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static SizeF Measure(Graphics g, string text, Font f)
        {
            if (string.IsNullOrEmpty(text)) return new SizeF(0, 0);
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
                return g.MeasureString(text, f, 10000, sf);
            }
        }

        public static void Text(Graphics g, string text, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v, bool wrap, bool ellipsis)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.Alignment = h;
                sf.LineAlignment = v;
                sf.FormatFlags = wrap ? (StringFormatFlags)(StringFormatFlags.LineLimit) : StringFormatFlags.NoWrap;
                sf.Trimming = ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None;
                sf.HotkeyPrefix = HotkeyPrefix.None;
                // right-to-left lines (Arabic, Hebrew) are laid out from the right edge
                if (IsRtl(text)) sf.FormatFlags |= StringFormatFlags.DirectionRightToLeft;
                // light text gets a soft drop shadow so it stays readable over live wallpaper frames
                if (c.A > 40 && (c.R + c.G + c.B) > 480)
                {
                    float dy = Math.Max(1f, f.Size * 0.07f);
                    using (var sh = new SolidBrush(Color.FromArgb((int)(c.A * 0.55f), 0, 0, 0)))
                        g.DrawString(text, f, sh, new RectangleF(r.X, r.Y + dy, r.Width, r.Height), sf);
                }
                using (var br = new SolidBrush(c))
                    g.DrawString(text, f, br, r, sf);
            }
        }

        /// <summary>Vector glyphs. Coordinates are in 0..1 of the supplied square.</summary>
        public static void Glyph(Graphics g, string name, RectangleF r, Color c, float stroke)
        {
            float x = r.X, y = r.Y, w = r.Width, h = r.Height;
            switch (name)
            {
                case "search":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawEllipse(pen, x + w * 0.12f, y + h * 0.12f, w * 0.56f, h * 0.56f);
                        g.DrawLine(pen, x + w * 0.60f, y + h * 0.60f, x + w * 0.88f, y + h * 0.88f);
                    }
                    break;
                case "grid":
                    using (var b = new SolidBrush(c))
                    {
                        float a = w * 0.34f, gp = w * 0.10f, rad = w * 0.08f;
                        DrawFilledRound(g, new RectangleF(x, y, a, a), rad, b);
                        DrawFilledRound(g, new RectangleF(x + a + gp, y, a, a), rad, b);
                        DrawFilledRound(g, new RectangleF(x, y + a + gp, a, a), rad, b);
                        DrawFilledRound(g, new RectangleF(x + a + gp, y + a + gp, a, a), rad, b);
                    }
                    break;
                case "image":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.LineJoin = LineJoin.Round;
                        using (GraphicsPath p = Round(new RectangleF(x + w * 0.1f, y + h * 0.16f, w * 0.8f, h * 0.68f), w * 0.14f))
                            g.DrawPath(pen, p);
                        using (var b = new SolidBrush(c)) g.FillEllipse(b, x + w * 0.27f, y + h * 0.32f, w * 0.14f, h * 0.14f);
                        g.DrawLines(pen, new PointF[] {
                            new PointF(x + w * 0.2f, y + h * 0.72f),
                            new PointF(x + w * 0.42f, y + h * 0.52f),
                            new PointF(x + w * 0.58f, y + h * 0.66f),
                            new PointF(x + w * 0.7f, y + h * 0.54f),
                            new PointF(x + w * 0.82f, y + h * 0.66f)
                        });
                    }
                    break;
                case "widgets":
                    using (var b = new SolidBrush(c))
                    {
                        float rad = w * 0.1f;
                        DrawFilledRound(g, new RectangleF(x + w * 0.12f, y + h * 0.12f, w * 0.34f, h * 0.76f), rad, b);
                        DrawFilledRound(g, new RectangleF(x + w * 0.54f, y + h * 0.12f, w * 0.34f, h * 0.34f), rad, b);
                        DrawFilledRound(g, new RectangleF(x + w * 0.54f, y + h * 0.54f, w * 0.34f, h * 0.34f), rad, b);
                    }
                    break;
                case "power":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawArc(pen, x + w * 0.14f, y + h * 0.18f, w * 0.72f, h * 0.72f, -60f, 300f);
                        g.DrawLine(pen, x + w * 0.5f, y + h * 0.08f, x + w * 0.5f, y + h * 0.5f);
                    }
                    break;
                case "left":
                case "right":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                        if (name == "left")
                            g.DrawLines(pen, new PointF[] { new PointF(x + w * 0.62f, y + h * 0.18f), new PointF(x + w * 0.34f, y + h * 0.5f), new PointF(x + w * 0.62f, y + h * 0.82f) });
                        else
                            g.DrawLines(pen, new PointF[] { new PointF(x + w * 0.38f, y + h * 0.18f), new PointF(x + w * 0.66f, y + h * 0.5f), new PointF(x + w * 0.38f, y + h * 0.82f) });
                    }
                    break;
                case "play":
                    using (var b = new SolidBrush(c))
                        g.FillPolygon(b, new PointF[] { new PointF(x + w * 0.30f, y + h * 0.18f), new PointF(x + w * 0.30f, y + h * 0.82f), new PointF(x + w * 0.84f, y + h * 0.5f) });
                    break;
                case "pause":
                    using (var b = new SolidBrush(c))
                    {
                        DrawFilledRound(g, new RectangleF(x + w * 0.26f, y + h * 0.2f, w * 0.16f, h * 0.6f), w * 0.05f, b);
                        DrawFilledRound(g, new RectangleF(x + w * 0.58f, y + h * 0.2f, w * 0.16f, h * 0.6f), w * 0.05f, b);
                    }
                    break;
                case "prev":
                    using (var b = new SolidBrush(c))
                    {
                        DrawFilledRound(g, new RectangleF(x + w * 0.16f, y + h * 0.2f, w * 0.12f, h * 0.6f), w * 0.04f, b);
                        g.FillPolygon(b, new PointF[] { new PointF(x + w * 0.84f, y + h * 0.18f), new PointF(x + w * 0.84f, y + h * 0.82f), new PointF(x + w * 0.32f, y + h * 0.5f) });
                    }
                    break;
                case "next":
                    using (var b = new SolidBrush(c))
                    {
                        DrawFilledRound(g, new RectangleF(x + w * 0.72f, y + h * 0.2f, w * 0.12f, h * 0.6f), w * 0.04f, b);
                        g.FillPolygon(b, new PointF[] { new PointF(x + w * 0.16f, y + h * 0.18f), new PointF(x + w * 0.16f, y + h * 0.82f), new PointF(x + w * 0.68f, y + h * 0.5f) });
                    }
                    break;
                case "check":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                        g.DrawLines(pen, new PointF[] { new PointF(x + w * 0.16f, y + h * 0.54f), new PointF(x + w * 0.4f, y + h * 0.78f), new PointF(x + w * 0.86f, y + h * 0.24f) });
                    }
                    break;
                case "plus":
                    using (var pen = new Pen(c, stroke))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, x + w * 0.5f, y + h * 0.2f, x + w * 0.5f, y + h * 0.8f);
                        g.DrawLine(pen, x + w * 0.2f, y + h * 0.5f, x + w * 0.8f, y + h * 0.5f);
                    }
                    break;
                case "loop":
                case "loop1":
                    // two arrowed half-loops (Feather "repeat" geometry on a 24x24 grid)
                    using (var pen = new Pen(c, stroke))
                    using (var top = new GraphicsPath())
                    using (var bot = new GraphicsPath())
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                        float u = w / 24f, v = h / 24f, ox = x, oy = y;
                        // top track: short leg up, round the corner, across, arrow head on the right
                        top.AddLine(ox + 3f * u, oy + 11f * v, ox + 3f * u, oy + 9f * v);
                        top.AddArc(ox + 3f * u, oy + 5f * v, 8f * u, 8f * v, 180f, 90f);
                        top.AddLine(ox + 7f * u, oy + 5f * v, ox + 21f * u, oy + 5f * v);
                        g.DrawPath(pen, top);
                        g.DrawLines(pen, new PointF[] {
                            new PointF(ox + 17f * u, oy + 1f * v), new PointF(ox + 21f * u, oy + 5f * v), new PointF(ox + 17f * u, oy + 9f * v) });
                        // bottom track: mirror image
                        bot.AddLine(ox + 21f * u, oy + 13f * v, ox + 21f * u, oy + 15f * v);
                        bot.AddArc(ox + 13f * u, oy + 11f * v, 8f * u, 8f * v, 0f, 90f);
                        bot.AddLine(ox + 17f * u, oy + 19f * v, ox + 3f * u, oy + 19f * v);
                        g.DrawPath(pen, bot);
                        g.DrawLines(pen, new PointF[] {
                            new PointF(ox + 7f * u, oy + 15f * v), new PointF(ox + 3f * u, oy + 19f * v), new PointF(ox + 7f * u, oy + 23f * v) });
                        if (name == "loop1")
                        {
                            // the "1": a small slanted flag and stem between the two tracks
                            g.DrawLines(pen, new PointF[] {
                                new PointF(ox + 10.4f * u, oy + 10.2f * v), new PointF(ox + 12.2f * u, oy + 8.6f * v), new PointF(ox + 12.2f * u, oy + 15.4f * v) });
                        }
                    }
                    break;
                case "note":
                    // beamed eighth notes: two stems, a slanted beam and two note heads
                    using (var pen = new Pen(c, stroke))
                    using (var b = new SolidBrush(c))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                        g.DrawLine(pen, x + w * 0.34f, y + h * 0.70f, x + w * 0.34f, y + h * 0.24f);
                        g.DrawLine(pen, x + w * 0.78f, y + h * 0.62f, x + w * 0.78f, y + h * 0.16f);
                        g.DrawLine(pen, x + w * 0.34f, y + h * 0.24f, x + w * 0.78f, y + h * 0.16f);
                        g.FillEllipse(b, x + w * 0.14f, y + h * 0.62f, w * 0.26f, h * 0.20f);
                        g.FillEllipse(b, x + w * 0.58f, y + h * 0.54f, w * 0.26f, h * 0.20f);
                    }
                    break;
            }
        }

        public static void DrawFilledRound(Graphics g, RectangleF r, float rad, Brush b)
        {
            using (GraphicsPath p = Round(r, rad))
                g.FillPath(b, p);
        }
    }
}
