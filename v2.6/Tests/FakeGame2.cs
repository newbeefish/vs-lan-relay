using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using VsLan;

/// <summary>
/// 协议 2 假游戏：真的去启动 LANBridge.exe，用 stdin/stdout 跟它说 JSON。
///   --host    房主：hello → listen → 等 accepted → 收到 tcp/udp 就原样回
///   --client  副机：hello → search → 等 host → connect → 等 connected → 发 tcp/udp → 等回包
/// 用法：FakeGame2.exe --host|--client [--bridge 路径] [--port 50191] [--expect 秒数]
/// </summary>
internal static class FakeGame2
{
    static Stream toBridge, fromBridge;
    static readonly object wl = new object();
    static readonly List<Dictionary<string, object>> inbox = new List<Dictionary<string, object>>();
    static readonly object il = new object();
    static readonly StringBuilder buf = new StringBuilder();
    static string connId = "";
    static string peerId = "";
    static int tcpBack, udpBack, accepted, hostSeen;
    static bool fail;

    static void Log(string s) { Console.WriteLine("  " + s); }

    static void Send(string json)
    {
        lock (wl)
        {
            byte[] b = Encoding.UTF8.GetBytes(json + "\n");
            toBridge.Write(b, 0, b.Length);
            toBridge.Flush();
        }
    }

