using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace VsLan
{
    /// <summary>
    /// 游戏文件校验与下载（节点下发）：清单 "名字|sha256|大小"，
    /// 分片 1000 字节拉取，只有哈希对得上才算成功。
    /// </summary>
    internal static class GameFiles
    {
        public class Entry
        {
            public string Name = "";
            public string Sha = "";
            public long Size;
        }

        public static IPAddress Resolve(string host)
        {
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip;
            try
            {
                IPAddress[] a = Dns.GetHostAddresses(host);
                foreach (IPAddress x in a) if (x.AddressFamily == AddressFamily.InterNetwork) return x;
                if (a.Length > 0) return a[0];
            }
            catch { }
            return null;
        }

        /// <summary>
        /// HTTP 用 IP 而不是域名：国内云主机对未备案域名会返回"备案"拦截页（HTTP 层按 Host 劫持），
        /// 换成 IP 就正常。DNS 解析失败才退回原样。
        /// </summary>
        static string HttpHost(string host)
        {
            try
            {
                IPAddress ip = Resolve(host);
                if (ip != null) return ip.ToString();
            }
            catch { }
            return host;
        }

        /// <summary>文件清单走 HTTP（/api/files，带 sha256）；UDP 分块清单已废弃</summary>
        static string _activeHost = null;
        static int _activePort;
        static DateTime _activeAt = DateTime.MinValue;

        /// <summary>
        /// 游戏文件在各节点上都有；CF 上没有（KV 只放了桥接和助手本体）。
        /// 这里按"谁能给清单"选一个节点，找到后缓存 60 秒，失败就换下一个。
        /// </summary>
        static string ActiveHost(string primary, int port)
        {
            if (_activeHost != null && (DateTime.Now - _activeAt).TotalSeconds < 60 &&
                (_activeHost == primary || !NodeHosts(primary).Contains(_activeHost)))
                return _activeHost;
            List<string> hosts = NodeHosts(primary);
            foreach (string h in hosts)
            {
                try
                {
                    string url = "http://" + HttpHost(h) + ":" + P.ApiPort + "/api/files";
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 5000;
                    req.ReadWriteTimeout = 5000;
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        if (body.IndexOf("Bleach vs. Naruto.exe", StringComparison.Ordinal) >= 0)
                        {
                            _activeHost = h; _activePort = port; _activeAt = DateTime.Now;
                            return h;
                        }
                    }
                }
                catch { }
            }
            _activeHost = primary; _activePort = port; _activeAt = DateTime.Now;
            return primary;
        }

        /// <summary>候选节点：传进来的那个 + 节点池里的其它节点</summary>
        static List<string> NodeHosts(string primary)
        {
            List<string> list = new List<string>();
            // 固定上海优先：它是唯一长期开着的节点，CF 带宽不适合分发文件
            try { if (!list.Contains(Profile.OfficialHost)) list.Add(Profile.OfficialHost); } catch { }
            if (!string.IsNullOrEmpty(primary) && !list.Contains(primary)) list.Add(primary);
            try
            {
                foreach (NodeInfo n in Profile.LoadNodes())
                    if (!list.Contains(n.Host)) list.Add(n.Host);
            }
            catch { }
            return list;
        }

        public static List<Entry> GetList(string host, int port, int timeoutMs)
        {
            host = ActiveHost(host, port);
            List<Entry> outp = new List<Entry>();
            try
            {
                string url = "http://" + HttpHost(host) + ":" + P.ApiPort + "/api/files";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = Math.Max(5000, timeoutMs);
                req.ReadWriteTimeout = 15000;
                req.UserAgent = "VSLanPlayer";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    Dictionary<string, object> root = Json.Parse(sr.ReadToEnd());
                    object filesObj;
                    List<object> files = (root != null && root.TryGetValue("files", out filesObj))
                                         ? filesObj as List<object> : null;
                    if (files == null) return outp;
                    foreach (object o in files)
                    {
                        Dictionary<string, object> f = o as Dictionary<string, object>;
                        if (f == null) continue;
                        Entry e = new Entry();
                        e.Name = Json.Str(f, "name");
                        e.Sha = Json.Str(f, "sha");
                        e.Size = Json.Int(f, "size", 0);
                        if (e.Name.Length > 0) outp.Add(e);
                    }
                }
            }
            catch { }
            return outp;
        }

        public static string Sha256(string path)
        {
            try
            {
                using (FileStream fs = File.OpenRead(path))
                using (SHA256 sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }

        /// <summary>HTTP 直连下载（节点 /dl/&lt;文件名&gt;），返回 null 表示成功</summary>
        static string HttpDownload(string host, int apiPort, Entry e, string dest, int timeoutMs,
                                   Action<long, long> progress)
        {
            try
            {
                string tmp = dest + ".http";
                string dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string url = "http://" + HttpHost(host) + ":" + P.ApiPort + "/dl/" + Uri.EscapeDataString(e.Name);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 120000;   // 节点限速 1 MB/s，20 MB 文件需 ~20 秒，别再用 20 秒超时
                req.ReadWriteTimeout = 90000;
                req.AllowAutoRedirect = true;
                req.UserAgent = "VSLanPlayer/2.5";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (FileStream fs = File.Create(tmp))
                {
                    byte[] buf = new byte[65536];
                    long got = 0, total = e.Size > 0 ? e.Size : resp.ContentLength;
                    if (progress != null) progress(0, total);
                    DateTime last = DateTime.MinValue;
                    while (true)
                    {
                        int n = rs.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        got += n;
                        if (progress != null && (DateTime.Now - last).TotalMilliseconds > 120)
                        {
                            last = DateTime.Now;
                            progress(got, total);
                        }
                    }
                    fs.Flush();
                    if (progress != null) progress(got, total);
                    if (e.Size > 0 && got != e.Size)
                    {
                        try { File.Delete(tmp); } catch { }
                        return "长度不符（" + got + " / " + e.Size + "）";
                    }
                }
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
                return null;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(dest + ".http")) File.Delete(dest + ".http"); } catch { }
                return ex.Message;
            }
        }

        /// <summary>
        /// 纯 HTTP 下载（节点 /dl/），带断点续传：
        /// 先写 .part，中断后下次从已下载的字节继续（Range: bytes=N-），校验长度后才改名。
        /// 不再回退到 UDP 分块——那条路在丢包链路上只有几十 KB/s，比没有还糟。
        /// </summary>
        public static string Download(string host, int port, Entry e, string dest, int timeoutMs,
                                      Action<long, long> progress)
        {
            host = ActiveHost(host, port);
            string part = dest + ".part";
            string dir = Path.GetDirectoryName(dest);
            try { if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir); } catch { }

            string url = "http://" + HttpHost(host) + ":" + P.ApiPort + "/dl/" + Uri.EscapeDataString(e.Name);
            string lastErr = "未知错误";
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    long have = 0;
                    if (File.Exists(part)) have = new FileInfo(part).Length;
                    if (e.Size > 0 && have > e.Size) { File.Delete(part); have = 0; }

                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 120000;
                    req.ReadWriteTimeout = 90000;
                    req.UserAgent = "VSLanPlayer";
                    if (have > 0) req.AddRange((int)have);

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        bool resume = (int)resp.StatusCode == 206;
                        if (have > 0 && !resume) have = 0;          // 服务器不支持续传，从头来
                        using (Stream rs = resp.GetResponseStream())
                        using (FileStream fs = new FileStream(part, resume ? FileMode.Append : FileMode.Create,
                                                              FileAccess.Write, FileShare.None))
                        {
                            byte[] buf = new byte[65536];
                            long got = have, total = e.Size > 0 ? e.Size : have + resp.ContentLength;
                            if (progress != null) progress(got, total);
                            DateTime last = DateTime.MinValue;
                            while (true)
                            {
                                int n = rs.Read(buf, 0, buf.Length);
                                if (n <= 0) break;
                                fs.Write(buf, 0, n);
                                got += n;
                                if (progress != null && (DateTime.Now - last).TotalMilliseconds > 120)
                                {
                                    last = DateTime.Now;
                                    progress(got, total);
                                }
                            }
                            fs.Flush();
                            if (progress != null) progress(got, total);
                        }
                    }

                    long size = new FileInfo(part).Length;
                    if (e.Size > 0 && size != e.Size)
                    {
                        lastErr = "长度不符（" + size + " / " + e.Size + "）";
                        Profile.Log("[游戏文件] " + e.Name + " " + lastErr + "，继续续传");
                        continue;
                    }
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(part, dest);
                    return null;
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                    Profile.Log("[游戏文件] " + e.Name + " 第 " + (attempt + 1) + " 次下载失败：" + ex.Message + "（已下载部分会保留，下次续传）");
                    System.Threading.Thread.Sleep(800);
                }
            }
            return lastErr;
        }
        /// <summary>读本地游戏目录里的 version.json，拿版本号（读不到返回空）</summary>
        public static string LocalVersion(string gameDir)
        {
            try
            {
                string p = Path.Combine(gameDir, "version.json");
                if (!File.Exists(p)) return "";
                Dictionary<string, object> o = Json.Parse(File.ReadAllText(p, Encoding.UTF8));
                return o == null ? "" : Json.Str(o, "version");
            }
            catch { return ""; }
        }

        /// <summary>从服务器拉 version.json（HTTP，自动转 IP），拿版本号</summary>
        public static string ServerVersion(string host, int port)
        {
            host = ActiveHost(host, port);
            try
            {
                string url = "http://" + HttpHost(host) + ":" + P.ApiPort + "/dl/version.json";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    Dictionary<string, object> o = Json.Parse(sr.ReadToEnd());
                    return o == null ? "" : Json.Str(o, "version");
                }
            }
            catch { return ""; }
        }

        /// <summary>比较 "3.8.8.6" 这类版本号：a&gt;b 返回正数</summary>
        public static int CompareVersion(string a, string b)
        {
            try
            {
                string[] xs = (a ?? "").Trim().Split('.'), ys = (b ?? "").Trim().Split('.');
                for (int i = 0; i < Math.Max(xs.Length, ys.Length); i++)
                {
                    int x = 0, y = 0;
                    if (i < xs.Length) int.TryParse(xs[i], out x);
                    if (i < ys.Length) int.TryParse(ys[i], out y);
                    if (x != y) return x - y;
                }
                return 0;
            }
            catch { return 0; }
        }

        public static List<Entry> Check(string host, int port, string gameDir)
        {
            List<Entry> bad = new List<Entry>();
            List<Entry> list = GetList(host, port, 4000);
            if (list.Count == 0) return bad;
            foreach (Entry e in list)
            {
                string local = FindLocal(gameDir, e.Name);
                if (local == null) { bad.Add(e); continue; }
                string sha = Sha256(local);
                if (sha == null || !sha.Equals(e.Sha, StringComparison.OrdinalIgnoreCase)) bad.Add(e);
            }
            return bad;
        }

        public static List<Entry> List(string host, int port)
        {
            return GetList(host, port, 4000);
        }

        /// <summary>逐个下载修复，onStep 给界面报文字</summary>
        /// <summary>返回 null 表示全部成功，否则是错误文字</summary>
        public static string Fix(string host, int port, string gameDir, List<Entry> bad,
                                 Action<string> onStep, Action<long, long> onProgress)
        {
            List<string> failed = new List<string>();
            foreach (Entry e in bad)
            {
                string local = FindLocal(gameDir, e.Name);
                if (local == null) local = DefaultPath(gameDir, e.Name);
                if (onStep != null) onStep("正在下载 " + e.Name + "（" + P.Size(e.Size) + "）");
                string err = Download(host, port, e, local, 2000, onProgress);
                if (err != null) { failed.Add(e.Name + "：" + err); continue; }
                string sha = Sha256(local);
                if (sha == null || !sha.Equals(e.Sha, StringComparison.OrdinalIgnoreCase))
                {
                    failed.Add(e.Name + "：校验不通过");
                    continue;
                }
                if (onStep != null) onStep("已更新 " + e.Name);
            }
            if (failed.Count == 0) return null;
            string msg = "";
            foreach (string f in failed) msg += (msg.Length == 0 ? "" : "；") + f;
            return msg;
        }

        static bool IsBridge(string name)
        {
            return name.IndexOf("LANBridge", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string BridgeDir(string gameDir)
        {
            return Path.Combine(Path.Combine(gameDir, "assets"), "bridge");
        }

        /// <summary>文件缺失时该放哪：AIR 运行库和桥接都有固定目录结构</summary>
        /// <summary>语言包：放在游戏目录的 lang\ 下</summary>
        static bool IsLang(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (!n.EndsWith(".json")) return false;
            if (n == "version.json") return false;
            return n == "zh-cn.json" || n == "zh-tw.json" || n == "en.json" ||
                   n == "ja.json" || n == "vi-vn.json" || n == "ko.json" || n == "ru.json";
        }

        public static string DefaultPath(string gameDir, string name)
        {
            if (IsLang(name)) return Path.Combine(Path.Combine(gameDir, "lang"), name);
            if (name.IndexOf("Adobe", StringComparison.OrdinalIgnoreCase) >= 0)
                return Path.Combine(Path.Combine(Path.Combine(Path.Combine(gameDir, "Adobe AIR"), "Versions"), "1.0"), name);
            if (IsBridge(name)) return Path.Combine(BridgeDir(gameDir), name);
            return Path.Combine(gameDir, name);
        }

        public static string FindLocal(string gameDir, string name)
        {
            try
            {
                if (IsLang(name))
                {
                    string lp = Path.Combine(Path.Combine(gameDir, "lang"), name);
                    if (File.Exists(lp)) return lp;
                }
                if (IsBridge(name))
                {
                    string bp = Path.Combine(BridgeDir(gameDir), name);
                    if (File.Exists(bp)) return bp;
                }
                if (name.IndexOf("Adobe", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string[] cands = {
                        Path.Combine(gameDir, Path.Combine("Adobe AIR", Path.Combine("Versions", name))),
                        Path.Combine(gameDir, Path.Combine("Adobe AIR", name)),
                        Path.Combine(gameDir, name),
                    };
                    foreach (string c in cands) if (File.Exists(c)) return c;
                    foreach (string f in Directory.GetFiles(gameDir, name, SearchOption.AllDirectories)) return f;
                    return null;
                }
                string direct = Path.Combine(gameDir, name);
                if (File.Exists(direct)) return direct;
                foreach (string f in Directory.GetFiles(gameDir, name, SearchOption.AllDirectories)) return f;
            }
            catch { }
            return null;
        }
    }
}
