using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace VsLan
{
    /// <summary>内嵌资源（节点脚本 / 部署脚本 / 游戏侧桥接 / SSH 依赖库），运行期解出来用</summary>
    internal static class Resources
    {
        static Assembly Asm { get { return Assembly.GetExecutingAssembly(); } }

        static byte[] Get(string suffix)
        {
            try
            {
                foreach (string name in Asm.GetManifestResourceNames())
                {
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    using (Stream s = Asm.GetManifestResourceStream(name))
                    {
                        if (s == null) continue;
                        if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                        {
                            using (GZipStream gz = new GZipStream(s, CompressionMode.Decompress))
                            using (MemoryStream ms = new MemoryStream())
                            {
                                gz.CopyTo(ms);
                                return ms.ToArray();
                            }
                        }
                        using (MemoryStream ms2 = new MemoryStream())
                        {
                            s.CopyTo(ms2);
                            return ms2.ToArray();
                        }
                    }
                }
            }
            catch (Exception e) { Profile.Log("读取资源失败 " + suffix + ": " + e.Message); }
            return null;
        }

        public static byte[] NodeScript { get { return Get("vslan_node.py.gz"); } }
        public static byte[] DeployScript { get { return Get("deploy.sh.gz"); } }
        /// <summary>游戏侧桥接程序 LANBridge.exe（装到 游戏目录\assets\bridge\）</summary>
        public static byte[] BridgeExe { get { return Get("LANBridge.exe.gz"); } }

        /// <summary>赞助收款码（Assets\sponsor.jpg）</summary>
        /// <summary>窗体/托盘统一用的官方图标（app.ico 多尺寸）</summary>
        public static System.Drawing.Icon AppIcon
        {
            get
            {
                try
                {
                    byte[] b = Get("app.ico");
                    if (b == null || b.Length == 0) return null;
                    return new System.Drawing.Icon(new System.IO.MemoryStream(b));
                }
                catch { return null; }
            }
        }

        public static byte[] SponsorImage { get { return Get("sponsor.jpg"); } }

        /// <summary>SSH 依赖（顺序无关，缺哪个就用哪个）</summary>
        public static readonly string[] LibNames =
        {
            "Renci.SshNet.dll",
            "Microsoft.Bcl.AsyncInterfaces.dll",
            "System.Threading.Tasks.Extensions.dll",
            "System.Runtime.CompilerServices.Unsafe.dll",
            "System.Memory.dll",
            "System.Buffers.dll",
            "System.Numerics.Vectors.dll",
        };

        /// <summary>
        /// 把内嵌的 SSH 依赖解到本地，返回目录；一个都解不出来返回 null。
        /// 依次尝试：数据目录\lib → exe 目录 → 临时目录（只读环境兜底）。
        /// </summary>
        public static string EnsureLibs()
        {
            List<string> targets = new List<string>();
            try { targets.Add(Profile.LibDir); } catch { }
            try
            {
                string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(exeDir)) targets.Add(Path.Combine(exeDir, "lib"));
            }
            catch { }
            try { targets.Add(Path.Combine(Path.GetTempPath(), "VSLanPlayer", "lib")); } catch { }

            foreach (string dir in targets)
            {
                int ok = 0;
                try
                {
                    Directory.CreateDirectory(dir);
                    foreach (string name in LibNames)
                    {
                        string path = Path.Combine(dir, name);
                        byte[] data = Get(name + ".gz");
                        if (data == null || data.Length == 0)
                        {
                            if (File.Exists(path)) ok++;
                            continue;
                        }
                        try
                        {
                            if (File.Exists(path) && new FileInfo(path).Length == data.Length) { ok++; continue; }
                            File.WriteAllBytes(path, data);
                            ok++;
                        }
                        catch { }
                    }
                }
                catch { }
                if (ok >= LibNames.Length) return dir;
            }
            return null;
        }
    }
}
