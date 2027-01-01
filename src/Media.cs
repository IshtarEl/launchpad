using System;
using System.IO;
using System.Threading;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Launchpad
{
    internal class MediaInfo
    {
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public bool Playing;
        public bool Available;
        public double Position;   // seconds into the track, at PositionAtUtc
        public DateTime PositionAtUtc = DateTime.MinValue; // UTC moment the Position reading refers to
        public double Duration;   // seconds, 0 when unknown
        public double Rate = 1.0; // playback rate (1.0 = normal; some players report 0 when paused)
        public int Repeat = -1;   // MediaPlaybackAutoRepeatMode: 0 none, 1 track, 2 list; -1 unknown
        public byte[] Art;        // album art bytes (JPEG/PNG), only when requested
    }

    /// <summary>System Media Transport Controls via WinRT (Windows 10 1809+). Every call is guarded:
    /// on older systems the type load fails and the caller falls back to media keys.
    /// No Spotify token, no Web API: whatever is playing (Spotify, browser, local player) is
    /// already published to Windows, and that is what we read.</summary>
    internal static class Media
    {
        public static MediaInfo Query() { return Query(false); }

        public static MediaInfo Query(bool withArt)
        {
            var res = new MediaInfo();
            try
            {
                IAsyncOperation<GlobalSystemMediaTransportControlsSessionManager> op =
                    GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (!Wait(op, 1500)) return res;
                GlobalSystemMediaTransportControlsSessionManager mgr = op.GetResults();
                if (mgr == null) return res;
                GlobalSystemMediaTransportControlsSession s = mgr.GetCurrentSession();
                if (s == null) return res;
                res.Available = true;
                try
                {
                    GlobalSystemMediaTransportControlsSessionPlaybackInfo pb = s.GetPlaybackInfo();
                    if (pb != null)
                    {
                        res.Playing = pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                        try { res.Repeat = (int)pb.AutoRepeatMode; } catch { }
                        // PlaybackRate is optional in the projection (1809+): read it reflectively so a
                        // missing member on an older build cannot break the whole query
                        try
                        {
                            System.Reflection.PropertyInfo pi = pb.GetType().GetProperty("PlaybackRate");
                            if (pi != null)
                            {
                                object v = pi.GetValue(pb, null);
                                if (v != null)
                                {
                                    double r = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
                                    if (r > 0.1 && r < 8.0) res.Rate = r;
                                }
                            }
                        }
                        catch { }
                    }
                }
                catch { }
                try
                {
                    GlobalSystemMediaTransportControlsSessionTimelineProperties tl = s.GetTimelineProperties();
                    DateTime nowUtc = DateTime.UtcNow;
                    res.Position = Math.Max(0.0, tl.Position.TotalSeconds);
                    res.Duration = Math.Max(0.0, (tl.EndTime - tl.StartTime).TotalSeconds);
                    // The position is a snapshot: LastUpdatedTime says when it was true. Players that
                    // refresh it every poll (Spotify, browsers, Groove) give a clock that can be
                    // extrapolated across the poll interval instead of re-anchoring stale readings.
                    // A timestamp far in the past or ahead of our clock is not trusted: the reading is
                    // then taken as "now" (the moment GetTimelineProperties returned).
                    res.PositionAtUtc = nowUtc;
                    try
                    {
                        double age = (nowUtc - tl.LastUpdatedTime.UtcDateTime).TotalSeconds;
                        if (age >= -0.25 && age <= 4.0) res.PositionAtUtc = tl.LastUpdatedTime.UtcDateTime;
                    }
                    catch { }
                }
                catch { }
                try
                {
                    IAsyncOperation<GlobalSystemMediaTransportControlsSessionMediaProperties> pop = s.TryGetMediaPropertiesAsync();
                    if (Wait(pop, 1200))
                    {
                        GlobalSystemMediaTransportControlsSessionMediaProperties props = pop.GetResults();
                        if (props != null)
                        {
                            res.Title = props.Title ?? "";
                            res.Artist = props.Artist ?? "";
                            res.Album = props.AlbumTitle ?? "";
                            if (withArt && props.Thumbnail != null)
                                res.Art = ReadThumbnail(props.Thumbnail);
                        }
                    }
                }
                catch { }
            }
            catch { }
            return res;
        }

        static byte[] ReadThumbnail(IRandomAccessStreamReference tr)
        {
            try
            {
                IAsyncOperation<IRandomAccessStreamWithContentType> op = tr.OpenReadAsync();
                if (!Wait(op, 1500)) return null;
                IRandomAccessStreamWithContentType st = op.GetResults();
                if (st == null || st.Size == 0 || st.Size > 8 * 1024 * 1024) return null;
                var dr = new DataReader(st.GetInputStreamAt(0));
                try
                {
                    IAsyncOperation<uint> load = dr.LoadAsync((uint)st.Size);
                    if (!Wait(load, 1500)) return null;
                    byte[] buf = new byte[st.Size];
                    dr.ReadBytes(buf);
                    return buf;
                }
                finally { try { dr.Dispose(); } catch { } }
            }
            catch { return null; }
        }

        /// <summary>cmd: 0 prev, 1 play/pause, 2 next. Returns true when the session handled it.</summary>
        public static bool Command(int cmd)
        {
            try
            {
                IAsyncOperation<GlobalSystemMediaTransportControlsSessionManager> op =
                    GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (!Wait(op, 800)) return false;
                GlobalSystemMediaTransportControlsSessionManager mgr = op.GetResults();
                if (mgr == null) return false;
                GlobalSystemMediaTransportControlsSession s = mgr.GetCurrentSession();
                if (s == null) return false;
                IAsyncOperation<bool> o;
                if (cmd == 0) o = s.TrySkipPreviousAsync();
                else if (cmd == 2) o = s.TrySkipNextAsync();
                else o = s.TryTogglePlayPauseAsync();
                if (!Wait(o, 700)) return false;
                return o.GetResults();
            }
            catch { return false; }
        }

        /// <summary>Set the session repeat mode: 0 none, 1 track, 2 list. Players that expose
        /// TryChangeAutoRepeatModeAsync (Spotify, browsers, Groove) apply it; others ignore it.</summary>
        public static bool SetRepeat(int mode)
        {
            try
            {
                IAsyncOperation<GlobalSystemMediaTransportControlsSessionManager> op =
                    GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (!Wait(op, 800)) return false;
                GlobalSystemMediaTransportControlsSessionManager mgr = op.GetResults();
                if (mgr == null) return false;
                GlobalSystemMediaTransportControlsSession s = mgr.GetCurrentSession();
                if (s == null) return false;
                IAsyncOperation<bool> o = s.TryChangeAutoRepeatModeAsync((MediaPlaybackAutoRepeatMode)mode);
                if (!Wait(o, 700)) return false;
                return o.GetResults();
            }
            catch { return false; }
        }

        static bool Wait<T>(IAsyncOperation<T> op, int ms)
        {
            if (op == null) return false;
            var ev = new ManualResetEvent(false);
            op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus st) { ev.Set(); };
            if (!ev.WaitOne(ms)) return false;
            try { return op.Status == AsyncStatus.Completed; } catch { return false; }
        }

        public static void SendMediaKey(int cmd)
        {
            byte vk = cmd == 0 ? (byte)0xB1 : (cmd == 2 ? (byte)0xB0 : (byte)0xB3);
            Native.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Native.keybd_event(vk, 0, 2, UIntPtr.Zero);
        }
    }
}
