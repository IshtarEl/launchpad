using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Launchpad
{
    internal sealed class LrcLine
    {
        public double T;
        public string Text = "";
    }

    internal sealed class Lyrics
    {
        public List<LrcLine> Lines = new List<LrcLine>();   // time-synced lines (LRC)
        public string Plain = "";                            // unsynced fallback
        public bool Instrumental;
        public string Note = "";                             // shown when nothing was found
        public bool Synced { get { return Lines.Count > 0; } }
    }

    /// <summary>Lyrics from LRCLIB (lrclib.net): free, open, no account, no Spotify token, no API key.
    /// Returns time-synced LRC when available, plain text otherwise, and caches results on disk.</summary>
    internal static class LyricsApi
    {
        static readonly Dictionary<string, Lyrics> mem = new Dictionary<string, Lyrics>(StringComparer.OrdinalIgnoreCase);
        const string UserAgent = "Launchpad/1.0 (local desktop launcher)";

        public static Lyrics Fetch(string title, string artist, string album, double duration)
        {
            string key = (title ?? "") + "\u0001" + (artist ?? "");
            lock (mem)
            {
                Lyrics hit;
                if (mem.TryGetValue(key, out hit)) return hit;
            }
            Lyrics lyr = LoadCache(key);
            if (lyr == null)
            {
                lyr = new Lyrics();
                try { Query(lyr, title, artist, album, duration); }
                catch (Exception ex) { lyr.Note = "Lyrics unavailable (" + ex.GetType().Name + ")"; }
                if (lyr.Synced || lyr.Plain.Length > 0 || lyr.Instrumental) SaveCache(key, lyr);
            }
            lock (mem)
            {
                if (mem.Count > 40) mem.Clear();
                mem[key] = lyr;
            }
            return lyr;
        }

        // ------------------------------------------------------------------ remote

        static void Query(Lyrics lyr, string title, string artist, string album, double duration)
        {
            title = (title ?? "").Trim();
            artist = (artist ?? "").Trim();
            album = (album ?? "").Trim();
            if (title.Length == 0 && artist.Length == 0) { lyr.Note = "No track info"; return; }

            string bare = StripTitle(title);
            string lead = LeadArtist(artist);          // "A & B feat. C" -> "A"
            string body;

            // 1. exact signature match (LRCLIB /get): most reliable when the tags are clean
            string url = "https://lrclib.net/api/get?track_name=" + Esc(title) + "&artist_name=" + Esc(artist);
            if (album.Length > 0) url += "&album_name=" + Esc(album);
            if (duration > 1) url += "&duration=" + ((int)Math.Round(duration)).ToString();
            body = Get(url);
            if (body != null && body.TrimStart().StartsWith("{"))
                if (UseObject(lyr, body)) return;

            // 1b. same without album (album tags are often localized or missing)
            if (album.Length > 0)
            {
                url = "https://lrclib.net/api/get?track_name=" + Esc(title) + "&artist_name=" + Esc(artist);
                if (duration > 1) url += "&duration=" + ((int)Math.Round(duration)).ToString();
                body = Get(url);
                if (body != null && body.TrimStart().StartsWith("{"))
                    if (UseObject(lyr, body)) return;
            }

            // 2. search variants, scored against the track (title/artist text + duration)
            string[][] tries = new string[][]
            {
                new string[] { title, artist },
                new string[] { bare, artist },
                new string[] { bare, lead },
                new string[] { title, lead },
                new string[] { bare, "" }
            };
            for (int i = 0; i < tries.Length; i++)
            {
                string t = tries[i][0], a = tries[i][1];
                if (t.Length == 0) continue;
                string q = "track_name=" + Esc(t) + (a.Length > 0 ? "&artist_name=" + Esc(a) : "");
                if (i > 0 && t == tries[i - 1][0] && a == tries[i - 1][1]) continue;
                body = Get("https://lrclib.net/api/search?" + q);
                if (TrySearch(lyr, body, title, artist, duration, false)) return;
            }

            // 3. free-text query (catches odd tag formats such as "Artist - Title" in one field)
            body = Get("https://lrclib.net/api/search?q=" + Esc((title + " " + artist).Trim()));
            if (TrySearch(lyr, body, title, artist, duration, false)) return;

            // 4. title only, any artist: covers, "female version", edits. The lyrics of another version of
            //    the same song are used read-only when its length differs too much for the timestamps to hold.
            if (bare.Length > 0)
            {
                body = Get("https://lrclib.net/api/search?track_name=" + Esc(bare));
                if (TrySearch(lyr, body, bare, artist, duration, true)) return;
                if (!string.Equals(bare, title, StringComparison.OrdinalIgnoreCase))
                {
                    body = Get("https://lrclib.net/api/search?track_name=" + Esc(title));
                    if (TrySearch(lyr, body, bare, artist, duration, true)) return;
                }
            }

            if (lyr.Note.Length == 0) lyr.Note = "No lyrics found for this track";
        }

        static string LeadArtist(string a)
        {
            if (string.IsNullOrEmpty(a)) return "";
            string lead = Regex.Replace(a, @"\s+(feat\.?|ft\.?|featuring|with)\s+.*$", "", RegexOptions.IgnoreCase);
            int i = lead.IndexOfAny(new char[] { '&', ',', ';', '/' });
            if (i > 0) lead = lead.Substring(0, i);
            return lead.Trim();
        }

        static string StripTitle(string t)
        {
            string bare = (t ?? "").Trim();
            // trailing " - Female Version", " - Remastered 2011", " - Radio Edit", " - Live" ...
            bare = Regex.Replace(bare, @"\s+[-–—]\s+[^-]*$", "", RegexOptions.None);
            // bracketed version tags, but only the version kind — "(Na Na Na)" is part of the name
            bare = Regex.Replace(bare, @"\s*[\(\[]\s*(feat\.?|ft\.?|featuring|with|remaster(ed)?|version|edit|mix|live|acoustic|cover|slowed|reverb|sped\s*up|instrumental|demo|bonus|deluxe|explicit|remix|mono|stereo|from\b)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
            bare = Regex.Replace(bare, @"\s+(feat\.?|ft\.?|featuring)\s+.*$", "", RegexOptions.IgnoreCase);
            return bare.Trim();
        }

        static bool TrySearch(Lyrics lyr, string body, string wantTitle, string wantArtist, double duration, bool loose)
        {
            if (body == null) return false;
            List<string> objs = JsonObjects(body);
            if (objs.Count == 0) return false;
            string best = null; double bestScore = double.MaxValue; bool bestSynced = false;
            double bestD = 0; double bestAsim = 0;
            foreach (string o in objs)
            {
                string sync = JsonStr(o, "syncedLyrics");
                string plain = JsonStr(o, "plainLyrics");
                bool inst = JsonBool(o, "instrumental");
                bool synced = !string.IsNullOrEmpty(sync) && sync.IndexOf('[') >= 0;
                if (!synced && string.IsNullOrEmpty(plain) && !inst) continue;

                string ct = JsonStr(o, "trackName") ?? "";
                string ca = JsonStr(o, "artistName") ?? "";
                double tsim = Sim(wantTitle, ct);
                double asim = wantArtist.Length == 0 ? 1.0 : Sim(LeadArtist(wantArtist), LeadArtist(ca));
                if (loose)
                {
                    if (tsim < 0.62) continue;               // same song title, another artist/version
                }
                else
                {
                    if (tsim < 0.34 || asim < 0.25) continue; // reject fuzzy hits for a different song
                }

                double d = 0;
                string ds = JsonNum(o, "duration");
                double dd; if (ds != null && double.TryParse(ds, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dd)) d = duration > 1 ? Math.Abs(dd - duration) : 0;
                // duration is the tie-breaker: a wrong-length candidate is almost always a live/remix edit
                double score = d * 1.6 + (1.0 - tsim) * 30.0 + (1.0 - asim) * 18.0
                               + (synced ? 0 : 420) + (inst ? 260 : 0) + (sync != null && sync.Length > 0 && !synced ? 120 : 0);
                if (loose) score += (1.0 - asim) * 10.0;    // same artist still wins when both exist
                if (score < bestScore) { bestScore = score; best = o; bestSynced = synced; bestD = d; bestAsim = asim; }
                if (bestSynced && d < 1.5 && tsim > 0.8 && asim > 0.7) break; // nailed it
            }
            if (best == null) return false;
            // another artist's version with a clearly different length: its timestamps would drift, so
            // show the plain lyrics (readable) instead of a synced sweep that lands on the wrong words
            bool otherVersion = loose && bestAsim < 0.45 && duration > 1 && bestD > 6;
            return UseObject(lyr, best, otherVersion);
        }

        /// <summary>0..1 text similarity: normalised token overlap + substring containment. Good enough for
        /// title/artist matching across tag variants ("Song (Remastered)", "SONG", different punctuation).</summary>
        static double Sim(string a, string b)
        {
            string x = Norm(a), y = Norm(b);
            if (x.Length == 0 || y.Length == 0) return 0;
            if (x == y) return 1;
            if (x.IndexOf(y, StringComparison.Ordinal) >= 0 || y.IndexOf(x, StringComparison.Ordinal) >= 0)
                return 0.86 + 0.14 * (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length);
            string[] xs = x.Split(' '), ys = y.Split(' ');
            int hit = 0;
            var used = new bool[ys.Length];
            for (int i = 0; i < xs.Length; i++)
            {
                if (xs[i].Length == 0) continue;
                for (int j = 0; j < ys.Length; j++)
                {
                    if (used[j] || ys[j].Length == 0) continue;
                    if (xs[i] == ys[j]) { used[j] = true; hit++; break; }
                }
            }
            int total = xs.Length + ys.Length - hit;
            return total == 0 ? 0 : (2.0 * hit) / total;
        }

        static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            string prev = " ";
            foreach (char ch in s.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) { sb.Append(ch); prev = "x"; }
                else if (prev != " " && sb.Length > 0) { sb.Append(' '); prev = " "; }
            }
            return sb.ToString().Trim();
        }

        static bool UseObject(Lyrics lyr, string o) { return UseObject(lyr, o, false); }

        static bool UseObject(Lyrics lyr, string o, bool forcePlain)
        {
            bool inst = JsonBool(o, "instrumental");
            string sync = JsonStr(o, "syncedLyrics");
            string plain = JsonStr(o, "plainLyrics");
            if (!forcePlain && !string.IsNullOrEmpty(sync))
            {
                List<LrcLine> lines = ParseLrc(sync);
                if (lines.Count > 0)
                {
                    lyr.Lines = lines;
                    lyr.Instrumental = false;
                    lyr.Note = "";
                    return true;
                }
            }
            if (inst)
            {
                lyr.Instrumental = true;
                lyr.Note = "";
                return true;
            }
            if (!string.IsNullOrEmpty(plain))
            {
                lyr.Plain = plain.Trim();
                lyr.Note = "";
                return true;
            }
            if (forcePlain && !string.IsNullOrEmpty(sync))
            {
                // no plain text in the entry: flatten the LRC so the read-only fallback still works
                var sb2 = new StringBuilder();
                foreach (LrcLine l in ParseLrc(sync)) sb2.Append(l.Text).Append('\n');
                string flat = sb2.ToString().Trim();
                if (flat.Length > 0) { lyr.Plain = flat; lyr.Note = ""; return true; }
            }
            return false;
        }

        static string Esc(string v) { return Uri.EscapeDataString(v ?? ""); }

        static string Get(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = UserAgent;
                req.Accept = "application/json";
                req.Timeout = 7000;
                req.ReadWriteTimeout = 7000;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException we)
            {
                // 404 search -> body still readable on some servers; otherwise treat as miss
                try
                {
                    if (we.Response != null)
                    {
                        using (var sr = new StreamReader(we.Response.GetResponseStream(), Encoding.UTF8))
                        {
                            string b = sr.ReadToEnd();
                            return b.TrimStart().StartsWith("{") || b.TrimStart().StartsWith("[") ? b : null;
                        }
                    }
                }
                catch { }
                return null;
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------ LRC

        static readonly Regex Tag = new Regex("<[^>]*>");

        public static List<LrcLine> ParseLrc(string lrc)
        {
            var list = new List<LrcLine>();
            if (string.IsNullOrEmpty(lrc)) return list;
            foreach (string raw in lrc.Split('\n'))
            {
                string line = raw.Trim('\r', ' ', '\t');
                if (line.Length == 0) continue;
                var times = new List<double>();
                int i = 0; bool ok = true;
                while (i < line.Length && line[i] == '[')
                {
                    int j = line.IndexOf(']', i);
                    if (j < 0) { ok = false; break; }
                    double t;
                    if (!TryTime(line.Substring(i + 1, j - i - 1), out t)) { ok = false; break; }
                    times.Add(t);
                    i = j + 1;
                }
                if (!ok || times.Count == 0) continue;
                string text = line.Substring(i).Trim();
                if (Tag.IsMatch(text)) text = Tag.Replace(text, "");
                if (text.Length == 0) text = "\u266A";
                foreach (double t in times) list.Add(new LrcLine { T = t, Text = text });
            }
            list.Sort(delegate(LrcLine a, LrcLine b) { return a.T.CompareTo(b.T); });
            // collapse duplicates (identical time + text)
            var clean = new List<LrcLine>();
            foreach (LrcLine l in list)
                if (clean.Count == 0 || clean[clean.Count - 1].T != l.T || clean[clean.Count - 1].Text != l.Text)
                    clean.Add(l);
            return clean;
        }

        static bool TryTime(string tag, out double sec)
        {
            sec = 0;
            if (string.IsNullOrEmpty(tag)) return false;
            // mm:ss(.xx) | mm:ss:xx | hh:mm:ss(.xx)
            string[] parts = tag.Split(':');
            if (parts.Length < 2 || parts.Length > 3) return false;
            int m, h = 0;
            double s;
            if (parts.Length == 3)
            {
                if (!int.TryParse(parts[0], out h) || !int.TryParse(parts[1], out m)) return false;
            }
            else
            {
                if (!int.TryParse(parts[0], out m)) return false;
            }
            if (!double.TryParse(parts[parts.Length - 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out s)) return false;
            if (m < 0 || s < 0 || s >= 60) return false;
            sec = h * 3600 + m * 60 + s;
            return true;
        }

        // ------------------------------------------------------------------ tiny JSON helpers

        static string JsonStr(string json, string key)
        {
            if (json == null) return null;
            string pat = "\"" + key + "\"";
            int k = json.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return null;
            int i = k + pat.Length;
            while (i < json.Length && (json[i] == ' ' || json[i] == ':' || json[i] == '\r' || json[i] == '\n' || json[i] == '\t')) i++;
            if (i >= json.Length) return null;
            if (json[i] == 'n') return null;               // null
            if (json[i] != '"') return null;
            i++;
            var sb = new StringBuilder();
            while (i < json.Length)
            {
                char c = json[i++];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= json.Length) break;
                char e = json[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 <= json.Length)
                        {
                            int code;
                            if (int.TryParse(json.Substring(i, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out code))
                                sb.Append((char)code);
                            i += 4;
                        }
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }

        static string JsonNum(string json, string key)
        {
            if (json == null) return null;
            string pat = "\"" + key + "\"";
            int k = json.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return null;
            int i = k + pat.Length;
            while (i < json.Length && (json[i] == ' ' || json[i] == ':')) i++;
            int start = i;
            while (i < json.Length && (char.IsDigit(json[i]) || json[i] == '.' || json[i] == '-' || json[i] == '+' || json[i] == 'e' || json[i] == 'E')) i++;
            return i > start ? json.Substring(start, i - start) : null;
        }

        static bool JsonBool(string json, string key)
        {
            if (json == null) return false;
            string pat = "\"" + key + "\"";
            int k = json.IndexOf(pat, StringComparison.Ordinal);
            if (k < 0) return false;
            int i = k + pat.Length;
            while (i < json.Length && (json[i] == ' ' || json[i] == ':')) i++;
            return i + 4 <= json.Length && string.CompareOrdinal(json, i, "true", 0, 4) == 0;
        }

        /// <summary>Splits a JSON array body into the top-level {...} object substrings.</summary>
        static List<string> JsonObjects(string body)
        {
            var res = new List<string>();
            if (body == null) return res;
            int depth = 0, start = -1; bool inStr = false; bool esc = false;
            for (int i = 0; i < body.Length; i++)
            {
                char c = body[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '{')
                {
                    if (depth == 0) start = i;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        res.Add(body.Substring(start, i - start + 1));
                        start = -1;
                    }
                }
            }
            return res;
        }

        // ------------------------------------------------------------------ cache

        static string CacheFile(string key)
        {
            uint h = 2166136261u;
            foreach (char c in key) { h ^= (byte)c; h *= 16777619u; h ^= (byte)(c >> 8); h *= 16777619u; }
            string dir = Path.Combine(Settings.Dir, "lyrics");
            return Path.Combine(dir, h.ToString("x8") + ".txt");
        }

        static Lyrics LoadCache(string key)
        {
            try
            {
                string f = CacheFile(key);
                if (!File.Exists(f)) return null;
                string all = File.ReadAllText(f, Encoding.UTF8);
                int nl = all.IndexOf('\n');
                if (nl < 0) return null;
                string head = all.Substring(0, nl).Trim();
                string body = all.Substring(nl + 1);
                var lyr = new Lyrics();
                if (head == "SYNC") lyr.Lines = ParseLrc(body);
                else if (head == "PLAIN") lyr.Plain = body.Trim();
                else if (head == "INST") lyr.Instrumental = true;
                else return null;
                return lyr;
            }
            catch { return null; }
        }

        static void SaveCache(string key, Lyrics lyr)
        {
            try
            {
                string f = CacheFile(key);
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                string head = lyr.Synced ? "SYNC" : (lyr.Plain.Length > 0 ? "PLAIN" : "INST");
                string body = lyr.Synced ? RawLrc(lyr) : lyr.Plain;
                File.WriteAllText(f, head + "\n" + body, Encoding.UTF8);
            }
            catch { }
        }

        static string RawLrc(Lyrics lyr)
        {
            var sb = new StringBuilder();
            foreach (LrcLine l in lyr.Lines)
            {
                int m = (int)(l.T / 60);
                double sec = l.T - m * 60;
                string ts = string.Format(System.Globalization.CultureInfo.InvariantCulture, "[{0:00}:{1:00.00}]", m, sec);
                sb.Append(ts).Append(l.Text).Append('\n');
            }
            return sb.ToString();
        }
    }
}
