using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>自动更新：从当前节点拉取新版本（沿用 20/22 报文）</summary>
    internal static class Updater
    {
        public static string CurrentVersion
        {
            get
            {
                try
                {
                    string p = Application.ExecutablePath;
                    string v = FileVersionInfo.GetVersionInfo(p).FileVersion;
                    return string.IsNullOrEmpty(v) ? "0.0.0.0" : v;
                }
                catch { return "0.0.0.0"; }
            }
        }

        /// <summary>远端版本是否比本地新（只升不降）</summary>
        public static bool IsNewer(string remote, string local)
        {
            try
            {
                string[] a = (remote ?? "").Split('.');
                string[] b = (local ?? "").Split('.');
                int n = Math.Max(a.Length, b.Length);
                for (int i = 0; i < n; i++)
                {
                    int x = 0, y = 0;
                    if (i < a.Length) int.TryParse(a[i], out x);
                    if (i < b.Length) int.TryParse(b[i], out y);
                    if (x != y) return x > y;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>返回 "V|版本|大小|sha16"，失败 null</summary>
        static string _lastHttpFile;

        /// <summary>HTTP 直连下载更新包（/dl/update），返回 null 表示成功</summary>
        static string HttpDownload(string host, int size, string expectSha16, Action<int, int> progress)
        {
            try
            {
                string tmp = Path.Combine(Profile.Dir, "update_http.new");
                string ipHost = host;
                try { System.Net.IPAddress a = GameFiles.Resolve(host); if (a != null) ipHost = a.ToString(); } catch { }
                // 固定走上海节点：三台里只有它是长期开着的，CF 带宽不适合分发
                string url = "http://" + ipHost + ":" + P.ApiPort + "/dl/update";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 120000;
                req.ReadWriteTimeout = 90000;
                req.UserAgent = "VSLanPlayer";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (FileStream fs = File.Create(tmp))
                {
                    byte[] buf = new byte[65536];
                    int got = 0, total = size > 0 ? size : (int)resp.ContentLength;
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
                    if (size > 0 && got != size)
                    {
                        try { File.Delete(tmp); } catch { }
                        return "长度不符（" + got + " / " + size + "）";
                    }
                }
                string sha = Sha16(tmp);
                if (expectSha16.Length > 0 && !sha.Equals(expectSha16, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tmp); } catch { }
                    return "校验失败（" + sha + "）";
                }
                _lastHttpFile = tmp;
                return null;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(Path.Combine(Profile.Dir, "update_http.new"))) File.Delete(Path.Combine(Profile.Dir, "update_http.new")); } catch { }
                return ex.Message;
            }
        }

        /// <summary>
        /// 查服务器版本：HTTP /api/stats（节点），返回 "V|版本|大小|sha"；拿不到返回 null。
        /// 旧的 UDP VerReq 通道已废弃（现在控制面在 Cloudflare，数据在节点）。
        /// </summary>
        public static string CheckVersion(string host, int port, int timeoutMs)
        {
            foreach (string h in Candidates(host))
            {
                try
                {
                    System.Net.IPAddress ip = Resolve(h);
                    string hp = ip != null ? ip.ToString() : h;
                    string url = "http://" + hp + ":" + P.ApiPort + "/api/stats";
                    System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                    req.Timeout = timeoutMs + 3000;
                    req.ReadWriteTimeout = timeoutMs + 3000;
                    req.UserAgent = "VSLanPlayer";
                    string body;
                    using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
                    using (System.IO.StreamReader sr = new System.IO.StreamReader(resp.GetResponseStream(), System.Text.Encoding.UTF8))
                        body = sr.ReadToEnd();
                    var m = System.Text.RegularExpressions.Regex.Match(body, "\"version\"\\s*:\\s*\"([0-9.]+)\"");
                    if (!m.Success)
                    {
                        try
                        {
                            System.Net.HttpWebRequest hr0 = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://" + Profile.ControlHost + "/api/version");
                            hr0.Timeout = 8000;
                            string vb;
                            using (System.Net.HttpWebResponse r0 = (System.Net.HttpWebResponse)hr0.GetResponse())
                            using (System.IO.StreamReader s0 = new System.IO.StreamReader(r0.GetResponseStream(), System.Text.Encoding.UTF8))
                                vb = s0.ReadToEnd();
                            m = System.Text.RegularExpressions.Regex.Match(vb, "\"version\"\\s*:\\s*\"([0-9.]+)\"");
                        }
                        catch { }
                    }
                    if (m.Success && m.Groups[1].Value.Length > 0)
                    {
                        long sz = 0;
                        try
                        {
                            System.Net.HttpWebRequest hr = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://" + hp + ":" + P.ApiPort + "/dl/update");
                            hr.Method = "HEAD";
                            hr.Timeout = 8000;
                            using (System.Net.HttpWebResponse hres = (System.Net.HttpWebResponse)hr.GetResponse())
                                sz = hres.ContentLength;
                        }
                        catch { }
                        if (sz <= 0) sz = 1;
                        return "V|" + m.Groups[1].Value + "|" + sz + "|";
                    }
                }
                catch { }
            }
            return null;
        }

        /// <summary>节点候选：先用传入的，再逐个试节点池（更新包三台都有）</summary>
        static System.Collections.Generic.List<string> Candidates(string host)
        {
            var list = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(host)) list.Add(host);
            try
            {
                foreach (NodeInfo n in Profile.LoadNodes())
                    if (!list.Contains(n.Host)) list.Add(n.Host);
            }
            catch { }
            try { if (!list.Contains(Profile.OfficialHost)) list.Insert(0, Profile.OfficialHost); } catch { }
            return list;
        }

        public static string Download(string host, int port, int size, string expectSha16,
                                      Action<int, int> progress)
        {
            try
            {
                // 只用 HTTP（/dl/update，带断点续传）；UDP 分块已废弃
                // 注意：HttpDownload 成功时返回 null、失败时返回错误串；
                // 这里要统一成"成功返回文件路径、失败返回 null"，否则调用方会反过来判断
                string err = HttpDownload(host, size, expectSha16, progress);
                return err == null ? _lastHttpFile : null;
                IPAddress ip = Resolve(host);
                if (ip == null || size <= 0) return null;
                // 放数据目录而不是系统临时目录：同盘替换更快，也不受 TEMP 权限/清理策略影响
                string tmp = Path.Combine(Profile.Dir, "vslan_update.exe");
                if (File.Exists(tmp)) File.Delete(tmp);
                using (FileStream fs = File.Create(tmp))
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.ReceiveTimeout = 800;    // 丢包重发要快，别让一次超时拖 2.5 秒
                    s.Connect(new IPEndPoint(ip, port));
                    // 常驻 16 个请求在途：658KB 大约 1~2 秒下完
                    const int Chunk = 1400;    // 必须和服务端的 UPD_CHUNK 一致（MTU 安全，不分片就不丢包）
                    byte[] buf = new byte[Chunk + 128];
                    byte[] req = P.Build(P.UpdReq, "VSUPD001", 1, null, 0);
                    int total = (size + Chunk - 1) / Chunk;
                    bool[] done = new bool[total];
                    List<long> inflight = new List<long>();
                    long next = 0, got = 0;
                    int timeouts = 0;

                    while (got < size)
                    {
                        while (inflight.Count < 16 && next < size)
                        {
                            SendUpdChunk(s, req, next);
                            inflight.Add(next);
                            next += Chunk;
                        }
                        try
                        {
                            int n = s.Receive(buf);
                            if (n <= P.Header + 4 || buf[0] != P.UpdAck) continue;
                            long off = ((long)(buf[P.Header] << 24) | (long)(buf[P.Header + 1] << 16) |
                                        (long)(buf[P.Header + 2] << 8) | buf[P.Header + 3]);
                            int len = n - P.Header - 4;
                            if (off < 0 || off >= size || len <= 0) continue;
                            int idx = (int)(off / Chunk);
                            if (idx < 0 || idx >= total || done[idx]) continue;
                            fs.Seek(off, SeekOrigin.Begin);
                            fs.Write(buf, P.Header + 4, len);
                            done[idx] = true;
                            got += len;
                            inflight.Remove(off);
                            timeouts = 0;
                            if (progress != null) progress((int)got, size);
                        }
                        catch (SocketException)
                        {
                            timeouts++;
                            if (timeouts > 40) break;
                            foreach (long o in inflight.ToArray()) SendUpdChunk(s, req, o);
                        }
                    }
                    if (got < size) { fs.Close(); try { File.Delete(tmp); } catch { } return null; }
                }
                if (!string.IsNullOrEmpty(expectSha16))
                {
                    string sha = Sha16(tmp);
                    if (!sha.StartsWith(expectSha16, StringComparison.OrdinalIgnoreCase))
                    {
                        Profile.Log("[更新] 校验失败 " + sha + " != " + expectSha16);
                        try { File.Delete(tmp); } catch { }
                        return null;
                    }
                }
                return tmp;
            }
            catch (Exception e) { Profile.Log("[更新] 下载失败: " + e.Message); return null; }
        }

        static void SendUpdChunk(Socket s, byte[] req, long off)
        {
            byte[] full = new byte[req.Length + 4];
            Array.Copy(req, full, req.Length);
            full[req.Length] = (byte)(off >> 24);
            full[req.Length + 1] = (byte)(off >> 16);
            full[req.Length + 2] = (byte)(off >> 8);
            full[req.Length + 3] = (byte)off;
            s.Send(full);
        }

        static string Sha16(string path)
        {
            try
            {
                using (FileStream fs = File.OpenRead(path))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        /// <summary>原地替换自身并重启：运行中的 exe 可以先改名，改名后原名字就空出来了</summary>
        public static bool ApplyAndRestart(string newExe)
        {
            try
            {
                string cur = Application.ExecutablePath;
                string old = cur + ".old";
                try { if (File.Exists(old)) File.Delete(old); } catch { }
                File.Move(cur, old);                     // 重命名正在运行的镜像，允许
                try
                {
                    File.Copy(newExe, cur, true);        // 原名字已经空出来，直接落新版本
                }
                catch
                {
                    try { File.Move(old, cur); } catch { }   // 放回去，退回批处理
                    throw;
                }
                try { File.Delete(newExe); } catch { }
                ProcessStartInfo self = new ProcessStartInfo(cur);
                self.WorkingDirectory = Path.GetDirectoryName(cur);
                self.UseShellExecute = false;
                Process.Start(self);
                Profile.Log("[更新] 已原地替换并重启");
                return true;
            }
            catch (Exception e)
            {
                Profile.Log("[更新] 原地替换失败，改用批处理: " + e.Message);
                return ApplyAndRestartViaBatch(newExe);
            }
        }

        /// <summary>兜底：批处理等进程退出后覆盖</summary>
        static bool ApplyAndRestartViaBatch(string newExe)
        {
            try
            {
                string cur = Application.ExecutablePath;
                string bat = Path.Combine(Profile.Dir, "vslan_patch.bat");
                string script =
                    "@echo off\r\n" +
                    "setlocal enabledelayedexpansion\r\n" +
                    "set N=0\r\n" +
                    ":retry\r\n" +
                    "ping 127.0.0.1 -n 2 >nul\r\n" +
                    "move /y \"" + newExe + "\" \"" + cur + "\" >nul 2>&1\r\n" +
                    "if exist \"" + newExe + "\" (\r\n" +
                    "  set /a N+=1\r\n" +
                    "  if !N! lss 40 goto retry\r\n" +
                    ")\r\n" +
                    "if exist \"" + newExe + "\" (\r\n" +
                    "  echo cannot overwrite> \"" + Path.Combine(Profile.Dir, "update_failed.txt") + "\"\r\n" +
                    ")\r\n" +
                    "start \"\" \"" + cur + "\"\r\n" +
                    "del \"%~f0\"\r\n";
                File.WriteAllText(bat, script, Encoding.Default);
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
                return true;
            }
            catch (Exception e) { Profile.Log("[更新] 替换失败: " + e.Message); return false; }
        }

        static IPAddress Resolve(string host)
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
    }
}
