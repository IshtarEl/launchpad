using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Runtime.InteropServices;

namespace Launchpad
{
    public class AppEntry
    {
        public string Name;
        public string Key;
        public string LnkPath;
        public string Target;
        public string Args;
        public string IconLoc;
        public string Category;

        public Bitmap Bmp;
        bool iconTried;

        static readonly object iconLock = new object();

        public Bitmap GetIcon()
        {
            lock (iconLock)
            {
                if (iconTried) return Bmp;
                iconTried = true;
                try
                {
                    if (!string.IsNullOrEmpty(IconLoc))
                    {
                        string f; int idx;
                        AppLibrary.ParseIconLoc(IconLoc, out f, out idx);
                        if (f != null && File.Exists(f)) Bmp = AppLibrary.ExtractIconFile(f, idx, 64);
                    }
                    if (Bmp == null && !string.IsNullOrEmpty(Target) && File.Exists(Target))
                        Bmp = AppLibrary.ExtractIconFile(Target, 0, 64);
                    if (Bmp == null && !string.IsNullOrEmpty(LnkPath) && File.Exists(LnkPath))
                    {
                        try
                        {
                            using (System.Drawing.Icon ic = System.Drawing.Icon.ExtractAssociatedIcon(LnkPath))
                            {
                                if (ic != null) Bmp = ic.ToBitmap();
                            }
                        }
                        catch { }
                    }
                }
                catch { }
                return Bmp;
            }
        }

        public void Launch()
        {
            try
            {
                if (!string.IsNullOrEmpty(LnkPath) && File.Exists(LnkPath))
                {
                    Process.Start(new ProcessStartInfo(LnkPath) { UseShellExecute = true });
                }
                else if (!string.IsNullOrEmpty(Target))
                {
                    Process.Start(new ProcessStartInfo(Target, Args ?? "") { UseShellExecute = true });
                }
            }
            catch { }
        }
    }

    public static class AppLibrary
    {
        public static string CleanName(string name)
        {
            return (name ?? "").Trim();
        }

