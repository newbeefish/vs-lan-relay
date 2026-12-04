using System;
using System.Collections.Generic;
using System.Text;

namespace VsLan
{
    /// <summary>
    /// 协议 2 状态机：把游戏通过 LANBridge.exe 交来的 search/listen/connect/tcp/udp
    /// 翻译成云节点上的房间查询与连接级转发，再把对端的数据交回游戏。
    ///
    /// 游戏只看 `peer` 这个不透明标识，不需要任何伪造 IP 或本地端口占用。
    /// </summary>
    internal class GameProtocol
    {
        BridgeServer bridge;
        RelayClient relay;              // 控制面：注册/配对/在线状态，常驻主服
        RelayClient dataRelay;          // 数据面：只负责游戏 tcp/udp/连接层，走选出来的最优节点
        volatile bool useData;          // 数据面就绪后才切过去
        readonly object sync = new object();

        /// <summary>数据面当前实际使用的客户端（没切就还是控制面）</summary>
        RelayClient Plane { get { return (useData && dataRelay != null && dataRelay.Paired) ? dataRelay : relay; } }

        public event Action<string> Log;
        public event Action UiChanged;

        // ---- 对 UI 暴露的游戏状态 ----
        public volatile bool BridgeReady;       // 已发 ready 并收到 hello

        public volatile string Session = "";
        public volatile string GameVersion = "";
        public volatile string Phase = "";
        public volatile string Role = "";

        // 谁是 2P（右边）：最后一次"搜房间"的那一方是 2P，建房/被连的是 1P。
        // 名字不再显示，但表情气泡要分左右，所以需要这个判定。
        public volatile bool AmPlayer2 = false;
        DateTime lastSearchAt = DateTime.MinValue;
        DateTime lastHostAt = DateTime.MinValue;
        public volatile string RoomName = "";
        public volatile int PlayerCount = 0;
        public volatile bool Transport = false;
        public volatile string Listener = "";
        public volatile int ConnCount = 0;

        byte[] hostPayload;                     // listen 时游戏给的房间回复
        volatile bool advertAvailable;
        int nextHandle = 1;

        class Conn
        {
            public int Handle;
            public string Id = "";
            public bool Connected;
            public bool Host;

            // ---- 可靠传输（TCP 字节流必须不丢、不重、保序）----
            public int TxSeq;                                  // 下一个要发的序号
            public readonly Dictionary<int, byte[]> TxBuf = new Dictionary<int, byte[]>();   // 未确认的分片
            public readonly Dictionary<int, DateTime> TxAt = new Dictionary<int, DateTime>();
            public int RxNext;                                 // 期望收到的下一个序号
            public readonly SortedDictionary<int, byte[]> RxBuf = new SortedDictionary<int, byte[]>();
            public int TxUdpSeq;                               // UDP 发送序号
            public int RxUdpSeq = -1;                          // UDP 去重用（接收）
        }

        readonly Dictionary<int, Conn> byHandle = new Dictionary<int, Conn>();
        readonly Dictionary<string, Conn> byId = new Dictionary<string, Conn>();

        class Search
        {
            public int Query;
            public string Address = "";
            public DateTime At;
        }

        readonly Dictionary<int, Search> searches = new Dictionary<int, Search>();

        void log(string s) { Action<string> h = Log; if (h != null) h(s); Profile.Log("[游戏] " + s); }
        void ui() { Action h = UiChanged; if (h != null) h(); }

        // ==================================================================
        public void Attach(BridgeServer b, RelayClient r)
        {
            bridge = b;
            relay = r;

            bridge.Log += log;
            bridge.Connected += OnBridgeConnected;
            bridge.Disconnected += OnBridgeDisconnected;
            bridge.Line += OnLine;

            relay.RoomSaid += OnRoomSaid;
            relay.RoomAsked += AnswerRoomAsk;
            relay.ConnRequested += OnConnRequested;
            relay.ConnAcked += OnConnAcked;
            relay.ConnRejected += OnConnRejected;
            relay.ConnClosedFromPeer += OnConnClosedFromPeer;
            relay.TcpFromPeer += OnTcpFromPeer;
            relay.UdpFromPeer += OnUdpFromPeer;
            relay.TcpAcked += OnTcpAck;
            relay.Changed += ui;

            // 可靠传输的重传线程
            System.Threading.Thread rt = new System.Threading.Thread(RetransmitLoop);
            rt.IsBackground = true;
            rt.Start();
        }

