using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Launchpad
{
    internal static class Weather
    {
        /// <summary>Fetches "City|temp|condition" from wttr.in (no API key). Callback gets null on failure.</summary>
        public static void FetchAsync(Action<string> done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string result = null;
                try
                {
                    try
                    {
                        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;
                        ServicePointManager.Expect100Continue = false;
                    }
                    catch { }
                    var req = (HttpWebRequest)WebRequest.Create("https://wttr.in/?format=j1");
                    req.Timeout = 9000;
                    req.ReadWriteTimeout = 9000;
                    req.UserAgent = "curl/8.4.0";
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        string temp = Match(body, "\"temp_C\"\\s*:\\s*\"(-?\\d+)");
                        string desc = Match(body, "\"weatherDesc\"\\s*:\\s*\\[\\s*\\{\\s*\"value\"\\s*:\\s*\"([^\"]+)\"");
                        string area = Match(body, "\"areaName\"\\s*:\\s*\\[\\s*\\{\\s*\"value\"\\s*:\\s*\"([^\"]+)\"");
                        if (temp != null && desc != null)
                            result = (area ?? "Local") + "|" + temp + "|" + desc;
                    }
                }
                catch { result = null; }
                if (done != null) done(result);
            });
        }

        static string Match(string body, string pattern)
        {
            Match m = Regex.Match(body, pattern);
            if (!m.Success) return null;
            string v = m.Groups[1].Value.Trim();
            if (v.Length == 0) return null;
            try { v = Uri.UnescapeDataString(v); } catch { }
            return v;
        }
    }
}
