using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Launchpad
{
    /// <summary>Mutes the live wallpaper's own sound while the Now Playing layer is open and restores
    /// it when the layer closes. Lively plays video wallpapers through mpv, and every one of its
    /// processes shows up as a normal Windows Core Audio (WASAPI) session - no admin, no Lively API.</summary>
    internal static class WallpaperAudio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
        private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(EDataFlow flow, int stateMask, out IntPtr collection);
            [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        private interface IMMDevice
        {
            // vtable order is Activate, OpenPropertyStore, GetId, GetState (mmdeviceapi.h)
            [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IntPtr properties);
            [PreserveSig] int GetId(out IntPtr id);
            [PreserveSig] int GetState(out uint state);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        private interface IAudioSessionManager2
        {
            // flattened IAudioSessionManager2 (vtable: IAudioSessionManager's two slots, then its own)
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr sessionControl);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr audioVolume);
            [PreserveSig] int GetSessionEnumerator([MarshalAs(UnmanagedType.Interface)] out IAudioSessionEnumerator sessionEnum);
            [PreserveSig] int RegisterSessionNotification(IntPtr notification);
            [PreserveSig] int UnregisterSessionNotification(IntPtr notification);
            [PreserveSig] int RegisterDuckNotification(IntPtr sessionId, IntPtr notification);
            [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int sessionCount);
            [PreserveSig] int GetSession(int sessionIndex, [MarshalAs(UnmanagedType.Interface)] out IAudioSessionControl sessionControl);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        private interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr value, ref Guid eventContext);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr value, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingParam);
            [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notify);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl's nine slots first (same vtable), then the IAudioSessionControl2 ones
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName(IntPtr value, ref Guid eventContext);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr value, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingParam);
            [PreserveSig] int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notify);
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(bool optOut);
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute(int mute, ref Guid eventContext);
            [PreserveSig] int GetMute(out int mute);
        }

        static readonly List<ISimpleAudioVolume> muted = new List<ISimpleAudioVolume>();

        // Marker file: present while this app is holding the wallpaper muted. If the app is killed
        // while the lyrics layer is open, the next start finds it and gives the wallpaper its sound
        // back, so a crash can never leave the desktop silent.
        static string FlagPath
        {
            get { try { return System.IO.Path.Combine(Settings.Dir, "wallpaper-muted.flag"); } catch { return ""; } }
        }

        static bool IsWallpaperProcess(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string path = null;
                    try { path = p.MainModule.FileName; } catch { }
                    if (string.IsNullOrEmpty(path)) return false;
                    // Lively itself, its video engine (mpv) and its web engines all run out of the
                    // Lively install folder, wherever that is (Store app, winget, installer).
                    return path.IndexOf("lively", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        /// <summary>Mute every audio session of the live wallpaper. Idempotent: call it again while the
        /// layer is open and it only mutes sessions that are not muted yet (e.g. after a new track
        /// or a Lively restart). Sessions the user had already muted are left alone.</summary>
        public static void MuteWallpaper()
        {
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out dev) != 0 || dev == null) return;
                Guid iid = typeof(IAudioSessionManager2).GUID;
                object o;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0 || o == null) return;
                IAudioSessionManager2 mgr = (IAudioSessionManager2)o;
                IAudioSessionEnumerator se;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null) return;
                int n;
                if (se.GetCount(out n) != 0) return;
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl ctl;
                    if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                    IAudioSessionControl2 c2 = ctl as IAudioSessionControl2;
                    if (c2 == null) continue;
                    uint pid;
                    if (c2.GetProcessId(out pid) != 0 || pid == 0) continue;
                    if (!IsWallpaperProcess((int)pid)) continue;
                    ISimpleAudioVolume vol = ctl as ISimpleAudioVolume;
                    if (vol == null) continue;
                    int was;
                    if (vol.GetMute(out was) != 0) continue;
                    if (was != 0) continue;
                    Guid ctx = Guid.Empty;
                    if (vol.SetMute(1, ref ctx) == 0) muted.Add(vol);
                }
                if (muted.Count > 0)
                {
                    string fp = FlagPath;
                    if (fp.Length > 0) try { System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fp)); System.IO.File.WriteAllText(fp, ""); } catch { }
                }
            }
            catch { }
        }

        /// <summary>Unmute everything MuteWallpaper muted.</summary>
        public static void UnmuteWallpaper()
        {
            for (int i = 0; i < muted.Count; i++)
            {
                try { Guid ctx = Guid.Empty; muted[i].SetMute(0, ref ctx); } catch { }
            }
            muted.Clear();
            try
            {
                string fp = FlagPath;
                if (fp.Length > 0 && System.IO.File.Exists(fp)) System.IO.File.Delete(fp);
            }
            catch { }
        }

        /// <summary>Called once at startup: if the previous run died while it was holding the wallpaper
        /// muted, unmute Lively's sessions now and clear the marker.</summary>
        public static void RestoreIfLeftMuted()
        {
            try
            {
                string fp = FlagPath;
                if (fp.Length == 0 || !System.IO.File.Exists(fp)) return;
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out dev) == 0 && dev != null)
                {
                    Guid iid = typeof(IAudioSessionManager2).GUID;
                    object o;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) == 0 && o != null)
                    {
                        IAudioSessionEnumerator se;
                        if (((IAudioSessionManager2)o).GetSessionEnumerator(out se) == 0 && se != null)
                        {
                            int n;
                            if (se.GetCount(out n) == 0)
                            {
                                for (int i = 0; i < n; i++)
                                {
                                    IAudioSessionControl ctl;
                                    if (se.GetSession(i, out ctl) != 0 || ctl == null) continue;
                                    IAudioSessionControl2 c2 = ctl as IAudioSessionControl2;
                                    if (c2 == null) continue;
                                    uint pid;
                                    if (c2.GetProcessId(out pid) != 0 || pid == 0) continue;
                                    if (!IsWallpaperProcess((int)pid)) continue;
                                    ISimpleAudioVolume vol = ctl as ISimpleAudioVolume;
                                    if (vol == null) continue;
                                    Guid ctx = Guid.Empty;
                                    vol.SetMute(0, ref ctx);
                                }
                            }
                        }
                    }
                }
                try { System.IO.File.Delete(fp); } catch { }
            }
            catch { }
        }
    }
}