        // ==================================================================
        //  游戏侧消息
        // ==================================================================
        void OnBridgeConnected()
        {
            lock (sync)
            {
                byHandle.Clear();
                byId.Clear();
                searches.Clear();
                rawLogged = 0;
                hostPayload = null;
                advertAvailable = false;
                Listener = "";
                BridgeReady = false;
                Session = "";
                Phase = "";
                Role = "";
                RoomName = "";
                PlayerCount = 0;
                Transport = false;
                ConnCount = 0;
            }
            // 握手：严格按《LANBridge 接口说明》第 34-38 行，只发这一条，不填充、不重发
            SendToGame(ReadyLine);
            log("已向游戏声明协议 2（discovery, transport, state, commands）");
            // 3 秒还没收到 hello 就给个明确提示，别让人对着「握手…」猜
            try
            {
                System.Threading.Timer w = null;
                w = new System.Threading.Timer(delegate (object _)
                {
                    try
                    {
                        w.Dispose();
                        if (!BridgeReady) log("[游戏] 3 秒内没收到 hello：游戏侧可能没把命令写进管道。" +
                                              "如果联机时房间搜不到/连不上，看一眼 游戏目录\\assets\\bridge\\LANBridge.log");
                    }
                    catch { }
                }, null, 3000, System.Threading.Timeout.Infinite);
            }
            catch { }
            Transport = true;
            ui();
        }

        /// <summary>文档第 37 行原文，逐字节不差</summary>
        const string ReadyLine = "{\"type\":\"ready\",\"protocol\":2,\"capabilities\":[\"discovery\",\"transport\",\"state\",\"commands\"]}";

        /// <summary>发给游戏一行，并把原文记进日志（只记前 40 条，避免刷屏）</summary>
        /// <summary>把这一局的传输质量写进日志：丢包/重复为 0 说明叠加网络没问题，分歧在游戏逻辑</summary>
        void ReportTransportStats(string why)
        {
            try
            {
                if (relay == null) return;
                if (relay.RxPackets == 0) return;
                log("[传输] " + why + "，本局对端方向：" + relay.TakeTransportStats());
            }
            catch { }
        }

        void SendToGame(string line)
        {
            bridge.Send(line);
            if (sendLogged < 40)
            {
                sendLogged++;
                log("[游戏] → " + Short(line));
            }
        }

        int sendLogged = 0;

        void OnBridgeDisconnected()
        {
            ReportTransportStats("游戏退出");
            lock (sync)
            {
                foreach (KeyValuePair<int, Conn> kv in byHandle)
                    try { relay.ConnClose(kv.Key); } catch { }
                byHandle.Clear();
                byId.Clear();
                searches.Clear();
                rawLogged = 0;
                hostPayload = null;
                Listener = "";
                ConnCount = 0;
            }
            BridgeReady = false;
            Phase = "outside";
            ui();
        }

        int rawLogged = 0;

        void OnLine(string line)
        {

            // 排障：把前若干条原始消息记下来，握手卡住时能看出游戏到底发了什么
            if (rawLogged < 30)
            {
                rawLogged++;
                log("[游戏] ← " + Short(line));
            }
            Dictionary<string, object> m;
            try { m = Json.Parse(line); }
            catch (Exception e) { log("看不懂的消息：" + e.Message + " / " + Short(line)); return; }

            string type = Json.Str(m, "type");
            if (type.Length == 0) return;

            try
            {
                switch (type)
                {
                    case "hello": OnHello(m); break;
                    case "search": OnSearch(m); break;
                    case "cancel_search": OnCancelSearch(m); break;
                    case "listen": OnListen(m); break;
                    case "advertise": OnAdvertise(m); break;
                    case "unlisten": OnUnlisten(m); break;
                    case "connect": OnConnect(m); break;
                    case "close": OnClose(m); break;
                    case "tcp": OnTcp(m); break;
                    case "udp": OnUdp(m); break;
                    case "state": OnState(m); break;
                    case "stop":
                        log("游戏要求退出");
                        OnBridgeDisconnected();
                        break;
                    case "fatal":
                        log("游戏报告助手致命错误");
                        break;
                    case "result":
                        break;   // 我们没声明 commands，正常不会来
                    default:
                        log("忽略未知消息 " + type);
                        break;
                }
            }
            catch (Exception e) { log("处理 " + type + " 出错：" + e.Message); }
        }

