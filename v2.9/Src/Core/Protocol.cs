using System;
using System.Text;

namespace VsLan
{
    /// <summary>
    /// 报文常量（与服务端 vslan_node.py 一一对应）。
    /// 头固定 13 字节：[1B 类型][8B 代号][4B 序号] = struct "!B8sI"
    /// </summary>
    internal static class P
    {
        public const int Header = 13;

        // ---- 会话层 ----
        public const byte Hello = 1;           // 心跳，载荷 "昵称|机器指纹"
        public const byte Bye = 3;
        public const byte NodesReq = 9;
        public const byte Ping = 10;
        public const byte Pong = 11;
        public const byte Register = 14;
        public const byte RegAck = 15;

        public const byte NodeAdd = 18;
        public const byte VerReq = 20;
        public const byte VerAck = 21;
        public const byte UpdReq = 22;
        public const byte UpdAck = 23;
        public const byte PeerPing = 30;
        public const byte PeerPong = 31;
        public const byte Pair = 32;           // 我请求和对方配对
        public const byte Paired = 34;         // 配对成功，载荷 "对端代号|对端昵称"
        public const byte PeerOff = 35;        // 配对失败/被拒/超时，载荷 原因
        public const byte Unpair = 36;
        public const byte PeerGone = 37;
        public const byte PairReq = 38;        // 服务端→被叫：有人要和你配对，载荷 "请求方代号|昵称"
        public const byte PairOk = 39;         // 被叫→服务端：同意，载荷 请求方代号
        public const byte PairNo = 44;         // 被叫→服务端：拒绝，载荷 请求方代号
        public const byte FilesReq = 40;       // 游戏文件清单
        public const byte FilesAck = 41;
        public const byte FileReq = 42;        // [文件名]\0[偏移4B]
        public const byte FileAck = 43;        // [偏移4B]+分片
        public const byte Emoji = 60;

        /// <summary>双方交换节点测速结果（选路协商）</summary>
        public const byte NodePlan = 80;
        public const byte RelayAssign = 90;   // 控制面→客户端：切到这个数据节点
        public const byte Measure = 92;       // 客户端→控制面：上报各节点测速

        // ---- 连接层（协议 2 的 transport，助手之间）----
        public const byte RoomAsk = 70;        // [reqId]                       问对端有没有房间
        public const byte RoomSay = 71;        // [reqId][flags] + 房间回复      有/没有房间
        public const byte ConnReq = 72;        // [handle][port_hi][port_lo]    请求建连
        public const byte ConnAck = 73;        // [handle]
        public const byte ConnReject = 74;     // [handle]
        public const byte ConnClose = 75;      // [handle]
        public const byte TcpData = 76;        // [handle] + 字节流
        public const byte UdpData = 77;        // [handle] + 一个完整数据报
        public const byte TcpAck = 81;         // [handle][seq(4)]  可靠传输确认

        public const int RoomFlagAvailable = 1;

        // ---- 本机桥接（协议 2 的进程管道）----
        /// <summary>本助手只支持这个游戏版本（对应游戏目录 version.json 里 的 version）</summary>
        public const string GameVersion = "3.8.8.6";

        public const int ApiPort = 50501;       // 节点的 HTTP 状态/下载端口
        public const int BridgePortBase = 50191;
        public const int BridgePortMax = 50195;
        public const string BridgeHelloLine = "VSLAN-BRIDGE/1";

        public const int TcpChunk = 8000;       // 单个 TCP 分片（游戏侧 ≤65537，继电器单包留余量）
        public const int MaxLine = 262144;
        public const int MaxPayload = 65537;
        public const int GameUdpPort = 17477;
        public const int GameTcpPort = 17511;

        public static byte[] Build(byte type, string code, uint seq, byte[] payload, int len)
        {
            if (len < 0) len = 0;
            byte[] b = new byte[Header + len];
            b[0] = type;
            byte[] cb = Encoding.ASCII.GetBytes(Fix8(code));
            Array.Copy(cb, 0, b, 1, 8);
            b[9] = (byte)(seq >> 24);
            b[10] = (byte)(seq >> 16);
            b[11] = (byte)(seq >> 8);
            b[12] = (byte)seq;
            if (len > 0 && payload != null) Array.Copy(payload, 0, b, Header, len);
            return b;
        }

        public static string Fix8(string code)
        {
            if (code == null) code = "";
            if (code.Length > 8) return code.Substring(0, 8);
            return code.PadRight(8, ' ');
        }

        public static string Code(byte[] b, int off)
        {
            return Encoding.ASCII.GetString(b, off + 1, 8).Trim();
        }

        public static uint Seq(byte[] b, int off)
        {
            return ((uint)b[off + 9] << 24) | ((uint)b[off + 10] << 16) |
                   ((uint)b[off + 11] << 8) | b[off + 12];
        }

        public static string Str(byte[] b, int off, int len)
        {
            if (len <= 0) return "";
            return Encoding.UTF8.GetString(b, off, len);
        }

        public static byte[] Utf8(string s)
        {
            return Encoding.UTF8.GetBytes(s == null ? "" : s);
        }

        /// <summary>代号是否合法：VS + 6 位数字</summary>
        public static bool ValidCode(string c)
        {
            if (c == null) return false;
            c = c.Trim();
            if (c.Length != 8) return false;
            if (!(c[0] == 'V' || c[0] == 'v') || !(c[1] == 'S' || c[1] == 's')) return false;
            for (int i = 2; i < 8; i++) if (c[i] < '0' || c[i] > '9') return false;
            return true;
        }

        /// <summary>
        /// 生成 VS + 6 位数字代号：加密随机源 + 拒绝采样，严格均匀。
        /// 6 位只有 100 万种，撞号靠服务端兜底（会分配新号）。
        /// </summary>
        public static string NewCode()
        {
            try
            {
                byte[] b = new byte[4];
                using (System.Security.Cryptography.RandomNumberGenerator rng =
                       System.Security.Cryptography.RandomNumberGenerator.Create())
                {
                    const uint Limit = 4290000000u;
                    for (int i = 0; i < 16; i++)
                    {
                        rng.GetBytes(b);
                        uint v = BitConverter.ToUInt32(b, 0);
                        if (v < Limit) return "VS" + (v % 1000000u).ToString("D6");
                    }
                }
            }
            catch { }
            Random r = new Random(Guid.NewGuid().GetHashCode());
            return "VS" + r.Next(0, 1000000).ToString("D6");
        }

        public static string Size(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1048576) return (b / 1024.0).ToString("0.0") + " KB";
            return (b / 1048576.0).ToString("0.0") + " MB";
        }
    }
}
