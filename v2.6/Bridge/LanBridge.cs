using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// ============================================================
//  LANBridge.exe —— 游戏与本机助手之间的字节管道
//
//  游戏（AIR NativeProcess）启动本程序，用 stdin/stdout 收发单行 JSON；
//  本程序把这段字节流原样转给助手的 127.0.0.1:50191 控制通道，反向同理。
//
//  stdin 必须用 GetStdHandle + ReadFile 读：
//    AIR 给子进程的 stdin 是异步句柄，.NET 的 Console.OpenStandardInput()
//    在上面会读不回来（实测：游戏写成功、AIR 的进度事件也报了字节，助手收不到；
//    换成原生 ReadFile 立即正常）。普通 .NET Process 启动时两种都行，
//    所以只在真实游戏里才会暴露这个问题。
//
//  stdout 只写协议消息，不写任何日志（连 stderr 都不写）。
// ============================================================

static class LanBridge
{
    const int PortBase = 50191;
    const int PortMax = 50195;
    const string Hello = "VSLAN-BRIDGE/1";
    const string SelfTestHello = "VSLAN-SELFTEST/1";

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int n);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buffer, int count, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetFileType(IntPtr h);

    static void Main(string[] args)
    {
        try
        {
            Socket sock = Connect(1200);
            if (sock == null) return;      // 助手没开：安静退出，游戏走原生

            NetworkStream ns = new NetworkStream(sock, true);
            string helloLine = Environment.GetEnvironmentVariable("VSLAN_SELFTEST") == "1" ? SelfTestHello : Hello;
            byte[] hello = Encoding.UTF8.GetBytes(helloLine + "\n");
            ns.Write(hello, 0, hello.Length);
            ns.Flush();

            Stream stdout = Console.OpenStandardOutput();

            Thread up = new Thread(delegate () { PumpToStream(ns, stdout); });
            up.IsBackground = true;
            up.Start();

            PumpFromStdin(sock);           // 游戏 → 助手；stdin 关掉就结束
            try { sock.Shutdown(SocketShutdown.Send); } catch { }
            Thread.Sleep(250);             // 让助手把尾包吐完
        }
        catch { }
    }

    /// <summary>游戏 → 助手（原生 ReadFile，AIR 的异步句柄只能这样读）</summary>
    static void PumpFromStdin(Socket sock)
    {
        IntPtr h = GetStdHandle(-10);                 // STD_INPUT_HANDLE
        byte[] buf = new byte[16384];

        // 句柄确实能用才走原生读；否则退回托管流，至少不比以前差
        if (h != IntPtr.Zero && h != new IntPtr(-1) && GetFileType(h) != 0)
        {
            int n;
            while (ReadFile(h, buf, buf.Length, out n, IntPtr.Zero))
            {
                if (n <= 0) continue;
                try { sock.Send(buf, 0, n, SocketFlags.None); }
                catch { return; }
            }
            return;                                    // 读失败 = 管道断开，正常退出
        }

        PumpFromStream(Console.OpenStandardInput(), sock);
    }

    static void PumpFromStream(Stream from, Socket sock)
    {
        byte[] buf = new byte[16384];
        try
        {
            while (true)
            {
                int n = from.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                sock.Send(buf, 0, n, SocketFlags.None);
            }
        }
        catch { }
    }

    /// <summary>助手 → 游戏</summary>
    static void PumpToStream(NetworkStream from, Stream to)
    {
        byte[] buf = new byte[16384];
        try
        {
            while (true)
            {
                int n = from.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                to.Write(buf, 0, n);
                to.Flush();
            }
        }
        catch { }
        try { to.Flush(); } catch { }
    }

    /// <summary>在 50191..50195 里找第一个能连上的助手</summary>
    static Socket Connect(int budgetMs)
    {
        int start = PortBase;
        int env;
        if (int.TryParse(Environment.GetEnvironmentVariable("VSLAN_BRIDGE_PORT"), out env) && env > 0) start = env;

        DateTime end = DateTime.Now.AddMilliseconds(budgetMs);
        do
        {
            for (int p = start; p <= Math.Max(start, PortMax); p++)
            {
                try
                {
                    Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    s.NoDelay = true;
                    IAsyncResult ar = s.BeginConnect(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, p), null, null);
                    if (ar.AsyncWaitHandle.WaitOne(150) && s.Connected)
                    {
                        s.EndConnect(ar);
                        return s;
                    }
                    try { s.Close(); } catch { }
                }
                catch { }
            }
            Thread.Sleep(80);
        } while (DateTime.Now < end);
        return null;
    }
}