        static string Short(string s)
        {
            if (s == null) return "";
            return s.Length <= 120 ? s : s.Substring(0, 120) + "…";
        }

        void OnHello(Dictionary<string, object> m)
        {
            Session = Json.Str(m, "session");
            GameVersion = Json.Str(m, "gameVersion");
            BridgeReady = true;
            log("游戏已握手：版本 " + GameVersion + " 会话 " + Short(Session));
            ui();
        }

        /// <summary>按「最后一次操作」判定谁是 2P：搜房间 = 2P（右），建房 = 1P（左）</summary>
        void updatePlayer2()
        {
            bool am2 = lastSearchAt > lastHostAt;
            if (am2 != AmPlayer2)
            {
                AmPlayer2 = am2;
                Action u = UiChanged;
                if (u != null) u();
            }
        }

        void OnSearch(Dictionary<string, object> m)
        {
            lastSearchAt = DateTime.Now; updatePlayer2();
            int query = Json.Int(m, "query", 0);
            string address = Json.Str(m, "address");
            byte[] payload = B64(Json.Str(m, "payload"));
            if (payload == null || payload.Length == 0) { log("搜索包是空的，忽略"); return; }

            int key = query & 0xFF;
            lock (sync)
            {
                searches[key] = new Search { Query = query, Address = address, At = DateTime.Now };
            }
            if (!relay.Paired)
            {
                log("搜房间 query=" + query + "，但还没配对，游戏会看到空列表");
                return;
            }
            relay.RoomAsk(key);
            log("搜房间 query=" + query + (address.Length > 0 ? " 指定IP " + address : "") + " → 问对端");
        }

        void OnCancelSearch(Dictionary<string, object> m)
        {
            int key = Json.Int(m, "query", 0) & 0xFF;
            lock (sync) { searches.Remove(key); }
        }

        void OnListen(Dictionary<string, object> m)
        {
            lastHostAt = DateTime.Now; updatePlayer2();
            string id = Json.Str(m, "listener");
            byte[] hp = B64(Json.Str(m, "hostPayload"));
            if (hp == null || hp.Length == 0) { log("listen 缺少 hostPayload，报告失败"); SendListenError(id); return; }
            lock (sync)
            {
                Listener = id;
                hostPayload = hp;
                advertAvailable = true;
            }
            log("开始监听房间 " + id + "（房间包 " + hp.Length + " 字节），可被发现");
            ui();
        }

        void OnAdvertise(Dictionary<string, object> m)
        {
            bool av = Json.Bool(m, "available", false);
            lock (sync) { advertAvailable = av; }
            log("房间可发现 = " + av);
            ui();
        }

        void OnUnlisten(Dictionary<string, object> m)
        {
            lock (sync)
            {
                Listener = "";
                hostPayload = null;
                advertAvailable = false;
                CloseAllLocked();
            }
            log("停止监听房间");
            ui();
        }

        void OnConnect(Dictionary<string, object> m)
        {
            string id = Json.Str(m, "connection");
            string peer = Json.Str(m, "peer");
            string address = Json.Str(m, "address");
            int tcpPort = Json.Int(m, "tcpPort", P.GameUdpPort);
            if (id.Length == 0 || id.Length > 128) { log("connect 标识不合法"); return; }

            if (!relay.Paired)
            {
                log("游戏要连 " + peer + "，但助手还没配对");
                SendConnectError(id);
                return;
            }
            if (peer.Length > 0 && peer != relay.PeerCode)
            {
                log("游戏要连 " + peer + "，但当前配对的是 " + relay.PeerCode);
                SendConnectError(id);
                return;
            }

            int handle;
            lock (sync)
            {
                if (byId.ContainsKey(id)) { log("重复的 connect 标识 " + id + "，忽略"); return; }
                handle = AllocHandleLocked();
                Conn c = new Conn();
                c.Handle = handle; c.Id = id; c.Host = false; c.Connected = false;
                byHandle[handle] = c;
                byId[id] = c;
                ConnCount = byHandle.Count;
            }
            log("向对端申请连接 " + id + " → handle " + handle +
                (address.Length > 0 ? ("（游戏给的地址 " + address + " 不用，走中转）") : ""));
            relay.ConnReq(handle, tcpPort);
            ui();
        }

