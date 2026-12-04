using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Net;
using System.Text;

namespace VsLan
{
    /// <summary>本机档案：代号、昵称、节点列表、设置。全部落在 %LOCALAPPDATA%\VSLanPlayer</summary>
    internal static class Profile
    {
        static string dataDir;

        /// <summary>
        /// 数据目录。优先级：
        ///   1) 环境变量 VSLAN_DATA_DIR
        ///   2) exe 同目录有 portable.txt → exe\data（便携模式，不写 AppData）
        ///   3) %LOCALAPPDATA%\VSLanPlayer
        /// </summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFileW(string path);

        /// <summary>去掉「来自网络」标记（MOTW）：不然每次双击都会弹「无法验证发布者」的安全警告</summary>
        public static void Unblock(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) DeleteFileW(path + ":Zone.Identifier"); }
            catch { }
        }

        public static string Dir
        {
            get
            {
                if (dataDir != null) return dataDir;
                string d = null;
                try
                {
                    string env = Environment.GetEnvironmentVariable("VSLAN_DATA_DIR");
                    if (!string.IsNullOrEmpty(env)) d = env;
                    else
                    {
                        string exeDir = Path.GetDirectoryName(
                            System.Reflection.Assembly.GetExecutingAssembly().Location);
                        if (!string.IsNullOrEmpty(exeDir) && File.Exists(Path.Combine(exeDir, "portable.txt")))
                            d = Path.Combine(exeDir, "data");
                        else
                            d = Path.Combine(Environment.GetFolderPath(
                                Environment.SpecialFolder.LocalApplicationData), "VSLanPlayer");
                    }
                }
                catch
                {
                    d = Path.Combine(Path.GetTempPath(), "VSLanPlayer");
                }
                try { Directory.CreateDirectory(d); } catch { }
                dataDir = d;
                return d;
            }
        }

        public static string LogPath { get { return Path.Combine(Dir, "vslan.log"); } }
        public static string ConfigPath { get { return Path.Combine(Dir, "profile.ini"); } }
        public static string NodesPath { get { return Path.Combine(Dir, "nodes.txt"); } }
        public static string EmojiDir { get { return Path.Combine(Dir, "emoji"); } }
        public static string LibDir { get { return Path.Combine(Dir, "lib"); } }

        public const string OfficialHost = "lantest.bvn-sports.com";
        /// <summary>控制面（握手/配对/节点下发）——Cloudflare 长期中心，不随服务器月抛变化</summary>
        public const string ControlHost = "bvnvslan.dpdns.org";
        /// <summary>捐赠节点注册到控制面用的共享密钥</summary>
        public const string NodeSecret = "";   // 部署时注入（节点注册用）；仓库不存密钥
        public const int OfficialPort = 50500;

        public static string Code = "";
        public static string Nick = "玩家";
        public static string Token = "";          // 机器指纹：代号归属判定用，换端口/换 NAT 不算冒用
        public static string NodeHost = OfficialHost;
        public static int NodePort = OfficialPort;
        public static string LastNotice = "";   // 已弹过的公告 id
        public static bool AutoClose = false;   // 已废弃：游戏退出不再自动关闭助手
        public static bool Simplified = false;
        public static string GameDir = "";   // 手动指定的游戏目录（自动扫盘扫不到时用）

        static readonly object logLock = new object();

        public static void Log(string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + "\r\n";
            lock (logLock)
            {
                try { File.AppendAllText(LogPath, line, Encoding.UTF8); return; }
                catch { }
                // 兜底：数据目录不可写时（只读介质、权限受限）写到 exe 旁边
                try
                {
                    string exeDir = Path.GetDirectoryName(
                        System.Reflection.Assembly.GetExecutingAssembly().Location);
                    if (!string.IsNullOrEmpty(exeDir))
                        File.AppendAllText(Path.Combine(exeDir, "vslan.log"), line, Encoding.UTF8);
                }
                catch { }
            }
        }

        public static void Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    foreach (string line in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string v = line.Substring(eq + 1).Trim();
                        if (k == "code") Code = v;
                        else if (k == "nick") Nick = v;
                        else if (k == "token") Token = v;
                        else if (k == "node")
                        {
                            string h; int p;
                            if (SplitHostPort(v, out h, out p)) { NodeHost = h; NodePort = p; }
                        }
                        else if (k == "autoclose") AutoClose = v != "0";
            else if (k == "notice") LastNotice = v;
                        else if (k == "simple") Simplified = v != "0";
                        else if (k == "game") GameDir = v;
                    }
                }
            }
            catch (Exception e) { Log("读取配置失败: " + e.Message); }

            if (string.IsNullOrEmpty(Code) || !P.ValidCode(Code)) Code = MigrateCode();
            if (string.IsNullOrEmpty(Nick)) Nick = "玩家";
            if (string.IsNullOrEmpty(Token) || Token.Length < 8)
            {
                Token = Guid.NewGuid().ToString("N").Substring(0, 16);
                Save();
                Log("生成机器指纹 " + Token);
            }
        }

        /// <summary>从 1.x 老版本迁移代号/昵称，保证覆盖安装后身份不变</summary>
        static string MigrateCode()
        {
            try
            {
                string old = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VsGameRelay");
                if (Directory.Exists(old))
                {
                    string sc = Path.Combine(old, "servercode.txt");
                    if (File.Exists(sc))
                    {
                        string v = File.ReadAllText(sc).Trim();
                        if (P.ValidCode(v)) { Log("迁移老代号 " + v); return v; }
                    }
                    string mc = Path.Combine(old, "machine.txt");
                    if (File.Exists(mc))
                    {
                        string n = File.ReadAllText(mc).Trim();
                        if (n.Length == 6) { Log("迁移老机器码 " + n); return "VS" + n; }
                    }
                    string id = Path.Combine(old, "myid.txt");
                    if (File.Exists(id))
                    {
                        string nm = File.ReadAllText(id).Trim();
                        if (nm.Length > 0) Nick = nm;
                    }
                }
            }
            catch { }
            string c = P.NewCode();
            Log("生成新代号 " + c);
            return c;
        }

        public static void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("code=" + Code);
                sb.AppendLine("nick=" + Nick);
                sb.AppendLine("token=" + Token);
                sb.AppendLine("node=" + NodeHost + ":" + NodePort);
                sb.AppendLine("autoclose=" + (AutoClose ? "1" : "0"));
            sb.AppendLine("notice=" + LastNotice);
                sb.AppendLine("simple=" + (Simplified ? "1" : "0"));
                sb.AppendLine("game=" + GameDir);
                File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception e) { Log("保存配置失败: " + e.Message); }
        }

        /// <summary>节点列表：第一行永远是官方节点</summary>
        public static List<NodeInfo> LoadNodes()
        {
            List<NodeInfo> list = new List<NodeInfo>();
            list.Add(new NodeInfo("节点（上海）", OfficialHost, OfficialPort, true));
            try
            {
                if (File.Exists(NodesPath))
                {
                    foreach (string line in File.ReadAllLines(NodesPath, Encoding.UTF8))
                    {
                        string s = line.Trim();
                        if (s.Length == 0 || s.StartsWith("#")) continue;
                        string name = s; string hp = s;
                        int bar = s.IndexOf('|');
                        if (bar > 0) { name = s.Substring(0, bar); hp = s.Substring(bar + 1); }
                        string h; int p;
                        if (!SplitHostPort(hp, out h, out p)) continue;
                        if (h == OfficialHost && p == OfficialPort) continue;
                        list.Add(new NodeInfo(name, h, p, false));
                    }
                }
            }
            catch { }
            return list;
        }

        public static void SaveNodes(List<NodeInfo> nodes)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# 名称|host:port");
                foreach (NodeInfo n in nodes)
                    if (!n.Official) sb.AppendLine(n.Name + "|" + n.Host + ":" + n.Port);
                File.WriteAllText(NodesPath, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception e) { Log("保存节点失败: " + e.Message); }
        }

        public static bool SplitHostPort(string s, out string host, out int port)
        {
            host = ""; port = 0;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            int i = s.LastIndexOf(':');
            if (i <= 0) return false;
            host = s.Substring(0, i).Trim();
            return int.TryParse(s.Substring(i + 1).Trim(), out port) && port > 0 && host.Length > 0;
        }
    }

    internal class NodeInfo
    {
        public string Name;
        public string Host;
        public int Port;
        public bool Official;
        public int Rtt = -1;
        public bool Reachable;

        public NodeInfo(string name, string host, int port, bool official)
        {
            Name = name; Host = host; Port = port; Official = official;
        }

        public string Addr { get { return Host + ":" + Port; } }
        public override string ToString() { return Name; }
    }
}
