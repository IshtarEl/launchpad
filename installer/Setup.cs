using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LaunchpadSetup
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    internal interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    internal interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    internal static class Program
    {
        const string AppName = "Launchpad";
        const string AppVersion = "1.0.0";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Launchpad";

        static bool silent;
        static string installDir;

        [STAThread]
        static int Main(string[] args)
        {
            bool uninstall = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase)) silent = true;
                if (string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase)) uninstall = true;
            }
            string exeName = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
            if (string.Equals(exeName, "Uninstall.exe", StringComparison.OrdinalIgnoreCase)) uninstall = true;

            installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Launchpad");

            try
            {
                if (uninstall) return Uninstall();
                return Install();
            }
            catch (Exception ex)
            {
                if (!silent) MessageBox.Show("Setup failed:\r\n" + ex.Message, "Launchpad Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        // ------------------------------------------------------------------ install

        static int Install()
        {
            ProgressForm ui = null;
            if (!silent) { ui = new ProgressForm(); ui.Show(); ui.Pump(); }
            try
            {
                Step(ui, 15, "Closing running Launchpad...");
                KillRunning();

                Step(ui, 35, "Installing files...");
                Directory.CreateDirectory(installDir);
                Extract("payload.exe", Path.Combine(installDir, "Launchpad.exe"));
                Extract("readme.md", Path.Combine(installDir, "README.md"));
                string self = Assembly.GetExecutingAssembly().Location;
                string uninst = Path.Combine(installDir, "Uninstall.exe");
                if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(uninst), StringComparison.OrdinalIgnoreCase))
                {
                    KillSelfUninstaller(uninst);
                    File.Copy(self, uninst, true);
                }
                // icon next to the payload so the shortcut and Add/Remove have a picture
                try
                {
                    using (Stream si = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                    {
                        if (si != null)
                        {
                            using (Stream so = File.Create(Path.Combine(installDir, "app.ico"))) CopyStream(si, so);
                        }
                    }
                }
                catch { }

                Step(ui, 55, "Creating Start Menu shortcut...");
                CreateShortcut();

                Step(ui, 75, "Configuring startup and uninstall entry...");
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    k.SetValue(AppName, "\"" + Path.Combine(installDir, "Launchpad.exe") + "\" --boot");
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Launchpad"))
                    k.SetValue("InstallDir", installDir);
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    k.SetValue("DisplayName", "Launchpad");
                    k.SetValue("DisplayVersion", AppVersion);
                    k.SetValue("Publisher", "Launchpad");
                    k.SetValue("InstallLocation", installDir);
                    k.SetValue("DisplayIcon", Path.Combine(installDir, "Launchpad.exe"));
                    k.SetValue("UninstallString", "\"" + uninst + "\"");
                    k.SetValue("QuietUninstallString", "\"" + uninst + "\" /S");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    k.SetValue("EstimatedSize", EstimateSize() / 1024, RegistryValueKind.DWord);
                }

                Step(ui, 95, "Starting Launchpad...");
                try
                {
                    var psi = new ProcessStartInfo(Path.Combine(installDir, "Launchpad.exe"), "--boot");
                    psi.WorkingDirectory = installDir;
                    Process.Start(psi);
                }
                catch { }

                Step(ui, 100, "Done.");
                if (ui != null)
                {
                    ui.Close();
                    ui = null;
                    MessageBox.Show("Launchpad is installed.\r\n\r\nMiddle-click anywhere on the desktop to open it.\r\nUninstall from Settings > Apps or Start Menu > Launchpad > Uninstall.",
                        "Launchpad Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return 0;
            }
            finally
            {
                if (ui != null) ui.Close();
            }
        }

        // ------------------------------------------------------------------ uninstall

        static int Uninstall()
        {
            KillRunning();
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\" + AppName + ".lnk");
                if (File.Exists(lnk)) File.Delete(lnk);
                string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");
                if (File.Exists(desk)) File.Delete(desk);
                string lnk2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\Launchpad\Uninstall Launchpad.lnk");
                if (File.Exists(lnk2)) File.Delete(lnk2);
                string lnkDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\Launchpad");
                if (Directory.Exists(lnkDir) && Directory.GetFiles(lnkDir).Length == 0) Directory.Delete(lnkDir);
            }
            catch { }
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true)) { if (k != null) k.DeleteValue(AppName, false); } } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Launchpad", false); } catch { }
            try { string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName); if (Directory.Exists(appData)) Directory.Delete(appData, true); } catch { }

            // The running Uninstall.exe cannot delete itself: hand the folder to a hidden cmd that waits a beat.
            try
            {
                var psi = new ProcessStartInfo("cmd.exe",
                    "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + installDir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }

            if (!silent)
                MessageBox.Show("Launchpad has been removed.", "Launchpad Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        // ------------------------------------------------------------------ helpers

        static void Step(ProgressForm ui, int pct, string text)
        {
            if (ui == null) return;
            ui.Set(pct, text);
            ui.Pump();
        }

        static void Pump(this ProgressForm ui) { Application.DoEvents(); }

        static void KillRunning()
        {
            foreach (Process p in Process.GetProcessesByName("Launchpad"))
            {
                try { p.Kill(); p.WaitForExit(2500); } catch { }
            }
            Thread.Sleep(250);
        }

        static void KillSelfUninstaller(string uninst)
        {
            if (!File.Exists(uninst)) return;
            try
            {
                string old = Path.Combine(Path.GetTempPath(), "lp_uninst_old_" + Process.GetCurrentProcess().Id + ".exe");
                File.Move(uninst, old);
                try { File.Delete(old); } catch { }
            }
            catch { }
        }

        static void Extract(string resource, string dest)
        {
            using (Stream si = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (si == null) throw new InvalidOperationException("Installer payload missing: " + resource);
                using (Stream so = File.Create(dest)) CopyStream(si, so);
            }
        }

        static void CopyStream(Stream a, Stream b)
        {
            byte[] buf = new byte[65536];
            int n;
            while ((n = a.Read(buf, 0, buf.Length)) > 0) b.Write(buf, 0, n);
        }

        static long EstimateSize()
        {
            long total = 0;
            try
            {
                foreach (string f in Directory.GetFiles(installDir))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return total;
        }

        static void CreateShortcut()
        {
            string exe = Path.Combine(installDir, "Launchpad.exe");
            string ico = Path.Combine(installDir, "app.ico");

            // Start Menu entry: --show so clicking it always opens the pad, even if nothing is running yet.
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\" + AppName + ".lnk");
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(exe);
            link.SetArguments("--show");
            link.SetWorkingDirectory(installDir);
            link.SetDescription("Launchpad - middle-click desktop launcher");
            link.SetIconLocation(File.Exists(ico) ? ico : exe, 0);
            ((IPersistFile)link).Save(lnk, false);

            // Desktop shortcut: one click to open.
            try
            {
                string desk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");
                var dl = (IShellLinkW)new ShellLink();
                dl.SetPath(exe);
                dl.SetArguments("--show");
                dl.SetWorkingDirectory(installDir);
                dl.SetDescription("Launchpad - middle-click desktop launcher");
                dl.SetIconLocation(File.Exists(ico) ? ico : exe, 0);
                ((IPersistFile)dl).Save(desk, false);
            }
            catch { }

            // second Start Menu shortcut so uninstall is reachable from Start
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\Launchpad");
            Directory.CreateDirectory(dir);
            var ul = (IShellLinkW)new ShellLink();
            ul.SetPath(Path.Combine(installDir, "Uninstall.exe"));
            ul.SetArguments("/S");
            ul.SetWorkingDirectory(installDir);
            ul.SetDescription("Uninstall Launchpad");
            ul.SetIconLocation(File.Exists(ico) ? ico : exe, 0);
            ((IPersistFile)ul).Save(Path.Combine(dir, "Uninstall Launchpad.lnk"), false);
        }
    }

    internal sealed class ProgressForm : Form
    {
        readonly Label label;
        readonly ProgressBar bar;

        public ProgressForm()
        {
            Text = "Launchpad Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ControlBox = false;
            ClientSize = new Size(400, 104);
            BackColor = Color.FromArgb(24, 24, 28);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Point);

            label = new Label();
            label.AutoSize = false;
            label.Bounds = new Rectangle(18, 16, 364, 22);
            label.Text = "Preparing...";
            Controls.Add(label);

            bar = new ProgressBar();
            bar.Bounds = new Rectangle(18, 52, 364, 18);
            bar.Minimum = 0; bar.Maximum = 100; bar.Style = ProgressBarStyle.Continuous;
            Controls.Add(bar);
        }

        public void Set(int pct, string text)
        {
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            bar.Value = pct;
            label.Text = text;
        }
    }
}