        void OnClose(Dictionary<string, object> m)
        {
            string id = Json.Str(m, "connection");
            Conn c = null;
            lock (sync)
            {
                if (byId.TryGetValue(id, out c))
                {
                    byId.Remove(id);
                    byHandle.Remove(c.Handle);
                    ConnCount = byHandle.Count;
                }
            }
            if (c == null) return;
            relay.ConnClose(c.Handle);
            log("游戏关闭连接 " + id);
            ui();
        }

        void OnTcp(Dictionary<string, object> m)
        {
            string id = Json.Str(m, "connection");
            byte[] data = B64(Json.Str(m, "payload"));
            if (data == null || data.Length == 0) return;
            Conn c;
            lock (sync) { byId.TryGetValue(id, out c); }
            if (c == null || !relay.Paired) return;
            for (int off = 0; off < data.Length; off += P.TcpChunk)
            {
                int n = Math.Min(P.TcpChunk, data.Length - off);
                byte[] part = new byte[n];
                Array.Copy(data, off, part, 0, n);
                SendTcpReliable(c, part);
            }
        }

        /// <summary>可靠发送：序号 + 存一份等确认，超时重传（最多 8 次）</summary>
        void SendTcpReliable(Conn c, byte[] data)
        {
            int seq;
            lock (sync)
            {
                seq = c.TxSeq++;
                c.TxBuf[seq] = data;
                c.TxAt[seq] = DateTime.Now;
                if (c.TxBuf.Count > 4096)      // 对端长时间不确认，主动放弃最老的
                {
                    int oldest = int.MaxValue;
                    foreach (int k in c.TxBuf.Keys) if (k < oldest) oldest = k;
                    c.TxBuf.Remove(oldest);
                    c.TxAt.Remove(oldest);
                }
            }
            Plane.SendTcp(c.Handle, BuildTcpFrame(seq, data), data.Length + 5);
        }

        static byte[] BuildTcpFrame(int seq, byte[] data)
        {
            byte[] f = new byte[data.Length + 5];
            f[0] = 0;   // 占位：handle 由 relay.SendTcp 填
            f[1] = (byte)(seq >> 24); f[2] = (byte)(seq >> 16);
            f[3] = (byte)(seq >> 8);  f[4] = (byte)seq;
            Array.Copy(data, 0, f, 5, data.Length);
            return f;
        }

        /// <summary>收到对端确认，删掉重传缓冲</summary>
        void OnTcpAck(int handle, int seq)
        {
            Conn c;
            lock (sync) { byHandle.TryGetValue(handle, out c); }
            if (c == null) return;
            lock (sync) { c.TxBuf.Remove(seq); c.TxAt.Remove(seq); }
        }

        /// <summary>重传定时器：每 120ms 扫一次，超过 250ms 没确认就重发</summary>
        void RetransmitLoop()
        {
            while (true)
            {
                System.Threading.Thread.Sleep(120);
                if (!relay.Paired) continue;
                List<KeyValuePair<Conn, int>> todo = new List<KeyValuePair<Conn, int>>();
                lock (sync)
                {
                    foreach (Conn c in byHandle.Values)
                    {
                        foreach (KeyValuePair<int, DateTime> kv in c.TxAt)
                            if ((DateTime.Now - kv.Value).TotalMilliseconds > 250)
                                todo.Add(new KeyValuePair<Conn, int>(c, kv.Key));
                    }
                }
                foreach (KeyValuePair<Conn, int> item in todo)
                {
                    byte[] data;
                    lock (sync)
                    {
                        if (!item.Key.TxBuf.TryGetValue(item.Value, out data)) continue;
                        item.Key.TxAt[item.Value] = DateTime.Now;
                    }
                    Plane.SendTcp(item.Key.Handle, BuildTcpFrame(item.Value, data), data.Length + 5);
                }
            }
        }

