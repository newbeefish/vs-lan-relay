using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace VsLan
{
    /// <summary>
    /// 本机桥接通道：游戏启动的 LANBridge.exe 连到 127.0.0.1:50191..50195，
    /// 之后就是一行一条 JSON 的双向管道。助手不占用游戏的 17477/17478/17511。
    /// </summary>
    internal class BridgeServer
    {
        TcpListener lsn;
        Socket session;
        NetworkStream stream;
        Thread acceptThread, readThread;
        volatile bool running;
        readonly object writeLock = new object();
        readonly byte[] rx = new byte[8192];
        readonly byte[] rxRaw = new byte[8192 * 2];

        public int Port = 0;
        public event Action<string> Log;
        public event Action<string> Line;          // 收到一行（已去掉行尾）
        public event Action Connected;
        public event Action Disconnected;

        void log(string s) { Action<string> h = Log; if (h != null) h(s); }

        public volatile bool SelfTestPassed;

        public bool Running { get { return running; } }
        public bool HasSession { get { return session != null; } }

        public bool Start()
        {
            if (running) return true;
            int start = P.BridgePortBase;
            int envPort;
            if (int.TryParse(Environment.GetEnvironmentVariable("VSLAN_BRIDGE_PORT"), out envPort) && envPort > 0)
                start = envPort;

            // 自动更新刚重启时，旧实例可能还占着 50191（端口释放比进程退出慢）。
            // 所以对第一个端口重试最多 6 秒，抢不到才退到后面的端口——
            // 否则游戏里的桥接会连到那个残留实例上，看起来就像"握手没反应"。
            for (int p = start; p <= P.BridgePortMax; p++)
            {
                int tries = (p == start) ? 60 : 1;
                for (int i = 0; i < tries; i++)
                {
                    try
                    {
                        TcpListener l = new TcpListener(IPAddress.Loopback, p);
                        l.Start();
                        lsn = l;
                        Port = p;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (p == start && i == 0) log("[桥接] " + p + " 绑定失败：" + ex.Message);
                        if (i + 1 < tries) System.Threading.Thread.Sleep(100);
                    }
                }
                if (lsn != null) break;
            }
            if (lsn == null)
            {
                log("[桥接] 50191-50195 全被占用，游戏内联机将回退原生");
                return false;
            }

            running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
            log("[桥接] 本地通道 127.0.0.1:" + Port + "（等游戏启动 LANBridge.exe）");
            return true;
        }

        public void Stop()
        {
            running = false;
            try { if (lsn != null) lsn.Stop(); } catch { }
            lsn = null;
            CloseSession();
        }

        void AcceptLoop()
        {
            while (running)
            {
                Socket c;
                try { c = lsn.AcceptSocket(); }
                catch { break; }
                // 只保留最新的一条会话（游戏重进局域网会重连）
                CloseSession();
                session = c;
                try
                {
                    c.NoDelay = true;
                    stream = new NetworkStream(c, true);
                }
                catch { CloseSession(); continue; }

                readThread = new Thread(ReadLoop);
                readThread.IsBackground = true;
                readThread.Start();
            }
        }

        void CloseSession()
        {
            Socket s = session;
            session = null;
            stream = null;
            if (s != null) { try { s.Close(); } catch { } }
        }

        void ReadLoop()
        {
            Socket s = session;
            NetworkStream ns = stream;
            if (s == null || ns == null) return;
            bool handshaked = false;
            int fill = 0;
            try
            {
                while (running)
                {
                    int n = ns.Read(rx, 0, rx.Length);
                    if (n <= 0) break;
                    for (int k = 0; k < n; k++)
                    {
                        byte b = rx[k];
                        if (b == 10)
                        {
                            string line = Encoding.UTF8.GetString(rxRaw, 0, fill).TrimEnd('\r');
                            fill = 0;
                            if (line.Length == 0) continue;
                            if (!handshaked)
                            {
                                // 自检连接：助手自己拉起桥接验证「程序能跑 + 端口能连」，不算真游戏
                            if (line.Trim() == "VSLAN-SELFTEST/1")
                            {
                                log("[桥接] 自检通过（桥接程序可运行、端口可达）");
                                SelfTestPassed = true;
                                goto done;
                            }
                            if (line.Trim() != P.BridgeHelloLine) { log("[桥接] 握手内容不对，断开"); goto done; }
                                handshaked = true;
                                log("[桥接] LANBridge.exe 已接入");
                                Action cc = Connected;
                                if (cc != null) cc();
                                continue;
                            }
                            Action<string> h = Line;
                            if (h != null) h(line);
                            if (!running) break;
                        }
                        else
                        {
                            if (fill >= rxRaw.Length)
                            {
                                log("[桥接] 单行过长，断开");
                                goto done;
                            }
                            rxRaw[fill++] = b;
                        }
                    }
                }
            }
            catch { }
            done:
            if (ReferenceEquals(s, session)) CloseSession();
            if (handshaked)
            {
                log("[桥接] LANBridge.exe 已断开");
                Action dc = Disconnected;
                if (dc != null) dc();
            }
        }

        /// <summary>给游戏发一行（自动加 LF）</summary>
        public bool Send(string line)
        {
            NetworkStream ns = stream;
            if (ns == null) return false;
            try
            {
                byte[] b = Encoding.UTF8.GetBytes(line + "\n");
                lock (writeLock)
                {
                    ns.Write(b, 0, b.Length);
                    ns.Flush();
                }
                return true;
            }
            catch (Exception e)
            {
                log("[桥接] 写入失败：" + e.Message);
                return false;
            }
        }
    }
}