    static int Main(string[] args)
    {
        bool host = Array.IndexOf(args, "--host") >= 0;
        int port = 50191;
        string bridge = "";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[i + 1], out port);
            if (args[i] == "--bridge" && i + 1 < args.Length) bridge = args[i + 1];
        }
        if (bridge.Length == 0)
        {
            bridge = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LANBridge.exe");
            if (!File.Exists(bridge)) bridge = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dist", "LANBridge.exe");
        }
        if (!File.Exists(bridge)) { Console.WriteLine("找不到 LANBridge.exe: " + bridge); return 2; }

        ProcessStartInfo psi = new ProcessStartInfo(bridge);
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.EnvironmentVariables["VSLAN_BRIDGE_PORT"] = port.ToString();
        Process p = Process.Start(psi);
        toBridge = p.StandardInput.BaseStream;
        fromBridge = p.StandardOutput.BaseStream;
        p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e) { };
        p.BeginErrorReadLine();

        Thread r = new Thread(delegate () { ReadLoop(); });
        r.IsBackground = true;
        r.Start();

        Console.WriteLine("假游戏启动：模式=" + (host ? "房主" : "副机") + " 桥接端口=" + port);

        Dictionary<string, object> ready = Wait("ready", 6);
        if (ready == null) { Console.WriteLine("FAIL: 没收到 ready"); return 1; }
        Check("收到 ready", true, "protocol=" + Json.Int(ready, "protocol", 0));

        Send("{\"type\":\"hello\",\"protocol\":2,\"session\":\"fake-session-1\",\"gameVersion\":\"test-1.0\"}");
        Thread.Sleep(200);

        if (host) RunHost();
        else RunClient();

        Thread.Sleep(400);
        try { byte[] bye = Encoding.UTF8.GetBytes("{\"type\":\"stop\"}\n"); toBridge.Write(bye, 0, bye.Length); toBridge.Flush(); } catch { }
        try { toBridge.Close(); } catch { }
        Thread.Sleep(400);
        try { if (!p.HasExited) p.Kill(); } catch { }

        Console.WriteLine();
        Console.WriteLine(fail ? "FAKEGAME2: FAIL" : "FAKEGAME2: PASS");
        return fail ? 1 : 0;
    }

    static void Check(string name, bool ok, string extra)
    {
        Console.WriteLine((ok ? "  [PASS] " : "  [FAIL] ") + name + (extra.Length > 0 ? "   " + extra : ""));
        if (!ok) fail = true;
    }

    static void RunHost()
    {
        // 房间包用一段假字节即可，助手只负责原样转给对端
        string roomB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("FAKE-FIND-HOST-BACK"));
        Send("{\"type\":\"listen\",\"listener\":\"h1\",\"tcpPort\":17511,\"udpPort\":17477,\"hostPayload\":\"" + roomB64 + "\"}");
        Log("已 listen h1，等对端连进来");

        Dictionary<string, object> acc = Wait("accepted", 12);
        if (acc == null) { Check("收到 accepted", false, "超时"); return; }
        connId = Json.Str(acc, "connection");
        peerId = Json.Str(acc, "peer");
        accepted++;
        Check("收到 accepted", connId.Length > 0, "connection=" + connId + " peer=" + peerId);

        // 立即发一条 TCP 和一条 UDP，等对端回
        byte[] t = Encoding.UTF8.GetBytes("\x00\x05HELLO");
        SendTcp(t);
        Thread.Sleep(150);
        SendUdp(Encoding.UTF8.GetBytes("\x02\x01\x02\x03"));

        DateTime end = DateTime.Now.AddSeconds(10);
        while (DateTime.Now < end && (tcpBack == 0 || udpBack == 0)) Thread.Sleep(100);
        Check("房主收到 TCP 回程", tcpBack > 0, tcpBack + " 条");
        Check("房主收到 UDP 回程", udpBack > 0, udpBack + " 条");

        Send("{\"type\":\"close\",\"connection\":\"" + connId + "\"}");
        Thread.Sleep(200);
        Send("{\"type\":\"unlisten\",\"listener\":\"h1\"}");
        Send("{\"type\":\"state\",\"reason\":\"stage\",\"state\":{\"session\":\"fake-session-1\",\"phase\":\"fighting\",\"role\":\"host\",\"inRoom\":true,\"playerCount\":2,\"transport\":\"bridge\",\"room\":{\"id\":\"r1\",\"name\":\"假房间\",\"ownerName\":\"房主\"}}}");
        Thread.Sleep(300);
    }

    static void RunClient()
    {
        string q = Convert.ToBase64String(Encoding.UTF8.GetBytes("FAKE-FIND-HOST"));
        Send("{\"type\":\"search\",\"query\":7,\"address\":\"\",\"payload\":\"" + q + "\"}");
        Log("已 search query=7");

        Dictionary<string, object> hs = Wait("host", 10);
        if (hs == null) { Check("收到 host", false, "超时"); return; }
        hostSeen++;
        peerId = Json.Str(hs, "peer");
        string payload = Json.Str(hs, "payload");
        Check("收到 host", peerId.Length > 0 && payload.Length > 0,
              "peer=" + peerId + " query=" + Json.Int(hs, "query", 0) + " 房间包 " + payload.Length + " 字符");
        Check("房间包内容正确",
              Encoding.UTF8.GetString(Convert.FromBase64String(payload)) == "FAKE-FIND-HOST-BACK", "");

        Send("{\"type\":\"connect\",\"connection\":\"c2\",\"peer\":\"" + peerId + "\",\"address\":null,\"tcpPort\":17511,\"udpPort\":17477}");
        Dictionary<string, object> cn = Wait("connected", 10);
        if (cn == null) { Check("收到 connected", false, "超时"); return; }
        connId = Json.Str(cn, "connection");
        Check("收到 connected", connId == "c2", "connection=" + connId);

        SendTcp(Encoding.UTF8.GetBytes("\x00\x05WORLD"));
        Thread.Sleep(150);
        SendUdp(Encoding.UTF8.GetBytes("\x02\x09\x08\x07"));

        DateTime end = DateTime.Now.AddSeconds(10);
        while (DateTime.Now < end && (tcpBack == 0 || udpBack == 0)) Thread.Sleep(100);
        Check("副机收到 TCP 回程", tcpBack > 0, tcpBack + " 条");
        Check("副机收到 UDP 回程", udpBack > 0, udpBack + " 条");

        Send("{\"type\":\"close\",\"connection\":\"c2\"}");
        Thread.Sleep(300);
    }

    static void SendTcp(byte[] b)
    {
        Send("{\"type\":\"tcp\",\"connection\":\"" + connId + "\",\"payload\":\"" + Convert.ToBase64String(b) + "\"}");
    }

    static void SendUdp(byte[] b)
    {
        Send("{\"type\":\"udp\",\"connection\":\"" + connId + "\",\"payload\":\"" + Convert.ToBase64String(b) + "\"}");
    }

    static void ReadLoop()
    {
        byte[] one = new byte[1];
        while (true)
        {
            int n;
            try { n = fromBridge.Read(one, 0, 1); } catch { break; }
            if (n <= 0) break;
            if (one[0] == 10)
            {
                string line;
                lock (il) { line = buf.ToString(); buf.Length = 0; }
                if (line.Trim().Length == 0) continue;
                try
                {
                    Dictionary<string, object> m = Json.Parse(line);
                    string t = Json.Str(m, "type");
                    if (t == "tcp") tcpBack++;
                    else if (t == "udp") udpBack++;
                    lock (il) { inbox.Add(m); }
                }
                catch { }
            }
            else
            {
                lock (il) { buf.Append((char)one[0]); }
            }
        }
    }

    static Dictionary<string, object> Wait(string type, int seconds)
    {
        DateTime end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            lock (il)
            {
                for (int i = 0; i < inbox.Count; i++)
                {
                    if (Json.Str(inbox[i], "type") == type)
                    {
                        Dictionary<string, object> m = inbox[i];
                        inbox.RemoveAt(i);
                        return m;
                    }
                }
            }
            Thread.Sleep(50);
        }
        return null;
    }
}