        void OnUdp(Dictionary<string, object> m)
        {
            string id = Json.Str(m, "connection");
            byte[] data = B64(Json.Str(m, "payload"));
            if (data == null || data.Length == 0) return;
            Conn c;
            lock (sync) { byId.TryGetValue(id, out c); }
            if (c == null || !relay.Paired) return;
            if (data.Length > P.MaxPayload) { log("UDP 包过大（" + data.Length + "），丢弃"); return; }

            // 对战 UDP：加 2 字节序号并发两遍，对端按序号去重。
            // 单发一旦丢包就是"少一帧输入"，是跨公网不同步的常见来源；
            // 对战包只有几十~几百字节，重复一份的开销可以忽略。
            int seq;
            lock (sync) { seq = (c.TxUdpSeq = (c.TxUdpSeq + 1) & 0xFFFF); }
            byte[] frame = new byte[data.Length + 3];
            frame[0] = 0;
            frame[1] = (byte)(seq >> 8);
            frame[2] = (byte)seq;
            Array.Copy(data, 0, frame, 3, data.Length);
            Plane.SendUdp(c.Handle, frame, frame.Length);
            Plane.SendUdp(c.Handle, frame, frame.Length);
        }

        void OnState(Dictionary<string, object> m)
        {
            Dictionary<string, object> st = Json.Obj(m, "state");
            if (st == null) return;
            Phase = Json.Str(st, "phase");
            Role = Json.Str(st, "role");
            PlayerCount = Json.Int(st, "playerCount", 0);
            string tr = Json.Str(st, "transport");
            if (tr.Length > 0) Transport = tr == "bridge";
            Dictionary<string, object> room = Json.Obj(st, "room");
            RoomName = room != null ? Json.Str(room, "name") : "";
            string reason = Json.Str(m, "reason");
            if (reason != "heartbeat") log("状态：" + Phase + (RoomName.Length > 0 ? "  房间「" + RoomName + "」" : "") +
                                           (PlayerCount > 0 ? "  " + PlayerCount + " 人" : "") +
                                           "  " + (Transport ? "走助手" : "原生线路"));
            ui();
        }

        // ==================================================================
        //  中继侧事件
        // ==================================================================
        void OnRoomSaid(int reqId, int flags, byte[] buf, int off, int len)
        {
            Search s = null;
            byte[] payload = new byte[len];
            if (len > 0) Array.Copy(buf, off, payload, 0, len);


            lock (sync)
            {
                if (searches.TryGetValue(reqId, out s))
                {
                    searches.Remove(reqId);
                    if ((DateTime.Now - s.At).TotalSeconds > 5) s = null;
                }
            }
            if (s == null) return;   // 旧查询，游戏已经不要了
            bool available = (flags & P.RoomFlagAvailable) != 0;
            if (!available || payload.Length == 0)
            {
                log("对端当前没有可加入的房间");
                return;
            }
            SendHost(s.Query, relay.PeerCode, s.Address, P.GameUdpPort, payload);
            log("把对端房间交给游戏（query=" + s.Query + "，" + payload.Length + " 字节）");
        }

        void OnConnRequested(int handle, int port)
        {
            string lid;
            lock (sync)
            {
                if (Listener.Length == 0)
                {
                    relay.ConnReject(handle);
                    log("拒绝连接：当前没有监听房间");
                    return;
                }
                lid = "s-" + handle + "-" + (DateTime.Now.Ticks % 100000).ToString("D5");
                Conn c = new Conn();
                c.Handle = handle; c.Id = lid; c.Host = true; c.Connected = true;
                byHandle[handle] = c;
                byId[lid] = c;
                ConnCount = byHandle.Count;
            }
            // 先告诉游戏有客进来，再回 ACK
            bridge.Send("{\"type\":\"accepted\",\"listener\":" + Json.Q(Listener) +
                        ",\"connection\":" + Json.Q(lid) + ",\"peer\":" + Json.Q(relay.PeerCode) + "}");
            relay.ConnAck(handle);
            log("对端连进来（handle " + handle + "，端口 " + port + "）→ 已通知游戏接受");
            ui();
        }

        void OnConnAcked(int handle)
        {
            Conn c;
            lock (sync) { byHandle.TryGetValue(handle, out c); }
            if (c == null) return;
            if (!c.Connected)
            {
                c.Connected = true;
                bridge.Send("{\"type\":\"connected\",\"connection\":" + Json.Q(c.Id) +
                            ",\"peer\":" + Json.Q(relay.PeerCode) + "}");
                log("连接建立：" + c.Id);
            }
            ui();
        }

