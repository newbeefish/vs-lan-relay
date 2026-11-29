using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace VsLan
{
    /// <summary>节点池：拉取节点列表、测速、维护本地列表</summary>
    internal static class NodePool
    {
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

        /// <summary>向节点要节点池，返回 "名字|host:port" 列表</summary>
        public static List<string> Fetch(string host, int port, int timeoutMs)
        {
            List<string> outp = new List<string>();
            try
            {
                IPAddress ip = Resolve(host);
                if (ip == null) return outp;
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.ReceiveTimeout = timeoutMs;
                    s.Connect(new IPEndPoint(ip, port));
                    byte[] q = P.Build(P.NodesReq, "VSPOOL01", 1, null, 0);
                    s.Send(q);
                    byte[] buf = new byte[8192];
                    int n = s.Receive(buf);
                    if (n <= P.Header) return outp;
                    string txt = P.Str(buf, P.Header, n - P.Header);
                    if (!txt.StartsWith("NODES")) return outp;
                    foreach (string item in txt.Substring(5).Split(';'))
                    {
                        string t = item.Trim();
                        if (t.Length > 0) outp.Add(t);
                    }
                }
            }
            catch { }
            return outp;
        }

        /// <summary>UDP 探测延迟，-1 = 不通</summary>
        public static int Ping(string host, int port, int timeoutMs)
        {
            try
            {
                IPAddress ip = Resolve(host);
                if (ip == null) return -1;
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.ReceiveTimeout = timeoutMs;
                    s.Connect(new IPEndPoint(ip, port));
                    byte[] q = P.Build(P.Ping, "VSPING01", 1, null, 0);
                    DateTime t0 = DateTime.Now;
                    s.Send(q);
                    byte[] buf = new byte[2048];
                    int n = s.Receive(buf);
                    if (n >= P.Header && buf[0] == P.Pong)
                        return (int)(DateTime.Now - t0).TotalMilliseconds;
                }
            }
            catch { }
            return -1;
        }

        /// <summary>并发测速，每测完一个回调一次</summary>
        public static void ScanAsync(List<NodeInfo> nodes, Action<NodeInfo> onEach, Action onDone)
        {
            int pending = nodes.Count;
            if (pending == 0) { if (onDone != null) onDone(); return; }
            foreach (NodeInfo n in nodes)
            {
                NodeInfo cur = n;
                Thread t = new Thread(delegate ()
                {
                    int rtt = Ping(cur.Host, cur.Port, 2000);
                    cur.Rtt = rtt;
                    cur.Reachable = rtt >= 0;
                    try { if (onEach != null) onEach(cur); } catch { }
                    if (Interlocked.Decrement(ref pending) == 0 && onDone != null) onDone();
                });
                t.IsBackground = true;
                t.Start();
            }
        }

        /// <summary>把服务器返回的 "名字|host:port" 合进本地列表</summary>
        public static int Merge(List<NodeInfo> target, List<string> fetched)
        {
            int added = 0;
            foreach (string item in fetched)
            {
                string name = item;
                string hp = item;
                int bar = item.IndexOf('|');
                if (bar > 0) { name = item.Substring(0, bar); hp = item.Substring(bar + 1); }
                string h; int p;
                if (!Profile.SplitHostPort(hp, out h, out p)) continue;
                bool dup = false;
                foreach (NodeInfo n in target)
                    if (n.Host == h && n.Port == p) { dup = true; break; }
                if (dup) continue;
                target.Add(new NodeInfo(name.Trim(), h, p, false));
                added++;
            }
            return added;
        }
    }
}
