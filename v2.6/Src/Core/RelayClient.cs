using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace VsLan
{
    /// <summary>
    /// 云节点客户端：注册/心跳/配对/房间查询/连接级收发。
    /// 不懂游戏，只负责把字节送到对端助手。
    /// </summary>
    internal class RelayClient
    {
        readonly object sendLock = new object();
        Socket sock;
        IPEndPoint nodeEp;
        Thread rxThread, tickThread;
        volatile bool running;
        int seq;

        // ---- 传输质量统计（对端方向）----
        long rxPkts, lostPkts, dupPkts, oooPkts;
        long lastPeerSeq = -1;
        DateTime lastPeerSeqAt = DateTime.MinValue;
        string peerSeqCode = "";
        static readonly object seqSync = new object();

        public long RxPackets { get { return Interlocked.Read(ref rxPkts); } }
        public long LostPackets { get { return Interlocked.Read(ref lostPkts); } }
        public long DupPackets { get { return Interlocked.Read(ref dupPkts); } }

        /// <summary>一次性取回统计，并把基线重置（用于「这局打完了，报一下」）</summary>
        public string TakeTransportStats()
        {
            lock (seqSync)
            {
                string s = "收包 " + rxPkts + " 丢失 " + lostPkts + " 重复 " + dupPkts + " 乱序 " + oooPkts;
                rxPkts = lostPkts = dupPkts = oooPkts = 0;
                lastPeerSeq = -1;
                return s;
            }
        }

        public volatile string MyCode = "";
        public volatile string MyNick = "";
        public event Action<string> CodeAssigned;

        public volatile bool Registered;
        public volatile bool Paired;
        public volatile string PeerCode = "";
        public volatile string PeerNick = "";
        public volatile int NodeRtt = -1;
        public volatile int PeerRtt = -1;
        public volatile string LastError = "";
        public volatile string NodeHost = "";
        public volatile int NodePort;
        public long BytesOut, BytesIn;

        DateTime peerPingAt = DateTime.MinValue;
        DateTime nodePingAt = DateTime.MinValue;
        DateTime lastRx = DateTime.MinValue;
        DateTime lastBeat = DateTime.MinValue;

        public event Action<string> Log;
        public event Action Changed;
        public event Action<string, string> PairRequest;        // 别人要和我配对：代号, 昵称
        public event Action<string, string> PairFailed;         // 配对失败：原因码, 代号
        public event Action<int, int, byte[], int, int> RoomSaid;   // reqId, flags, buf, off, len
        public event Action<int> RoomAsked;                     // 对端来问房间：reqId
        public event Action<string> NodePlanFromPeer;            // 对端发来的节点测速表
        public event Action PairedNow;                           // 刚刚配对成功（用于触发选路）

        /// <summary>把本机测到的各节点延迟发给对端（host:port=rtt，分号分隔）</summary>
        public void SendNodePlan(string plan)
        {
            byte[] b = Encoding.UTF8.GetBytes(plan == null ? "" : plan);
            SendRaw(P.NodePlan, b, b.Length);
        }
        public event Action<int, int> ConnRequested;            // handle, 游戏端口
        public event Action<int> ConnAcked;
        public event Action<int> ConnRejected;
        public event Action<int> ConnClosedFromPeer;
        public event Action<int, byte[], int, int> TcpFromPeer;    // handle, buf, off, len
        public event Action<int, int> TcpAcked;                    // handle, seq
        public event Action<int, byte[], int, int> UdpFromPeer;
        public event Action<int> EmojiFromPeer;

        void log(string s) { Action<string> h = Log; if (h != null) h(s); }
        void bump() { Action h = Changed; if (h != null) h(); }

        public bool Running { get { return running; } }
        public bool Connected { get { return Registered && (DateTime.Now - lastRx).TotalSeconds < 25; } }

        // ------------------------------------------------------------------
        public bool Start(string host, int port, string myCode, string myNick)
        {
            Stop();
            NodeHost = host; NodePort = port;
            MyCode = myCode;
            MyNick = myNick;
            IPAddress ip = Resolve(host);
            if (ip == null) { LastError = "节点域名解析失败：" + host; log(LastError); return false; }
            nodeEp = new IPEndPoint(ip, port);
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.ReceiveBufferSize = 1 << 20;
                sock.SendBufferSize = 1 << 20;
                sock.Connect(nodeEp);
                sock.ReceiveTimeout = 300;
            }
            catch (Exception e)
            {
                LastError = "连接节点失败：" + e.Message;
                log(LastError);
                return false;
            }

            running = true;
            lastRx = DateTime.Now;
            Log2("已连接节点 " + host + ":" + port + " (" + ip + ")");
            rxThread = new Thread(RxLoop); rxThread.IsBackground = true; rxThread.Start();
            tickThread = new Thread(TickLoop); tickThread.IsBackground = true; tickThread.Start();
            SendRegister(myNick);
            return true;
        }

        void Log2(string s) { log(s); }

        public void Stop()
        {
            if (running) { try { SendRaw(P.Bye, new byte[0], 0); } catch { } }
            running = false;
            Registered = false;
            Paired = false;
            PeerCode = ""; PeerNick = "";
            try { if (sock != null) sock.Close(); } catch { }
            sock = null;
            bump();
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

        // ------------------------------------------------------------------
        void SendRaw(byte type, byte[] payload, int len)
        {
            byte[] pkt = P.Build(type, MyCode, (uint)Interlocked.Increment(ref seq), payload, len);
            Socket s = sock;
            if (s == null) return;
            try
            {
                lock (sendLock) { s.Send(pkt); }
                Interlocked.Add(ref BytesOut, len);
            }
            catch { }
        }

        /// <summary>昵称 + 机器指纹，服务端用它区分「同一台机器换端口」和「别人冒用代号」</summary>
        byte[] AuthPayload(string nick)
        {
            string n = (nick == null ? "" : nick.Replace("|", "")).Trim();
            return P.Utf8(n + "|" + Profile.Token);
        }

        public void SendRegister(string nick)
        {
            byte[] b = AuthPayload(nick);
            SendRaw(P.Register, b, b.Length);
        }

        public void SendHello(string nick)
        {
            byte[] b = AuthPayload(nick);
            SendRaw(P.Hello, b, b.Length);
        }

        // ---- 配对 ----
        public void Pair(string peerCode)
        {
            if (!Registered) SendRegister(MyNick);
            byte[] b = Encoding.ASCII.GetBytes(P.Fix8(peerCode));
            SendRaw(P.Pair, b, 8);
            Log2("请求与 " + peerCode + " 配对，等对方确认");
        }

        public void PairAccept(string fromCode)
        {
            byte[] b = Encoding.ASCII.GetBytes(P.Fix8(fromCode));
            SendRaw(P.PairOk, b, 8);
            Log2("已同意 " + fromCode + " 的配对请求");
        }

        public void PairReject(string fromCode)
        {
            byte[] b = Encoding.ASCII.GetBytes(P.Fix8(fromCode));
            SendRaw(P.PairNo, b, 8);
            Log2("已拒绝 " + fromCode + " 的配对请求");
        }

        public void Unpair()
        {
            SendRaw(P.Unpair, new byte[0], 0);
            Paired = false;
            PeerCode = ""; PeerNick = "";
            PeerRtt = -1;
            bump();
        }


        // ---- 房间发现 ----
        public void RoomAsk(int reqId)
        {
            SendRaw(P.RoomAsk, new byte[] { (byte)reqId }, 1);
        }

        public void RoomSay(int reqId, bool available, byte[] payload, int len)
        {
            if (len < 0) len = 0;
            byte[] b = new byte[2 + len];
            b[0] = (byte)reqId;
            b[1] = (byte)(available ? P.RoomFlagAvailable : 0);
            if (len > 0) Array.Copy(payload, 0, b, 2, len);
            SendRaw(P.RoomSay, b, b.Length);
        }

        // ---- 连接层 ----
        public void ConnReq(int handle, int port)
        {
            byte[] b = new byte[3];
            b[0] = (byte)handle;
            b[1] = (byte)(port >> 8);
            b[2] = (byte)port;
            SendRaw(P.ConnReq, b, 3);
        }

        public void ConnAck(int handle) { SendRaw(P.ConnAck, new byte[] { (byte)handle }, 1); }
        public void ConnReject(int handle) { SendRaw(P.ConnReject, new byte[] { (byte)handle }, 1); }
        public void ConnClose(int handle) { SendRaw(P.ConnClose, new byte[] { (byte)handle }, 1); }

        public void SendTcp(int handle, byte[] data, int len)
        {
            if (len <= 0) return;
            byte[] b = new byte[1 + len];
            b[0] = (byte)handle;
            Array.Copy(data, 0, b, 1, len);
            SendRaw(P.TcpData, b, b.Length);
        }

        /// <summary>可靠传输确认：[handle][seq(4)]</summary>
        public void SendTcpAck(int handle, int seq)
        {
            byte[] b = new byte[] { (byte)handle, (byte)(seq >> 24), (byte)(seq >> 16),
                                    (byte)(seq >> 8), (byte)seq };
            SendRaw(P.TcpAck, b, b.Length);
        }

        public void SendUdp(int handle, byte[] data, int len)
        {
            if (len <= 0) return;
            byte[] b = new byte[1 + len];
            b[0] = (byte)handle;
            Array.Copy(data, 0, b, 1, len);
            SendRaw(P.UdpData, b, b.Length);
        }

        public void SendEmoji(int idx) { SendRaw(P.Emoji, new byte[] { (byte)idx }, 1); }

        // ------------------------------------------------------------------
        void RxLoop()
        {
            byte[] buf = new byte[P.MaxPayload + 64];
            while (running)
            {
                int n;
                try { n = sock.Receive(buf); }
                catch (SocketException e)
                {
                    if (!running) break;
                    if (e.SocketErrorCode == SocketError.ConnectionReset) { Thread.Sleep(200); continue; }
                    Thread.Sleep(50); continue;
                }
                catch { break; }
                if (n < P.Header) continue;
                lastRx = DateTime.Now;
                Interlocked.Add(ref BytesIn, n - P.Header);
                try { Handle(buf[0], buf, n - P.Header); } catch { }
            }
        }

        /// <summary>
        /// 统计对端发来的包序号：节点原样转发 seq，所以这里能直接看出
        /// 我们的叠加网络在对局期间有没有丢包、重复或乱序。
        /// </summary>
        void CountPeerSeq(byte[] buf, int n)
        {
            try
            {
                if (n < P.Header) return;
                string code = P.Code(buf, 0);
                if (PeerCode.Length == 0 || code != PeerCode) return;   // 只统计对端方向
                long seqv = P.Seq(buf, 0);
                lock (seqSync)
                {
                    if (peerSeqCode != code) { peerSeqCode = code; lastPeerSeq = -1; oooPkts = 0; }
                    Interlocked.Increment(ref rxPkts);
                    if (lastPeerSeq < 0) { lastPeerSeq = seqv; return; }
                    if (seqv == lastPeerSeq + 1) { lastPeerSeq = seqv; return; }
                    if (seqv > lastPeerSeq + 1)
                    {
                        Interlocked.Add(ref lostPkts, seqv - lastPeerSeq - 1);
                        lastPeerSeq = seqv;
                        return;
                    }
                    Interlocked.Increment(ref dupPkts);
                    Interlocked.Increment(ref oooPkts);
                }
            }
            catch { }
        }

        void Handle(byte type, byte[] buf, int len)
        {
            switch (type)
            {
                case P.RegAck:
                {
                    string s = P.Str(buf, P.Header, len);
                    if (s.StartsWith("NEW|"))
                    {
                        string nc = s.Substring(4).Trim();
                        if (P.ValidCode(nc))
                        {
                            MyCode = nc;
                            Log2("代号冲突，服务器分配新代号 " + nc);
                            Action<string> ca = CodeAssigned;
                            if (ca != null) ca(nc);
                            SendRegister(MyNick);
                        }
                    }
                    else
                    {
                        Registered = true;
                        bump();
                    }
                    break;
                }
                case P.Paired:
                {
                    string s = P.Str(buf, P.Header, len);
                    int bar = s.IndexOf('|');
                    string pc = bar > 0 ? s.Substring(0, bar).Trim() : s.Trim();
                    string pn = bar > 0 ? s.Substring(bar + 1).Trim() : "玩家";
                    if (pn.Length == 0) pn = "玩家";
                    if (Paired && PeerCode == pc && PeerNick == pn) break;
                    PeerCode = pc;
                    PeerNick = pn;
                    Paired = true;
                    PeerRtt = -1;
                    Log2("配对成功：对方 " + PeerNick + "（" + pc + "）");
                    Action pnEv = PairedNow;
                    if (pnEv != null) pnEv();
                    bump();
                    break;
                }
                case P.PeerOff:
                {
                    string s = P.Str(buf, P.Header, len);
                    string reason = s;
                    string code = "";
                    int bar = s.IndexOf('|');
                    if (bar > 0) { reason = s.Substring(0, bar); code = s.Substring(bar + 1); }
                    Paired = false;
                    PeerCode = ""; PeerNick = "";
                    string text = DescribeFailure(reason);
                    LastError = text;
                    Log2(text);
                    Action<string, string> h = PairFailed;
                    if (h != null) h(reason, code);
                    bump();
                    break;
                }
                case P.PeerGone:
                    if (Paired)
                    {
                        Log2("对端已断开（" + PeerCode + "）");
                        Paired = false;
                        PeerCode = ""; PeerNick = ""; PeerRtt = -1;
                        bump();
                    }
                    break;
                case P.PairReq:
                {
                    string s = P.Str(buf, P.Header, len);
                    int bar = s.IndexOf('|');
                    string pc = bar > 0 ? s.Substring(0, bar).Trim() : s.Trim();
                    string pn = bar > 0 ? s.Substring(bar + 1).Trim() : "玩家";
                    Log2("收到配对请求：" + pn + "（" + pc + "）");
                    Action<string, string> h = PairRequest;
                    if (h != null) h(pc, pn);
                    break;
                }
                case P.RoomAsk:
                    if (len >= 1)
                    {
                        Action<int> h = RoomAsked;
                        if (h != null) h(buf[P.Header]);
                    }
                    break;
                case P.NodePlan:
                {
                    string sp = P.Str(buf, P.Header, len);
                    Action<string> np = NodePlanFromPeer;
                    if (np != null) np(sp);
                    break;
                }
                case P.RoomSay:
                    if (len >= 2)
                    {
                        Action<int, int, byte[], int, int> h = RoomSaid;
                        if (h != null) h(buf[P.Header], buf[P.Header + 1], buf, P.Header + 2, len - 2);
                    }
                    break;
                case P.ConnReq:
                    if (len >= 3)
                    {
                        int port = (buf[P.Header + 1] << 8) | buf[P.Header + 2];
                        Action<int, int> h = ConnRequested;
                        if (h != null) h(buf[P.Header], port);
                    }
                    break;
                case P.ConnAck:
                    if (len >= 1)
                    {
                        Action<int> h = ConnAcked;
                        if (h != null) h(buf[P.Header]);
                    }
                    break;
                case P.ConnReject:
                    if (len >= 1)
                    {
                        Action<int> h = ConnRejected;
                        if (h != null) h(buf[P.Header]);
                    }
                    break;
                case P.ConnClose:
                    if (len >= 1)
                    {
                        Action<int> h = ConnClosedFromPeer;
                        if (h != null) h(buf[P.Header]);
                    }
                    break;
                case P.TcpData:
                    if (len >= 1)
                    {
                        Action<int, byte[], int, int> h = TcpFromPeer;
                        if (h != null) h(buf[P.Header], buf, P.Header + 1, len - 1);
                    }
                    break;
                case P.TcpAck:
                {
                    if (len < 5) break;
                    int h = buf[P.Header];
                    int sq = (buf[P.Header + 1] << 24) | (buf[P.Header + 2] << 16) |
                             (buf[P.Header + 3] << 8) | buf[P.Header + 4];
                    Action<int, int> ta = TcpAcked;
                    if (ta != null) ta(h, sq);
                    break;
                }
                case P.UdpData:
                    if (len >= 1)
                    {
                        Action<int, byte[], int, int> h = UdpFromPeer;
                        if (h != null) h(buf[P.Header], buf, P.Header + 1, len - 1);
                    }
                    break;
                case P.Emoji:
                    if (len >= 1)
                    {
                        Action<int> h = EmojiFromPeer;
                        if (h != null) h(buf[P.Header]);
                    }
                    break;
                case P.PeerPing:
                    SendRaw(P.PeerPong, new byte[0], 0);
                    break;
                case P.PeerPong:
                    if (peerPingAt != DateTime.MinValue)
                    {
                        int ms = (int)(DateTime.Now - peerPingAt).TotalMilliseconds;
                        if (ms >= 0 && ms < 5000) { PeerRtt = ms; bump(); }
                    }
                    break;
                case P.Pong:
                    if (nodePingAt != DateTime.MinValue)
                    {
                        int ms = (int)(DateTime.Now - nodePingAt).TotalMilliseconds;
                        if (ms >= 0 && ms < 5000) { NodeRtt = ms; bump(); }
                    }
                    break;
            }
        }

        /// <summary>把服务端给的原因码翻成人话</summary>
        public static string DescribeFailure(string reason)
        {
            switch ((reason ?? "").Trim().ToUpperInvariant())
            {
                case "OFFLINE": return "对方不在线（让对方先打开助手）";
                case "REFUSED": return "对方拒绝了配对请求";
                case "TIMEOUT": return "对方没有回应（可能没看到弹窗）";
                case "BUSY": return "对方正在和别人联机";
                case "SELF": return "不能和自己配对";
                case "BAD": return "代号格式不对";
                default: return "配对未成功：" + reason;
            }
        }

        void TickLoop()
        {
            while (running)
            {
                Thread.Sleep(1000);
                if (!running) break;
                try
                {
                    DateTime now = DateTime.Now;
                    if ((now - lastBeat).TotalMilliseconds >= 3000)
                    {
                        lastBeat = now;
                        SendHello(MyNick);
                        if (!Registered) SendRegister(MyNick);
                    }
                    if (Paired && (now - peerPingAt).TotalMilliseconds >= 2000)
                    {
                        peerPingAt = now;
                        SendRaw(P.PeerPing, new byte[0], 0);
                    }
                    if ((now - nodePingAt).TotalMilliseconds >= 8000)
                    {
                        nodePingAt = now;
                        SendRaw(P.Ping, new byte[0], 0);
                    }
                    if (Paired && (now - lastRx).TotalSeconds > 12 && PeerRtt > 0)
                    {
                        PeerRtt = -1;
                        bump();
                    }
                }
                catch { }
            }
        }

        /// <summary>把本机登记到节点池</summary>
        public void AddNode(string name, string host, int port)
        {
            byte[] b = P.Utf8(name + "|" + host + ":" + port);
            SendRaw(P.NodeAdd, b, b.Length);
        }
    }
}
