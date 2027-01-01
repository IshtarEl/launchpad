using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Returns time-synced LRC when available, plain text otherwise, and caches results on disk.
    /// Matching is script-agnostic: titles and artists are compared after Unicode compatibility
    /// folding, diacritics are ignored, and scripts written without spaces (CJK, Thai, Lao, Khmer,
    /// Myanmar) fall back to character-bigram similarity.</summary>
    internal static class LyricsApi
    {
        static readonly Dictionary<string, Lyrics> mem = new Dictionary<string, Lyrics>(StringComparer.OrdinalIgnoreCase);
        const string UserAgent = "Launchpad/1.1 (local desktop launcher)";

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
            string durQ = duration > 1 ? "&duration=" + ((int)Math.Round(duration)).ToString(CultureInfo.InvariantCulture) : "";
            Lyrics fallback = null;                    // a plain-only entry, kept in case no synced one turns up

            // 1. exact signature match (LRCLIB /get): the most reliable when the tags are clean.
            //    Try the full title and then the cleaned one (version suffixes, feat. credits removed),
            //    each with the album and without it (album tags are often localized, translated or missing).
            //    /get returns ONE record and several records share a signature, so a plain-only answer is
            //    only held as a fallback: the search below can still find a synced record for the track.
            string[] exactTitles = bare.Length > 0 && !string.Equals(bare, title, StringComparison.OrdinalIgnoreCase)
                ? new string[] { title, bare } : new string[] { title };
            for (int ti = 0; ti < exactTitles.Length; ti++)
            {
                string url = "https://lrclib.net/api/get?track_name=" + Esc(exactTitles[ti]) + "&artist_name=" + Esc(artist) + durQ;
                if (album.Length > 0)
                {
                    body = Get(url + "&album_name=" + Esc(album));
                    if (body != null && body.TrimStart().StartsWith("{"))
                        if (Exact(lyr, body, ref fallback)) return;
                }
                body = Get(url);
                if (body != null && body.TrimStart().StartsWith("{"))
                    if (Exact(lyr, body, ref fallback)) return;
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
            string prevT = null, prevA = null;
            for (int i = 0; i < tries.Length; i++)
            {
                string t = tries[i][0], a = tries[i][1];
                if (t.Length == 0) continue;
                if (t == prevT && a == prevA) continue;
                prevT = t; prevA = a;
                string q = "track_name=" + Esc(t) + (a.Length > 0 ? "&artist_name=" + Esc(a) : "");
                body = Get("https://lrclib.net/api/search?" + q);
                if (TrySearch(lyr, body, title, artist, duration, false, ref fallback)) return;
            }

            // 3. free-text query (catches odd tag formats such as "Artist - Title" in one field)
            body = Get("https://lrclib.net/api/search?q=" + Esc((title + " " + artist).Trim()));
            if (TrySearch(lyr, body, title, artist, duration, false, ref fallback)) return;
            if (bare.Length > 0 && !string.Equals(bare, title, StringComparison.OrdinalIgnoreCase))
            {
                body = Get("https://lrclib.net/api/search?q=" + Esc((bare + " " + artist).Trim()));
                if (TrySearch(lyr, body, title, artist, duration, false, ref fallback)) return;
            }

            // 4. title only, any artist: covers, "female version", edits. The lyrics of another version of
            //    the same song are used read-only when its length differs too much for the timestamps to hold.
            if (bare.Length > 0)
            {
                body = Get("https://lrclib.net/api/search?track_name=" + Esc(bare));
                if (TrySearch(lyr, body, bare, artist, duration, true, ref fallback)) return;
                if (!string.Equals(bare, title, StringComparison.OrdinalIgnoreCase))
                {
                    body = Get("https://lrclib.net/api/search?track_name=" + Esc(title));
                    if (TrySearch(lyr, body, bare, artist, duration, true, ref fallback)) return;
                }
            }

            if (fallback != null) { Copy(lyr, fallback); return; }
            if (lyr.Note.Length == 0) lyr.Note = "No lyrics found for this track";
        }

        /// <summary>Accepts a result only when it is time-synced or instrumental. A plain-only result is
        /// parked as the fallback and the caller keeps searching for a synced record.</summary>
        static bool Commit(Lyrics lyr, Lyrics w, ref Lyrics fallback)
        {
            if (w.Synced || w.Instrumental) { Copy(lyr, w); return true; }
            if (w.Plain.Length > 0 && fallback == null) fallback = w;
            return false;
        }

        static void Copy(Lyrics dst, Lyrics src)
        {
            dst.Lines = src.Lines;
            dst.Plain = src.Plain;
            dst.Instrumental = src.Instrumental;
            dst.Note = src.Note;
        }

        static bool Exact(Lyrics lyr, string body, ref Lyrics fallback)
        {
            var w = new Lyrics();
            if (!UseObject(w, body)) return false;
            // /get answers with one record, and some tracks have a bilingual upload among several.
            // A synced answer that stacks a translation on every timestamp is parked: the search
            // below ranks candidates and will pick a single-language record when one exists.
            if (w.Synced && DuplicateLineRatio(w.Lines) > 0.25)
            {
                if (fallback == null) fallback = w;
                return false;
            }
            return Commit(lyr, w, ref fallback);
        }

        static string LeadArtist(string a)
        {
            if (string.IsNullOrEmpty(a)) return "";
            string lead = Regex.Replace(a, @"\s+(feat\.?|ft\.?|featuring|with|w/)\s+.*$", "", RegexOptions.IgnoreCase);
            int i = lead.IndexOfAny(new char[] { '&', ',', ';', '/', '\uFF06', '\u00D7', '\u3001', '\uFF0C', '\uFF1B', '\uFF0F' });
            if (i > 0) lead = lead.Substring(0, i);
            return lead.Trim();
        }

        // bracketed tags are version markers in any script: "(Live)", "（カバー）", "[日本語版]", "（伴奏）"
        static readonly char[] OpenBr = new char[] { '(', '[', '\uFF08', '\u3010', '\uFF3B', '\uFF5B', '\u300A', '\u3014', '\u3008' };
        static readonly char[] CloseBr = new char[] { ')', ']', '\uFF09', '\u3011', '\uFF3D', '\uFF5D', '\u300B', '\u3015', '\u3009' };

        // words that mark a bracket as a version note rather than part of the title; compared after Norm(),
        // so accents, full-width forms and punctuation are already folded away
        static readonly string[] VersionWords = new string[]
        {
            "feat", "ft", "featuring", "with", "remaster", "remastered", "version", "edit", "mix", "live",
            "acoustic", "cover", "slowed", "reverb", "sped up", "instrumental", "demo", "bonus", "deluxe",
            "explicit", "remix", "mono", "stereo", "from", "official", "audio", "lyric", "lyrics", "video",
            "visualizer", "ver", "single", "album", "radio", "extended", "nightcore", "8d", "karaoke",
            "reprise", "acapella", "a capella", "off vocal", "inst", "mv", "m v", "audio only",
            // Japanese, Chinese, Korean
            "\u30E9\u30A4\u30D6", "\u30AB\u30D0\u30FC", "\u30AB\u30E9\u30AA\u30B1", "\u30EA\u30DF\u30C3\u30AF\u30B9",
            "\u30EA\u30DE\u30B9\u30BF\u30FC", "\u65E5\u672C\u8A9E", "\u82F1\u8A9E", "\u6B4C\u8A5E", "\u4F34\u594F",
            "\u7EAF\u97F3\u4E50", "\u73B0\u573A", "\u7FFB\u5531", "\u5B8C\u6574\u7248", "\u7F16\u8F91", "\u7248",
            "\uB77C\uC774\uBE0C", "\uCEE4\uBC84", "\uB9AC\uBBF9\uC2A4", "\uB9AC\uB9C8\uC2A4\uD130", "\uAC00\uC0AC", "\uBC84\uC804",
            // Russian, Spanish, Portuguese, French, Italian, German, Turkish
            "\u0440\u0435\u043C\u0438\u043A\u0441", "\u0440\u0435\u043C\u0430\u0441\u0442\u0435\u0440", "\u043A\u0430\u0432\u0435\u0440",
            "\u0432\u0435\u0440\u0441\u0438\u044F", "\u0436\u0438\u0432\u043E\u0439", "\u043A\u043B\u0438\u043F",
            "en vivo", "ao vivo", "en directo", "version", "versao", "acustico", "inedit", "remasterise",
            "dal vivo", "live", "acoustic", "ubersetzung", "canli", "akustik", "turkce"
        };

        static string StripTitle(string t)
        {
            string bare = (t ?? "").Trim();
            // trailing " - Female Version", " - Remastered 2011", " - Radio Edit", " - Live", " - ライブ" ...
            bare = Regex.Replace(bare, @"\s+[-\u2013\u2014\u2212\u2010\u2011]\s+[^-\u2013\u2014\u2212\u2010\u2011]*$", "", RegexOptions.None);
            // bracketed version tags, in any script, in ASCII or full-width brackets
            bare = StripBrackets(bare);
            bare = Regex.Replace(bare, @"\s+(feat\.?|ft\.?|featuring|with|w/)\s+.*$", "", RegexOptions.IgnoreCase);
            return bare.Trim();
        }

        static string StripBrackets(string s)
        {
            var sb = new StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int open = s.IndexOfAny(OpenBr, i);
                if (open < 0) { sb.Append(s, i, s.Length - i); break; }
                int close = s.IndexOfAny(CloseBr, open + 1);
                if (close < 0) { sb.Append(s, i, s.Length - i); break; }
                sb.Append(s, i, open - i);
                string inner = s.Substring(open + 1, close - open - 1);
                bool version = IsVersionTag(inner);
                if (!version) sb.Append(s, open, close - open + 1);
                else while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
                i = close + 1;
                if (i < s.Length && s[i] == ' ') i++;   // swallow the space the tag was attached with
            }
            return sb.ToString();
        }

        static bool IsVersionTag(string inner)
        {
            string v = " " + Norm(inner) + " ";
            if (v == "  ") return false;
            foreach (string w in VersionWords)
            {
                string nw = Norm(w);
                if (nw.Length == 0) continue;
                if (v.IndexOf(" " + nw + " ", StringComparison.Ordinal) >= 0) return true;
                // long Latin stems also match their inflections: "remaster" -> "remastered"
                if (nw.Length >= 5 && v.IndexOf(" " + nw, StringComparison.Ordinal) >= 0 && IsAsciiLetter(nw[0])) return true;
            }
            return false;
        }

        static bool IsAsciiLetter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }

        static bool TrySearch(Lyrics lyr, string body, string wantTitle, string wantArtist, double duration, bool loose, ref Lyrics fallback)
        {
            if (body == null) return false;
            List<string> objs = JsonObjects(body);
            if (objs.Count == 0) return false;
            string best = null; double bestScore = double.MaxValue; bool bestSynced = false;
            double bestD = 0; double bestAsim = 0; double bestTsim = 0;
            string wantBare = StripTitle(wantTitle);
            foreach (string o in objs)
            {
                string sync = JsonStr(o, "syncedLyrics");
                string plain = JsonStr(o, "plainLyrics");
                bool inst = JsonBool(o, "instrumental");
                bool synced = !string.IsNullOrEmpty(sync) && sync.IndexOf('[') >= 0;
                if (!synced && string.IsNullOrEmpty(plain) && !inst) continue;

                string ct = JsonStr(o, "trackName") ?? "";
                string ca = JsonStr(o, "artistName") ?? "";
                // compare the cleaned titles too: "Song (Album Version)" from LRCLIB is the same song as "Song"
                double tsim = Sim(wantTitle, ct);
                double tsim2 = Sim(wantBare, StripTitle(ct));
                if (tsim2 > tsim) tsim = tsim2;
                double asim = wantArtist.Length == 0 ? 1.0 : Sim(LeadArtist(wantArtist), LeadArtist(ca));

                double d = 0, candDur = 0;
                string ds = JsonNum(o, "duration");
                double dd;
                if (ds != null && double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out dd) && dd > 0)
                {
                    candDur = dd;
                    if (duration > 1) d = Math.Abs(dd - duration);
                }

                // same artist, title in another script: LRCLIB often holds "Tamally maak" for
                // "تملي معاك", "Lemon" for "レモン", "Katyusha" for "Катюша". The titles cannot be
                // compared at all (no shared letters), so the artist and the track length carry it.
                if (tsim < 0.34 && asim >= 0.8 && duration > 1 && d <= 5.0 && DisjointScripts(wantTitle, ct))
                    tsim = 0.8;

                if (loose)
                {
                    if (tsim < 0.62) continue;               // same song title, another artist/version
                }
                else
                {
                    if (tsim < 0.34 || asim < 0.25) continue; // reject fuzzy hits for a different song
                }
                // duration is the tie-breaker: a wrong-length candidate is almost always a live/remix edit
                double score = d * 1.6 + (1.0 - tsim) * 30.0 + (1.0 - asim) * 18.0
                               + (synced ? 0 : 420) + (inst ? 260 : 0) + (sync != null && sync.Length > 0 && !synced ? 120 : 0);
                if (loose) score += (1.0 - asim) * 10.0;    // same artist still wins when both exist
                if (synced && duration > 1 && candDur > duration + 12) score += 150; // its last lines fall past the end of this track
                // bilingual uploads stack a translation on every timestamp: shown line-by-line they
                // double every lyric, so a single-language entry of the same track outranks them
                if (synced) score += DuplicateStampRatio(sync) * 180.0;
                if (score < bestScore) { bestScore = score; best = o; bestSynced = synced; bestD = d; bestAsim = asim; bestTsim = tsim; }
                // nailed it: stop early only when the best so far is not a compromised match
                if (bestSynced && d < 1.5 && tsim > 0.8 && asim > 0.7 && bestScore < 5.0) break;
            }
            if (best == null) return false;
            // a different version with a clearly different length: its timestamps would drift, so show the
            // plain lyrics (readable) instead of a synced sweep that lands on the wrong words. A different
            // artist or a differently-named edit is the same situation; an identical title by the same artist
            // with a small length difference keeps its timestamps.
            bool otherVersion = loose && duration > 1 && bestD > 6 && (bestAsim < 0.45 || bestTsim < 0.9);
            var w = new Lyrics();
            if (!UseObject(w, best, otherVersion)) return false;
            return Commit(lyr, w, ref fallback);
        }

        /// <summary>True when two strings use letters but no letter class in common — one Latin, the
        /// other Arabic/Cyrillic/Han/Hangul/.... That is what a transliterated title pair looks like.
        /// Strings with no letters at all (a title of digits or punctuation) give false: those carry no
        /// evidence either way.</summary>
        static bool DisjointScripts(string a, string b)
        {
            int ma = ScriptMask(a), mb = ScriptMask(b);
            return ma != 0 && mb != 0 && (ma & mb) == 0;
        }

        static int ScriptMask(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int m = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < 0x80) { if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) m |= 1; continue; }
                if ((c >= 0x3040 && c <= 0x30FF)) m |= 2;                              // kana (counts as Japanese)
                else if (c >= 0x4E00 && c <= 0x9FFF) m |= 2;                            // Han
                else if (c >= 0xAC00 && c <= 0xD7AF) m |= 4;                            // Hangul
                else if (c >= 0x0590 && c <= 0x05FF) m |= 8;                            // Hebrew
                else if (c >= 0x0600 && c <= 0x06FF) m |= 16;                           // Arabic
                else if (c >= 0x0400 && c <= 0x04FF) m |= 32;                           // Cyrillic
                else if (c >= 0x0900 && c <= 0x0DFF) m |= 64;                           // Indic (shared block)
                else if (c >= 0x0E00 && c <= 0x0E7F) m |= 128;                          // Thai
                else if (c >= 0x0370 && c <= 0x03FF) m |= 256;                          // Greek
                else if (char.IsLetter(c)) m |= 512;                                    // any other script
            }
            return m;
        }

        /// <summary>Share of lyric lines that repeat the previous line's timestamp (0 for a normal LRC,
        /// about 0.5 for a bilingual file that pairs every line with its translation).</summary>
        static double DuplicateStampRatio(string lrc)
        {
            return DuplicateLineRatio(ParseLrc(lrc));
        }

        static double DuplicateLineRatio(List<LrcLine> lines)
        {
            if (lines == null || lines.Count < 4) return 0;
            int dup = 0;
            for (int i = 1; i < lines.Count; i++)
                if (Math.Abs(lines[i].T - lines[i - 1].T) < 0.001) dup++;
            return (double)dup / (lines.Count - 1);
        }

        /// <summary>0..1 text similarity, script-agnostic: substring containment, token overlap for scripts
        /// that separate words with spaces, and character bigrams for scripts that do not (CJK, Thai, Lao,
        /// Khmer, Myanmar). Titles are compared after Norm() on both sides.</summary>
        static double Sim(string a, string b)
        {
            string x = Norm(a), y = Norm(b);
            if (x.Length == 0 || y.Length == 0) return 0;
            if (x == y) return 1;
            if (x.IndexOf(y, StringComparison.Ordinal) >= 0 || y.IndexOf(x, StringComparison.Ordinal) >= 0)
                return 0.86 + 0.14 * (double)Math.Min(x.Length, y.Length) / Math.Max(x.Length, y.Length);
            double token = TokenSim(x, y);
            string cx = x.Replace(" ", ""), cy = y.Replace(" ", "");
            double bigram = BigramSim(cx, cy);
            double s = Math.Max(token, 0.82 * bigram);
            return s > 1.0 ? 1.0 : s;
        }

        static double TokenSim(string x, string y)
        {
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
            int total = xs.Length + ys.Length;
            return total == 0 ? 0 : (2.0 * hit) / total;
        }

        static double BigramSim(string x, string y)
        {
            if (x.Length < 2 || y.Length < 2) return x == y ? 1.0 : 0.0;
            var pool = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < y.Length - 1; i++)
            {
                string g = y.Substring(i, 2);
                int c; pool.TryGetValue(g, out c); pool[g] = c + 1;
            }
            int hit = 0;
            for (int i = 0; i < x.Length - 1; i++)
            {
                string g = x.Substring(i, 2);
                int c;
                if (pool.TryGetValue(g, out c) && c > 0) { pool[g] = c - 1; hit++; }
            }
            return (2.0 * hit) / ((x.Length - 1) + (y.Length - 1));
        }

        /// <summary>Comparison key for any script: Unicode compatibility-folded (full-width forms, composed
        /// kana, Hangul), accented letters reduced to their base letter, lower-cased, punctuation and
        /// combining marks dropped to single spaces.</summary>
        static string Norm(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { s = s.Normalize(NormalizationForm.FormKD); } catch { }
            var sb = new StringBuilder(s.Length);
            bool space = true;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch < 0x80)
                {
                    if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) { sb.Append(ch); space = false; continue; }
                    if (ch >= 'A' && ch <= 'Z') { sb.Append((char)(ch + 32)); space = false; continue; }
                }
                else
                {
                    UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                    if (cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.SpacingCombiningMark ||
                        cat == UnicodeCategory.EnclosingMark || cat == UnicodeCategory.Format) continue;   // accents, variation selectors, zero-width
                    if (cat == UnicodeCategory.UppercaseLetter || cat == UnicodeCategory.LowercaseLetter ||
                        cat == UnicodeCategory.TitlecaseLetter || cat == UnicodeCategory.OtherLetter ||
                        cat == UnicodeCategory.DecimalDigitNumber || cat == UnicodeCategory.LetterNumber)
                    {
                        sb.Append(char.ToLowerInvariant(ch));
                        space = false;
                        continue;
                    }
                }
                if (!space && sb.Length > 0) { sb.Append(' '); space = true; }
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
            if (lrc[0] == '\uFEFF') lrc = lrc.Substring(1);
            bool colonHundredths = ColonHundredths(lrc);
            // [offset:+500] in the ID tag header shifts every line: positive = lyrics appear sooner
            int offsetMs = 0;
            Match om = Regex.Match(lrc, @"\[\s*offset\s*:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
            if (om.Success) int.TryParse(om.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out offsetMs);
            for (int li = 0; li < lrc.Length; )   // manual split: avoids allocating a huge array for long files
            {
                int nl = lrc.IndexOf('\n', li);
                string raw = nl < 0 ? lrc.Substring(li) : lrc.Substring(li, nl - li);
                li = nl < 0 ? lrc.Length : nl + 1;
                string line = raw.Trim('\r', ' ', '\t', '\uFEFF');
                if (line.Length == 0) continue;
                var times = new List<double>();
                int i = 0; bool ok = true;
                while (i < line.Length && line[i] == '[')
                {
                    int j = line.IndexOf(']', i);
                    if (j < 0) { ok = false; break; }
                    string tag = line.Substring(i + 1, j - i - 1).Trim();
                    double t;
                    if (TryTime(tag, colonHundredths, out t)) { times.Add(t); i = j + 1; continue; }
                    int c = tag.IndexOf(':');
                    if (c > 0 && string.Equals(tag.Substring(0, c).Trim(), "offset", StringComparison.OrdinalIgnoreCase))
                    { i = j + 1; continue; }          // already applied above; keep reading this line's timestamps
                    ok = false; break;                 // [ti:], [ar:], [al:], [by:], [re:], [ve:], [length:], ...
                }
                if (!ok || times.Count == 0) continue;
                string text = line.Substring(i).Trim();
                if (Tag.IsMatch(text)) text = Tag.Replace(text, "");
                text = text.Trim();
                if (text.Length == 0) text = "\u266A";
                double adj = offsetMs / 1000.0;
                foreach (double t in times) list.Add(new LrcLine { T = Math.Max(0.0, t - adj), Text = text });
            }
            list.Sort(delegate(LrcLine a, LrcLine b) { return a.T.CompareTo(b.T); });
            // collapse duplicates (identical time + text)
            var clean = new List<LrcLine>();
            foreach (LrcLine l in list)
                if (clean.Count == 0 || clean[clean.Count - 1].T != l.T || clean[clean.Count - 1].Text != l.Text)
                    clean.Add(l);
            return clean;
        }

        /// <summary>Old LRC dialects write [mm:ss:xx] with hundredths of a second; the usual reading of a
        /// three-field tag is [hh:mm:ss]. Decide per file: a last field above 59 cannot be seconds, which
        /// marks the whole file as hundredths style; otherwise the standard hh:mm:ss reading stands.</summary>
        static bool ColonHundredths(string lrc)
        {
            foreach (Match m in Regex.Matches(lrc, @"\[(\d{1,3}):(\d{1,2}):(\d{1,3})\]"))
            {
                int c;
                if (int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out c) && c > 59) return true;
            }
            return false;
        }

        static bool TryTime(string tag, bool colonHundredths, out double sec)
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
                int a, b;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out a) ||
                    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out b)) return false;
                if (colonHundredths)
                {
                    // [mm:ss:xx] - the third field is a fraction of a second
                    double frac;
                    string f = "0." + parts[2];
                    if (!double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out frac) || a < 0 || b < 0 || b >= 60) return false;
                    sec = a * 60 + b + frac;
                    return true;
                }
                h = a; m = b;
            }
            else
            {
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return false;
            }
            if (!double.TryParse(parts[parts.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out s)) return false;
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
                // version 2: cached LRC has [offset:] already applied and colon-hundredths resolved
                if (head == "SYNC2") lyr.Lines = ParseLrc(body);
                else if (head == "PLAIN2") lyr.Plain = body.Trim();
                else if (head == "INST2") lyr.Instrumental = true;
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
                string head = lyr.Synced ? "SYNC2" : (lyr.Plain.Length > 0 ? "PLAIN2" : "INST2");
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