        public static List<AppEntry> Scan()
        {
            var list = new List<AppEntry>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = null;
            if (shellType != null)
            {
                try { shell = Activator.CreateInstance(shellType); } catch { shellType = null; }
            }

            string[] roots = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
            };

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                string[] files = null;
                try { files = Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories); } catch { continue; }
                foreach (string f in files)
                {
                    string name = CleanName(Path.GetFileNameWithoutExtension(f));
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4).Trim();
                    if (BadName(name)) continue;
                    string target = "", args = "", iconLoc = "";
                    if (shell != null)
                    {
                        try
                        {
                            object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { f });
                            Type sct = sc.GetType();
                            target = (string)sct.InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null);
                            args = (string)sct.InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null);
                            iconLoc = (string)sct.InvokeMember("IconLocation", BindingFlags.GetProperty, null, sc, null);
                        }
                        catch { }
                    }
                    target = (target ?? "").Trim();
                    args = (args ?? "").Trim();
                    iconLoc = (iconLoc ?? "").Trim();

                    string tl = target.ToLowerInvariant();
                    if (tl.EndsWith(".chm") || tl.EndsWith(".txt") || tl.EndsWith(".url") || tl.EndsWith(".htm") || tl.EndsWith(".html")) continue;
                    if (!string.IsNullOrEmpty(target) && !target.StartsWith("shell:") && !target.StartsWith("{") && !File.Exists(target) && !Directory.Exists(target))
                    {
                        // orphan shortcut
                        continue;
                    }

                    string key = string.IsNullOrEmpty(target) ? "lnk:" + f.ToLowerInvariant() : "t:" + tl + "|" + args.ToLowerInvariant();
                    if (!keys.Add(key)) continue;
                    if (!names.Add(name)) continue;

                    list.Add(new AppEntry
                    {
                        Name = name,
                        Key = key,
                        LnkPath = f,
                        Target = target,
                        Args = args,
                        IconLoc = iconLoc
                    });
                }
            }

            // Synthetic entries for stock Windows tools (present on every PC).
            AddSyn(list, keys, names, "File Explorer", ResolveExe("explorer.exe"), "", "explorer.exe");
            AddSyn(list, keys, names, "Notepad", ResolveExe("notepad.exe"), "", null);
            AddSyn(list, keys, names, "Command Prompt", ResolveExe("cmd.exe"), "", null);
            AddSyn(list, keys, names, "Control Panel", ResolveExe("control.exe"), "", null);
            AddSyn(list, keys, names, "Task Manager", ResolveExe("taskmgr.exe"), "", null);
            AddSyn(list, keys, names, "Calculator", ResolveExe("calc.exe"), "", null);
            AddSyn(list, keys, names, "Paint", ResolveExe("mspaint.exe"), "", null);
            string snipping = ResolveExe("SnippingTool.exe") ?? ResolveExe("snippingtool.exe");
            if (snipping != null) AddSyn(list, keys, names, "Snipping Tool", snipping, "", null);
            string wt = ResolveExe("wt.exe");
            if (wt != null) AddSyn(list, keys, names, "Terminal", wt, "", null);
            string settingsExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"ImmersiveControlPanel\SystemSettings.exe");
            if (File.Exists(settingsExe))
                AddSyn(list, keys, names, "Settings", "ms-settings:", "", settingsExe);

            foreach (AppEntry a in list)
                if (string.IsNullOrEmpty(a.Category)) a.Category = Categorize(a.Name, a.Target, a.Args);

            list.Sort(delegate(AppEntry x, AppEntry y) { return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase); });
            return list;
        }

        static void AddSyn(List<AppEntry> list, HashSet<string> keys, HashSet<string> names, string name, string target, string args, string iconFile)
        {
            if (string.IsNullOrEmpty(target)) return;
            if (!string.IsNullOrEmpty(iconFile) == false) iconFile = target;
            if (!names.Add(name)) return;
            string key = "t:" + target.ToLowerInvariant() + "|" + args.ToLowerInvariant();
            if (!keys.Add(key)) return;
            list.Add(new AppEntry
            {
                Name = name,
                Key = key,
                Target = target,
                Args = args,
                IconLoc = string.IsNullOrEmpty(iconFile) ? null : iconFile + ",0"
            });
        }

        static string ResolveExe(string exe)
        {
            try
            {
                string p = Path.Combine(Environment.SystemDirectory, exe);
                if (File.Exists(p)) return p;
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), exe);
                if (File.Exists(p)) return p;
                p = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps"), exe);
                if (File.Exists(p)) return p;
            }
            catch { }
            return null;
        }

        static bool BadName(string name)
        {
            string n = name.ToLowerInvariant();
            if (n.Length == 0) return true;
            string[] bad = {
                "uninstall", "readme", "release notes", "documentation", "license", "eula",
                "help", "website", "visit ", "admin", "manual", "changelog", "what's new"
            };
            foreach (string b in bad)
                if (n.Contains(b)) return true;
            return false;
        }

        public static void ResolveShortcut(string lnkPath, out string target, out string args, out string iconLoc)
        {
            target = ""; args = ""; iconLoc = "";
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type sct = sc.GetType();
                target = ((string)sct.InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) ?? "").Trim();
                args = ((string)sct.InvokeMember("Arguments", BindingFlags.GetProperty, null, sc, null) ?? "").Trim();
                iconLoc = ((string)sct.InvokeMember("IconLocation", BindingFlags.GetProperty, null, sc, null) ?? "").Trim();
            }
            catch { }
        }

        public static void ParseIconLoc(string loc, out string file, out int index)
        {
            file = null; index = 0;
            if (string.IsNullOrEmpty(loc)) return;
            string s = loc.Trim();
            if (s.StartsWith("\""))
            {
                int q = s.IndexOf('"', 1);
                if (q > 0)
                {
                    file = s.Substring(1, q - 1);
                    string rest = s.Substring(q + 1).TrimStart(',', ' ');
                    int.TryParse(rest, out index);
                }
            }
            else
            {
                int c = s.LastIndexOf(',');
                if (c > 2 && int.TryParse(s.Substring(c + 1).Trim(), out index))
                    file = s.Substring(0, c).Trim();
                else
                    file = s;
            }
            if (file != null) file = Environment.ExpandEnvironmentVariables(file);
        }

        public static Bitmap ExtractIconFile(string file, int index, int size)
        {
            IntPtr large = IntPtr.Zero;
            try
            {
                uint sz = (uint)((size << 16) | size);
                int hr = Native.SHDefExtractIcon(file, index, 0, out large, IntPtr.Zero, sz);
                if (hr == 0 && large != IntPtr.Zero)
                {
                    using (System.Drawing.Icon ic = System.Drawing.Icon.FromHandle(large))
                    {
                        return ic.ToBitmap();
                    }
                }
            }
            catch { }
            finally
            {
                if (large != IntPtr.Zero) Native.DestroyIcon(large);
            }
            return null;
        }

        public static string Categorize(string name, string target, string args)
        {
            string n = (name ?? "").ToLowerInvariant();
            string t = ((target ?? "") + " " + (args ?? "")).ToLowerInvariant();
            string both = n + " " + t;

            if (Match(both, "steam", "epic games", "battlenet", "battle.net", "riot client", "riot games", "gog galaxy", "xbox app", "minecraft", "roblox", "among us", "osu!", "ea app", "ea desktop", "ubisoft", "rockstar", "geforce now", "playnite", "itch.io", "fortnite", "valorant", "league of legends", "dota 2", "counter-strike", "grand theft auto", "lazer"))
                return "Games";

            if (Match(both, "chrome", "firefox", "msedge", "microsoft edge", "brave", "opera", "vivaldi", "tor browser", "chromium", "waterfox", "librewolf"))
                return "Browsers";

            if (Match(both, "visual studio", "devenv", "vscode", "vs code", "cursor", "github", "git bash", "git gui", "python", "idle (python", "node.js", "nodejs", "terminal", "powershell", "pwsh", "command prompt", "opencode", "claude", "chatgpt", "copilot", "deepseek", "ollama", "lm studio", "postman", "docker", "unity", "unreal", "arduino", "jetbrains", "pycharm", "intellij", "webstorm", "android studio", "sublime", "neovim", "vim ", "xampp", "wamp", "putty", "wireshark", "virtualbox", "vmware", "harness", "antigravity", "trae", "windsurf", "aider", "git"))
                return "Dev & AI";

            if (Match(both, "discord", "whatsapp", "telegram", "slack", "microsoft teams", "teams", "zoom", "skype", "messenger", "signal", "instagram", "tiktok", "twitter", "reddit", "snapchat", "viber"))
                return "Social";

            if (Match(both, "spotify", "vlc", "media player", "capcut", "premiere", "photoshop", "illustrator", "after effects", "obs studio", "obs ", "audacity", "kdenlive", "davinci", "gimp", "blender", "filmora", "itunes", "groove", "netflix", "freetube", "youtube", "losslesscut", "handbrake", "shotcut", "paint", "photos", "camera", "canva", "clipchamp", "movies & tv", "music", "video", "picsart", "vedit"))
                return "Media";

            if (Match(n, "code") || Match(n, "cmd") || Match(n, "terminal"))
                return "Dev & AI";

            return "Tools";
        }

        static bool Match(string hay, params string[] needles)
        {
            foreach (string k in needles)
                if (hay.Contains(k)) return true;
            return false;
        }

        static readonly string[] PriorityNames = {
            "file explorer", "microsoft edge", "google chrome", "firefox", "brave", "opera", "vivaldi",
            "notepad", "notepad++", "calculator", "command prompt", "terminal", "powershell", "settings",
            "microsoft store", "snipping tool", "paint", "photos", "clock", "calendar", "camera",
            "media player", "spotify", "discord", "vlc", "steam", "7-zip", "winrar",
            "word", "excel", "powerpoint", "outlook", "onedrive", "access", "control panel",
            "task manager", "visual studio code", "visual studio", "github", "opencode", "chatgpt",
            "copilot", "capcut", "whatsapp", "telegram", "google drive", "microsoft teams", "teams",
            "zoom", "blender", "audacity", "obs studio", "minecraft", "among us", "whatsapp", "thunderbird"
        };

        static bool NameMatches(string nl, string want)
        {
            if (want == "settings" || want == "photos" || want == "clock" || want == "calendar" || want == "camera")
                return nl == want;
            int idx = 0;
            while ((idx = nl.IndexOf(want, idx, StringComparison.Ordinal)) >= 0)
            {
                bool leftOk = idx == 0 || nl[idx - 1] == ' ' || nl[idx - 1] == '(' || nl[idx - 1] == '-';
                int end = idx + want.Length;
                bool rightOk = end >= nl.Length || nl[end] == ' ' || nl[end] == '(' || nl[end] == '-' || nl[end] == '+';
                if (leftOk && rightOk) return true;
                idx++;
            }
            return false;
        }

        public static List<string> ChooseDefaultPins(List<AppEntry> lib, int count)
        {
            var picked = new List<string>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string want in PriorityNames)
            {
                foreach (AppEntry a in lib)
                {
                    if (picked.Count >= count) break;
                    string nl = a.Name.ToLowerInvariant();
                    if (used.Contains(a.Key)) continue;
                    if (NameMatches(nl, want))
                    {
                        picked.Add(a.Key);
                        used.Add(a.Key);
                        break;
                    }
                }
                if (picked.Count >= count) break;
            }
            return picked;
        }
    }
}
