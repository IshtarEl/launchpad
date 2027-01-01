using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Launchpad
{
    internal sealed class CustomApp
    {
        public string Name = "";
        public string Target = "";
        public string Args = "";
        public string IconLoc = "";
    }

    internal sealed class Settings
    {
        public string BackgroundMode = "live";   // live | art | file | wallpaper | snapshot
        public string BackgroundPath = "";
        public bool Widgets = true;
        public bool LibraryMode = false;
        public bool Initialized = false;
        public string Pinned = "";
        public string WeatherText = "";
        public bool StartWithWindows = true;
        public bool AutoLyrics = false;          // auto-open the lyrics layer when a song plays (opt-in)
        public double LyricsOffset = 0.0;        // seconds, + = lyrics later
        public List<CustomApp> CustomApps = new List<CustomApp>();

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Launchpad"); }
        }

        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1).Trim();
                        switch (k)
                        {
                            case "BackgroundMode": s.BackgroundMode = v; break;
                            case "BackgroundPath": s.BackgroundPath = v; break;
                            case "Widgets": s.Widgets = v == "1"; break;
                            case "LibraryMode": s.LibraryMode = v == "1"; break;
                            case "Initialized": s.Initialized = v == "1"; break;
                            case "Pinned": s.Pinned = v; break;
                            case "WeatherText": s.WeatherText = v; break;
                            case "StartWithWindows": s.StartWithWindows = v == "1"; break;
                            case "AutoLyrics": s.AutoLyrics = v == "1"; break;
                            case "LyricsOffset":
                                double lo; if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out lo)) s.LyricsOffset = lo;
                                break;
                            case "CustomApps": ParseCustom(s.CustomApps, v); break;
                        }
                    }
                }
            }
            catch { }
            if (s.BackgroundMode == "default") s.BackgroundMode = "live";
            if (s.BackgroundMode != "live" && s.BackgroundMode != "art" && s.BackgroundMode != "file" && s.BackgroundMode != "wallpaper" && s.BackgroundMode != "snapshot")
                s.BackgroundMode = "live";
            return s;
        }

        static void ParseCustom(List<CustomApp> list, string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            foreach (string rec in raw.Split('\u001E'))
            {
                if (rec.Length == 0) continue;
                string[] f = rec.Split('\u001F');
                if (f.Length < 2) continue;
                var ca = new CustomApp();
                ca.Name = f[0];
                ca.Target = f[1];
                ca.Args = f.Length > 2 ? f[2] : "";
                ca.IconLoc = f.Length > 3 ? f[3] : "";
                if (ca.Target.Length > 0) list.Add(ca);
            }
        }

        static string EncodeCustom(List<CustomApp> list)
        {
            var sb = new StringBuilder();
            foreach (CustomApp c in list)
            {
                if (c == null || string.IsNullOrEmpty(c.Target)) continue;
                if (sb.Length > 0) sb.Append('\u001E');
                sb.Append((c.Name ?? "").Replace('\u001E', ' ').Replace('\u001F', ' '));
                sb.Append('\u001F');
                sb.Append((c.Target ?? "").Replace('\u001E', ' ').Replace('\u001F', ' '));
                sb.Append('\u001F');
                sb.Append((c.Args ?? "").Replace('\u001E', ' ').Replace('\u001F', ' '));
                sb.Append('\u001F');
                sb.Append((c.IconLoc ?? "").Replace('\u001E', ' ').Replace('\u001F', ' '));
            }
            return sb.ToString();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.AppendLine("BackgroundMode=" + BackgroundMode);
                sb.AppendLine("BackgroundPath=" + BackgroundPath);
                sb.AppendLine("Widgets=" + (Widgets ? "1" : "0"));
                sb.AppendLine("LibraryMode=" + (LibraryMode ? "1" : "0"));
                sb.AppendLine("Initialized=" + (Initialized ? "1" : "0"));
                sb.AppendLine("Pinned=" + Pinned);
                sb.AppendLine("WeatherText=" + WeatherText);
                sb.AppendLine("StartWithWindows=" + (StartWithWindows ? "1" : "0"));
                sb.AppendLine("AutoLyrics=" + (AutoLyrics ? "1" : "0"));
                sb.AppendLine("LyricsOffset=" + LyricsOffset.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                sb.AppendLine("CustomApps=" + EncodeCustom(CustomApps));
                File.WriteAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public const string PinSep = "\u001F";

        public List<string> PinnedKeys()
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(Pinned)) return list;
            foreach (string p in Pinned.Split(PinSep[0]))
                if (p.Length > 0) list.Add(p);
            return list;
        }

        public void SetPinned(List<string> keys)
        {
            Pinned = string.Join(PinSep, keys.ToArray());
        }
    }
}
