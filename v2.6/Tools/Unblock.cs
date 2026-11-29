using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// 一键解除「来自网络」标记（MOTW）的小工具。
/// 双击运行：清掉它所在目录里所有 exe 的 Zone.Identifier，并把每个文件的状态打出来。
/// 用法：解除锁定.exe [目录] [-q]
/// </summary>
static class Unblock
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool DeleteFileW(string path);

    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_ALL = 0x7;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec,
                                     uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);

    static bool HasZone(string path)
    {
        try
        {
            IntPtr h = CreateFileW(path + ":Zone.Identifier", GENERIC_READ, FILE_SHARE_ALL,
                                   IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            if (h == IntPtr.Zero || h.ToInt64() == -1) return false;
            CloseHandle(h);
            return true;
        }
        catch { return false; }
    }

    static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.GetEncoding(936); } catch { }
        try { Console.Title = "解除下载锁定标记"; } catch { }

        string dir = null;
        bool quiet = false;
        foreach (string a in args)
        {
            if (a == "-q" || a == "/q") quiet = true;
            else if (!a.StartsWith("-")) dir = a;
        }
        if (dir == null)
        {
            try { dir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location); }
            catch { }
        }
        if (dir == null || !Directory.Exists(dir)) dir = Directory.GetCurrentDirectory();

        Console.WriteLine("目录：" + dir);
        Console.WriteLine();

        string[] files;
        try { files = Directory.GetFiles(dir, "*.exe", SearchOption.AllDirectories); }
        catch (Exception e)
        {
            Console.WriteLine("读目录失败：" + e.Message);
            return Done(1, quiet);
        }

        int cleared = 0, tagged = 0;
        foreach (string f in files)
        {
            bool taggedBefore = HasZone(f);
            if (taggedBefore)
            {
                DeleteFileW(f + ":Zone.Identifier");
                cleared++;
            }
            if (taggedBefore) tagged++;
            Console.WriteLine(string.Format("  {0,-30} 之前带标记={1}  现在带标记={2}",
                Path.GetFileName(f), taggedBefore ? "是" : "否", HasZone(f) ? "是" : "否"));
        }

        Console.WriteLine();
        Console.WriteLine(string.Format("共 {0} 个 exe，清除了 {1} 个文件的「来自网络」标记。", files.Length, cleared));
        if (tagged == 0)
            Console.WriteLine("（本来就没有标记 —— 如果运行还弹「安全警告」，说明弹的不是这些文件，请把弹窗里「名称」的完整路径发我）");
        else
            Console.WriteLine("现在再双击程序就不会弹「无法验证发布者」了。");
        return Done(0, quiet);
    }

    static int Done(int code, bool quiet)
    {
        if (!quiet)
        {
            Console.WriteLine();
            Console.WriteLine("按任意键关闭…");
            try { Console.ReadKey(true); } catch { }
        }
        return code;
    }
}
