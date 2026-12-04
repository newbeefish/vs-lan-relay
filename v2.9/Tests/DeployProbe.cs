using System;
using System.Threading;
using VsLan;

/// <summary>
/// 部署功能自测：走客户端同一套 Deployer + 同一份内嵌脚本，SSH 到真实服务器装节点。
/// 用法：DeployProbe.exe host user [keyPath] [keyPass] [password] [nodeName]
/// </summary>
internal static class DeployProbe
{
    /// <summary>和客户端 Program.SetupSshResolver 一样的初始化</summary>
    static void Setup()
    {
        string dir = Resources.EnsureLibs();
        Console.WriteLine("SSH 依赖目录: " + (dir == null ? "<失败>" : dir));
        if (dir == null) return;
        AppDomain.CurrentDomain.AssemblyResolve += delegate (object s, ResolveEventArgs e)
        {
            try
            {
                string simple = new System.Reflection.AssemblyName(e.Name).Name;
                string p = System.IO.Path.Combine(dir, simple + ".dll");
                if (System.IO.File.Exists(p))
                    return System.Reflection.Assembly.Load(System.IO.File.ReadAllBytes(p));
            }
            catch { }
            return null;
        };
    }

    static int Main(string[] args)
    {
        Setup();
        if (args.Length < 2)
        {
            Console.WriteLine("用法: DeployProbe.exe <host> <user> [keyPath] [keyPass] [password] [nodeName]");
            return 2;
        }

        Deployer.Job job = new Deployer.Job();
        job.Host = args[0];
        job.User = args[1];
        if (args.Length > 2 && args[2] != "-") job.KeyPath = args[2];
        if (args.Length > 3 && args[3] != "-") job.KeyPass = args[3];
        if (args.Length > 4 && args[4] != "-") job.Password = args[4];
        job.NodeName = args.Length > 5 ? args[5] : "部署测试节点";
        job.Port = 22;

        Console.WriteLine("== 部署 " + job.Host + " 用户 " + job.User + " 节点名 " + job.NodeName + " ==");
        bool done = false;
        Deployer.Result final = null;

        Deployer.RunAsync(job,
            delegate (string s) { Console.WriteLine("  " + s); },
            delegate (Deployer.Result r) { final = r; done = true; });

        DateTime end = DateTime.Now.AddSeconds(240);
        while (!done && DateTime.Now < end) Thread.Sleep(200);

        Console.WriteLine();
        if (final == null) { Console.WriteLine("RESULT: TIMEOUT"); return 1; }
        Console.WriteLine("RESULT: " + (final.Ok ? "PASS" : "FAIL") + "  " + final.Message);
        return final.Ok ? 0 : 1;
    }
}