        void OnConnRejected(int handle)
        {
            Conn c;
            lock (sync)
            {
                byHandle.TryGetValue(handle, out c);
                if (c != null)
                {
                    byHandle.Remove(handle);
                    byId.Remove(c.Id);
                    ConnCount = byHandle.Count;
                }
            }
            if (c != null) SendConnectError(c.Id);
            log("对端拒绝了连接 " + handle);
            ui();
        }

        void OnConnClosedFromPeer(int handle)
        {
            Conn c;
            lock (sync)
            {
                byHandle.TryGetValue(handle, out c);
                if (c != null)
                {
                    byHandle.Remove(handle);
                    byId.Remove(c.Id);
                    ConnCount = byHandle.Count;
                }
            }
            if (c != null)
            {
                bridge.Send("{\"type\":\"closed\",\"connection\":" + Json.Q(c.Id) + "}");
                log("对端断开 " + c.Id);
            }
            ui();
        }

        void OnTcpFromPeer(int handle, byte[] buf, int off, int len)
        {
            Conn c;
            lock (sync) { byHandle.TryGetValue(handle, out c); }
            if (c == null || len < 5) return;
            EnsureConnected(c);

            int seq = (buf[off + 1] << 24) | (buf[off + 2] << 16) | (buf[off + 3] << 8) | buf[off + 4];
            byte[] payload = new byte[len - 5];
            Array.Copy(buf, off + 5, payload, 0, payload.Length);

            Plane.SendTcpAck(handle, seq);          // 先确认，减少重传

            List<byte[]> deliver = null;
            lock (sync)
            {
                if (seq == c.RxNext)
                {
                    c.RxNext++;
                    deliver = new List<byte[]> { payload };
                    while (c.RxBuf.ContainsKey(c.RxNext))
                    {
                        deliver.Add(c.RxBuf[c.RxNext]);
                        c.RxBuf.Remove(c.RxNext);
                        c.RxNext++;
                    }
                }
                else if (seq > c.RxNext && c.RxBuf.Count < 512)
                {
                    c.RxBuf[seq] = payload;         // 乱序先存着
                    return;
                }
                else return;                        // 重复包，丢掉
            }
            foreach (byte[] part in deliver)
            {
                string b64 = Convert.ToBase64String(part);
                bridge.Send("{\"type\":\"tcp\",\"connection\":" + Json.Q(c.Id) + ",\"payload\":\"" + b64 + "\"}");
            }
        }

        void OnUdpFromPeer(int handle, byte[] buf, int off, int len)
        {
            Conn c;
            lock (sync) { byHandle.TryGetValue(handle, out c); }
            if (c == null || len < 4) return;
            EnsureConnected(c);

            int seq = (buf[off + 1] << 8) | buf[off + 2];
            lock (sync)
            {
                if (seq == c.RxUdpSeq) return;       // 重复包（我们主动发了两份），丢掉
                c.RxUdpSeq = seq;
            }
            string b64 = Convert.ToBase64String(buf, off + 3, len - 3);
            bridge.Send("{\"type\":\"udp\",\"connection\":" + Json.Q(c.Id) + ",\"payload\":\"" + b64 + "\"}");
        }

        /// <summary>数据可能比 ACK 先到，补一条 connected，保证游戏先看到连接建立</summary>
        void EnsureConnected(Conn c)
        {
            if (c.Connected) return;
            c.Connected = true;
            bridge.Send("{\"type\":\"connected\",\"connection\":" + Json.Q(c.Id) +
                        ",\"peer\":" + Json.Q(relay.PeerCode) + "}");
        }

        // ================= 控制面 / 数据面分离 =================

