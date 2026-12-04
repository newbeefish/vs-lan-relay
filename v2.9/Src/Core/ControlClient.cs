using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace VsLan
{
    /// <summary>
    /// 控制面客户端：握手/配对/节点下发全部走 Cloudflare（WebSocket）。
    /// 数据面仍然是 RelayClient 的 UDP 中继，两者互不干扰。
    ///
    /// 报文格式与旧版服务端完全一致（13 字节头）：

    ///   [1B 类型][8B 代号][4B 序号] + 载荷
    /// 一条 WebSocket 二进制消息 = 一个报文。
    /// </summary>
    internal class ControlClient
    {
        public volatile string MyCode = "";
        public volatile string MyNick = "";
        public volatile bool Registered;
        public volatile bool Paired;
        public volatile string PeerCode = "";
        public volatile string PeerNick = "";
        public volatile int NodeRtt = -1;
        public volatile string LastError = "";
        public volatile string RelayHost = "";
        public volatile int RelayPort;
        public volatile string HubHost = "";

        /// <summary>服务端分配的转发节点（收到 RelayAssign 后触发，MainForm 据此连数据面）</summary>
        public event Action<string, int> RelayAssigned;
        public event Action<string> CodeAssigned;
        public event Action<string, string> PairRequest;
        public event Action<string, string> PairFailed;
        public event Action PairedNow;
        public event Action<string> Log;
        public event Action Changed;

        ClientWebSocket ws;
        Thread rxThread, tickThread;
        volatile bool running;
        int seq;
        DateTime lastBeat = DateTime.MinValue, nodePingAt = DateTime.MinValue, lastRx = DateTime.MinValue;
        readonly object sendLock = new object();

        public bool Running { get { return running; } }
        public bool Connected { get { return Registered && (DateTime.Now - lastRx).TotalSeconds < 30; } }

        void log(string s) { Action<string> h = Log; if (h != null) h(s); }
        void bump() { Action h = Changed; if (h != null) h(); }

        static string Fix8(string code)
        {
            if (code == null) code = "";
            return code.Length > 8 ? code.Substring(0, 8) : code.PadRight(8, ' ');
        }

        static byte[] Build(byte type, string code, uint s, byte[] payload, int len)
        {
            if (len < 0) len = 0;
            byte[] b = new byte[P.Header + len];
            b[0] = type;
            byte[] cb = Encoding.ASCII.GetBytes(Fix8(code));
            Array.Copy(cb, 0, b, 1, 8);
            b[9] = (byte)(s >> 24); b[10] = (byte)(s >> 16); b[11] = (byte)(s >> 8); b[12] = (byte)s;
            if (len > 0 && payload != null) Array.Copy(payload, 0, b, P.Header, len);
            return b;
        }

        /// <summary>连上控制面。host 形如 bvnvslan.dpdns.org（不带协议）</summary>
        public bool Start(string host, string myCode, string myNick)
        {
            Stop();
            HubHost = host;
            MyCode = myCode;
            MyNick = myNick;
            try
            {
                ws = new ClientWebSocket();
                Uri uri = new Uri("wss://" + host + "/v1/ctl");
                ws.ConnectAsync(uri, CancellationToken.None).Wait(10000);
                if (ws.State != WebSocketState.Open)
                {
                    LastError = "控制面握手失败：" + ws.State;
                    log(LastError);
                    return false;
                }
            }
            catch (Exception e)
            {
                LastError = "连不上控制面：" + (e.InnerException != null ? e.InnerException.Message : e.Message);
                log(LastError);
                return false;
            }

            running = true;
            lastRx = DateTime.Now;
            log("已连接控制面 " + host);
            rxThread = new Thread(RxLoop); rxThread.IsBackground = true; rxThread.Start();
            tickThread = new Thread(TickLoop); tickThread.IsBackground = true; tickThread.Start();
            SendRegister(MyNick);
            return true;
        }

        public void Stop()
        {
            running = false;
            Registered = false;
            Paired = false;
            PeerCode = ""; PeerNick = "";
            ClientWebSocket w = ws;
            ws = null;
            if (w != null)
            {
                try { w.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(2000); } catch { }
                try { w.Dispose(); } catch { }
            }
            bump();
        }

        void SendRaw(byte type, byte[] payload, int len)
        {
            ClientWebSocket w = ws;
            if (w == null || w.State != WebSocketState.Open) return;
            byte[] pkt = Build(type, MyCode, (uint)Interlocked.Increment(ref seq), payload, len);
            try
            {
                lock (sendLock) { w.SendAsync(new ArraySegment<byte>(pkt), WebSocketMessageType.Binary, true, CancellationToken.None).Wait(5000); }
            }
            catch (Exception e) { log("发送失败：" + e.Message); }
        }

        byte[] Auth(string nick)
        {
            string n = (nick == null ? "" : nick.Replace("|", "")).Trim();
            return P.Utf8(n + "|" + Profile.Token);
        }

        /// <summary>上报本机到各节点的延迟（"host:rtt;host:rtt"），控制面汇总双方后选最优节点</summary>
        public void SendMeasure(string line)
        {
            try
            {
                if (!Running || string.IsNullOrEmpty(line)) return;
                byte[] b = System.Text.Encoding.ASCII.GetBytes(line);
                SendRaw(P.Measure, b, b.Length);
            }
            catch { }
        }

        public void SendRegister(string nick) { byte[] b = Auth(nick); SendRaw(P.Register, b, b.Length); }
        public void SendHello(string nick) { byte[] b = Auth(nick); SendRaw(P.Hello, b, b.Length); }

        public void Pair(string peerCode)
        {
            if (!Registered) SendRegister(MyNick);
            byte[] b = Encoding.ASCII.GetBytes(Fix8(peerCode));
            SendRaw(P.Pair, b, 8);
            log("请求与 " + peerCode + " 配对，等对方确认");
        }

        public void PairAccept(string fromCode) { byte[] b = Encoding.ASCII.GetBytes(Fix8(fromCode)); SendRaw(P.PairOk, b, 8); }
        public void PairReject(string fromCode) { byte[] b = Encoding.ASCII.GetBytes(Fix8(fromCode)); SendRaw(P.PairNo, b, 8); }

        public void Unpair()
        {
            SendRaw(P.Unpair, new byte[0], 0);
            Paired = false; PeerCode = ""; PeerNick = "";
            bump();
        }

        // ------------------------------------------------------------------
        void RxLoop()
        {
            byte[] buf = new byte[64 * 1024];
            byte[] acc = new byte[0];
            while (running)
            {
                try
                {
                    WebSocketReceiveResult r;
                    int n;
                    do
                    {
                        r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                        n = r.Count;
                        if (r.MessageType == WebSocketMessageType.Close) { running = false; break; }
                        if (n > 0)
                        {
                            byte[] nb = new byte[acc.Length + n];
                            Array.Copy(acc, nb, acc.Length);
                            Array.Copy(buf, 0, nb, acc.Length, n);
                            acc = nb;
                        }
                    }
                    while (!r.EndOfMessage && running);

                    if (!running) break;
                    if (acc.Length >= P.Header)
                    {
                        lastRx = DateTime.Now;
                        byte[] pkt = acc;
                        acc = new byte[0];
                        try { Handle(pkt[0], pkt, pkt.Length - P.Header); } catch { }
                    }
                    else acc = new byte[0];
                }
                catch
                {
                    if (!running) break;
                    Thread.Sleep(300);
                }
            }
            if (running) { running = false; Registered = false; log("控制面连接断开"); bump(); }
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
                            log("代号冲突，服务器分配新代号 " + nc);
                            Action<string> ca = CodeAssigned;
                            if (ca != null) ca(nc);
                            SendRegister(MyNick);
                        }
                    }
                    else { Registered = true; bump(); }
                    break;
                }
                case 90:   // RelayAssign: "名字|host:port"
                {
                    string s = P.Str(buf, P.Header, len);
                    int bar = s.LastIndexOf('|');
                    if (bar > 0)
                    {
                        string hp = s.Substring(bar + 1).Trim();
                        int colon = hp.LastIndexOf(':');
                        if (colon > 0)
                        {
                            RelayHost = hp.Substring(0, colon);
                            int p;
                            if (int.TryParse(hp.Substring(colon + 1), out p)) RelayPort = p;
                            else RelayPort = P.ApiPort - 1;
                            log("数据面节点：" + RelayHost + ":" + RelayPort);
                            Action<string, int> ra = RelayAssigned;
                            if (ra != null) ra(RelayHost, RelayPort);
                            bump();
                        }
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
                    PeerCode = pc; PeerNick = pn; Paired = true;
                    log("配对成功：对方 " + pn + "（" + pc + "）");
                    Action pn2 = PairedNow;
                    if (pn2 != null) pn2();
                    bump();
                    break;
                }
                case P.PeerOff:
                {
                    string s = P.Str(buf, P.Header, len);
                    string reason = s, code = "";
                    int bar = s.IndexOf('|');
                    if (bar > 0) { reason = s.Substring(0, bar); code = s.Substring(bar + 1); }
                    Paired = false; PeerCode = ""; PeerNick = "";
                    LastError = RelayClient.DescribeFailure(reason);
                    log(LastError);
                    Action<string, string> h = PairFailed;
                    if (h != null) h(reason, code);
                    bump();
                    break;
                }
                case P.PeerGone:
                    if (Paired)
                    {
                        log("对端已断开（" + PeerCode + "）");
                        Paired = false; PeerCode = ""; PeerNick = "";
                        bump();
                    }
                    break;
                case P.PairReq:
                {
                    string s = P.Str(buf, P.Header, len);
                    int bar = s.IndexOf('|');
                    string pc = bar > 0 ? s.Substring(0, bar).Trim() : s.Trim();
                    string pn = bar > 0 ? s.Substring(bar + 1).Trim() : "玩家";
                    log("收到配对请求：" + pn + "（" + pc + "）");
                    Action<string, string> h = PairRequest;
                    if (h != null) h(pc, pn);
                    break;
                }
                case P.Pong:
                    if (nodePingAt != DateTime.MinValue)
                    {
                        int ms = (int)(DateTime.Now - nodePingAt).TotalMilliseconds;
                        if (ms >= 0 && ms < 5000) { NodeRtt = ms; bump(); }
                    }
                    break;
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
                    if ((now - nodePingAt).TotalMilliseconds >= 8000)
                    {
                        nodePingAt = now;
                        SendRaw(P.Ping, new byte[0], 0);
                    }
                }
                catch { }
            }
        }
    }
}