        /// <summary>
        /// 把游戏数据切到指定节点：新开一条连接去那台，注册 + 和数据对端重新配对，
        /// 都成功后才把 tcp/udp 切过去。控制面（主服）的连接完全不动，所以玩家看不到断线。
        /// </summary>
        public void SwitchDataPlane(string host, int port, string peerCode)
        {
            try
            {
                if (dataRelay != null) { try { dataRelay.Stop(); } catch { } dataRelay = null; }
                useData = false;
                RelayClient d = new RelayClient();
                d.Log += delegate (string s) { log("[数据面] " + s); };
                d.TcpFromPeer += OnTcpFromPeer;
                d.UdpFromPeer += OnUdpFromPeer;
                d.TcpAcked += OnTcpAck;
                d.ConnRequested += OnConnRequested;
                d.ConnAcked += OnConnAcked;
                d.ConnRejected += OnConnRejected;
                d.ConnClosedFromPeer += OnConnClosedFromPeer;
                d.PairRequest += delegate (string code, string nick)
                {
                    // 控制面已经配过对，这里直接确认（数据面只做搬运）
                    if (string.Equals(code, peerCode, StringComparison.OrdinalIgnoreCase))
                        d.PairAccept(code);
                };
                d.PairedNow += delegate
                {
                    useData = true;
                    log("[数据面] 已切到 " + host + ":" + port + "（控制面仍在主服）");
                };
                if (!d.Start(host, port, relay.MyCode, relay.MyNick))
                {
                    log("[数据面] 连接失败：" + host + ":" + port + "，游戏数据继续走主服");
                    return;
                }
                dataRelay = d;
                System.Threading.Thread th = new System.Threading.Thread(delegate ()
                {
                    for (int i = 0; i < 40 && !d.Registered; i++) System.Threading.Thread.Sleep(150);
                    if (!d.Registered) { log("[数据面] 注册超时，继续走主服"); return; }
                    d.Pair(peerCode);
                });
                th.IsBackground = true;
                th.Start();
            }
            catch (Exception e) { log("[数据面] 切换出错：" + e.Message); }
        }

        /// <summary>解配/断开时把数据面收回来</summary>
        public void StopDataPlane()
        {
            useData = false;
            try { if (dataRelay != null) dataRelay.Stop(); } catch { }
            dataRelay = null;
        }

        // ==================================================================
        int AllocHandleLocked()
        {
            for (int i = 0; i < 200; i++)
            {
                int h = nextHandle;
                nextHandle = nextHandle >= 255 ? 1 : nextHandle + 1;
                if (!byHandle.ContainsKey(h)) return h;
            }
            return nextHandle++;
        }

        void CloseAllLocked()
        {
            foreach (KeyValuePair<int, Conn> kv in byHandle)
            {
                try { relay.ConnClose(kv.Key); } catch { }
                try { bridge.Send("{\"type\":\"closed\",\"connection\":" + Json.Q(kv.Value.Id) + "}"); } catch { }
            }
            byHandle.Clear();
            byId.Clear();
            ConnCount = 0;
        }

        void SendListenError(string id)
        {
            bridge.Send("{\"type\":\"listen_error\",\"listener\":" + Json.Q(id) + "}");
        }

        void SendConnectError(string id)
        {
            bridge.Send("{\"type\":\"connect_error\",\"connection\":" + Json.Q(id) + "}");
        }

        void SendHost(int query, string peer, string address, int port, byte[] payload)
        {
            string addr = string.IsNullOrEmpty(address) ? "null" : Json.Q(address);
            string json = "{\"type\":\"host\",\"query\":" + query +
                          ",\"peer\":" + Json.Q(peer) +
                          ",\"address\":" + addr +
                          ",\"port\":" + port +
                          ",\"payload\":\"" + Convert.ToBase64String(payload) + "\"}";
            bridge.Send(json);
        }

        /// <summary>对端来问房间时回答（由中继层直接调用）</summary>
        public void AnswerRoomAsk(int reqId)
        {
            byte[] hp;
            bool av;
            lock (sync)
            {
                hp = hostPayload;
                av = advertAvailable && Listener.Length > 0;
            }
            if (av && hp != null && hp.Length > 0) relay.RoomSay(reqId, true, hp, hp.Length);
            else relay.RoomSay(reqId, false, null, 0);
        }

        /// <summary>配对断了，把所有连接通知游戏断开</summary>
        public void OnPeerLost()
        {
            ReportTransportStats("对端断开");
            lock (sync)
            {
                foreach (KeyValuePair<int, Conn> kv in byHandle)
                {
                    try { bridge.Send("{\"type\":\"closed\",\"connection\":" + Json.Q(kv.Value.Id) + "}"); } catch { }
                }
                byHandle.Clear();
                byId.Clear();
                ConnCount = 0;
            }
            ui();
        }

        static byte[] B64(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Convert.FromBase64String(s); }
            catch { return null; }
        }
    }
}
