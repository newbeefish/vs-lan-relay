using System.IO;
using System;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace VsLan
{
    internal static class Program
    {
        static MainForm main;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        /// <summary>资源里带着 AntdUI.dll，运行时从内存加载（保持单文件分发）</summary>
        static void HookEmbeddedAssemblies()
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate (object s, ResolveEventArgs e)
            {
                try
                {
                    string name = new System.Reflection.AssemblyName(e.Name).Name;
                    if (name != "AntdUI") return null;
                    using (Stream st = typeof(Program).Assembly.GetManifestResourceStream("AntdUI.dll"))
                    {
                        if (st == null) return null;
                        byte[] buf = new byte[st.Length];
                        int off = 0;
                        while (off < buf.Length)
                        {
                            int n = st.Read(buf, off, buf.Length - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        return System.Reflection.Assembly.Load(buf);
                    }
                }
                catch { return null; }
            };
        }

        [STAThread]
        static void Main(string[] args)
        {
            HookEmbeddedAssemblies();
            try { SetProcessDPIAware(); } catch { }   // 避免系统拉伸导致的模糊
            bool created;
            bool multi = Environment.GetEnvironmentVariable("VSLAN_ALLOW_MULTI") == "1";   // 联调时允许同机多开
            using (Mutex mutex = new Mutex(true, "VSLanPlayer.SingleInstance.v2", out created))
            {
                if (!created && !multi)
                {
                    // 第二次双击：唤醒已经在跑的那个（它可能收在托盘里），自己不弹框
                    try
                    {
                        using (EventWaitHandle ev = EventWaitHandle.OpenExisting("VSLanPlayer.Activate.v2"))
                            ev.Set();
                    }
                    catch { }
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                SetupSshResolver();
                SetupActivator();

                Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e)
                {
                    Profile.Log("UI 异常: " + e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e)
                {
                    Profile.Log("未处理异常: " + e.ExceptionObject);
                };

                CleanUpdateLeftover();
            Profile.Load();
                Profile.Unblock(Application.ExecutablePath);
            // 整个安装目录里的 exe 一起解除「来自网络」标记：只要成功跑起来一次，目录里就不会再弹安全警告
            try
            {
                string selfDir = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(selfDir))
                    foreach (string f in System.IO.Directory.GetFiles(selfDir, "*.exe")) Profile.Unblock(f);
            }
            catch { }
            Profile.Log("=== 启动 v" + Updater.CurrentVersion + " 代号 " + Profile.Code + " 昵称 " + Profile.Nick +
                    " 管理员=" + IsElevatedText() + " 路径=" + Application.ExecutablePath + " ===");

                main = new MainForm();
                main.Tray = BuildTray();

                bool startHidden = args.Length > 0 && args[0] == "--min";
                ThreadPool.QueueUserWorkItem(delegate (object _) { AutoUpdate(); });

                if (startHidden) main.WindowState = FormWindowState.Minimized;
                WarnIfUpdateFailed();
            Application.Run(main);
            }
        }

        /// <summary>后台等「再来一次」的信号，收到就把主窗口拉出来</summary>
        static void SetupActivator()
        {
            try
            {
                EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, "VSLanPlayer.Activate.v2");
                Thread t = new Thread(delegate ()
                {
                    while (true)
                    {
                        try
                        {
                            ev.WaitOne();
                            if (main != null && !main.IsDisposed)
                            {
                                try { main.BeginInvoke((Action)ShowMain); }
                                catch { ShowMain(); }
                            }
                        }
                        catch { Thread.Sleep(500); }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception e) { Profile.Log("[单实例] 激活通道失败: " + e.Message); }
        }

        /// <summary>把内嵌的 SSH 库解出来并挂到程序集解析上（部署功能要用）</summary>
        /// <summary>上次自动更新没覆盖成功（多半是装在受保护目录），提示一次</summary>
        /// <summary>当前进程有没有管理员权限（排查 UAC 用）</summary>
        static string IsElevatedText()
        {
            try
            {
                System.Security.Principal.WindowsPrincipal p =
                    new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent());
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator) ? "是" : "否";
            }
            catch { return "?"; }
        }

        /// <summary>清掉自动更新留下的 VSLanPlayer.exe.old（上一版进程已退出，能删了）</summary>
        static void CleanUpdateLeftover()
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(Application.ExecutablePath);
                if (string.IsNullOrEmpty(dir)) return;
                foreach (string f in System.IO.Directory.GetFiles(dir, "*.old"))
                {
                    try { System.IO.File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        static void WarnIfUpdateFailed()
        {
            try
            {
                string marker = System.IO.Path.Combine(Profile.Dir, "update_failed.txt");
                if (!System.IO.File.Exists(marker)) return;
                System.IO.File.Delete(marker);
                MessageBox.Show(
                    "上次自动更新没能覆盖旧版程序（可能装在需要管理员权限的目录）。\n\n" +
                    "请用「安装器」重新安装一次，它会装到当前用户目录并自动清掉旧版。",
                    "自动更新未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        }

        static void SetupSshResolver()
        {
            string dir = null;
            try { dir = Resources.EnsureLibs(); } catch { }
            if (string.IsNullOrEmpty(dir)) { Profile.Log("[部署] 未能释放 SSH 依赖，一键导入功能不可用"); return; }
            Profile.Log("[部署] SSH 依赖目录 " + dir);
            AppDomain.CurrentDomain.AssemblyResolve += delegate (object s, ResolveEventArgs e)
            {
                try
                {
                    string simple = new AssemblyName(e.Name).Name;
                    string p = System.IO.Path.Combine(dir, simple + ".dll");
                    // 用字节加载：不受「网络位置/阻止文件」策略影响，也不锁文件
                    if (System.IO.File.Exists(p)) return Assembly.Load(System.IO.File.ReadAllBytes(p));
                }
                catch { }
                return null;
            };
        }

        static NotifyIcon BuildTray()
        {
            NotifyIcon tray = new NotifyIcon();
            // 托盘是 16x16，直接取 exe 图标会被缩放糊掉；用内嵌的多尺寸 app.ico
            try { tray.Icon = Resources.AppIcon; } catch { }
            if (tray.Icon == null)
            {
                try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { tray.Icon = SystemIcons.Application; }
            }
            tray.Text = "VSLanPlayer 联机助手";
            tray.Visible = true;

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("显示主界面", null, delegate { ShowMain(); });
            menu.Items.Add("表情按键…", null, delegate
            {
                using (EmojiForm f = new EmojiForm()) f.ShowDialog();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { Quit(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowMain(); };
            return tray;
        }

        static void ShowMain()
        {
            try
            {
                main.Show();
                main.WindowState = FormWindowState.Normal;
                main.Activate();
            }
            catch { }
        }

        static void Quit()
        {
            try
            {
                main.ReallyExit = true;
                main.Close();
            }
            catch { }
            Application.Exit();
        }

        /// <summary>静默检查更新（不打扰、失败就算了）</summary>
        static void AutoUpdate()
        {
            try
            {
                Thread.Sleep(1500);
                string cur = Updater.CurrentVersion;
                string info = Updater.CheckVersion(Profile.NodeHost, Profile.NodePort, 3000);
                if (info == null || !info.StartsWith("V|")) return;
                string[] p = info.Split('|');
                if (p.Length < 4) return;
                if (p[1] == cur) return;
                if (!Updater.IsNewer(p[1], cur))
                {
                    Profile.Log("[更新] 服务器版本 " + p[1] + " 不比本地 " + cur + " 新，跳过");
                    return;
                }
                int size;
                if (!int.TryParse(p[2], out size) || size <= 0) return;
                Profile.Log("[更新] 发现新版本 " + p[1] + "，当前 " + cur);

                // VSLAN_AUTO_UPDATE=1：不询问，直接更新（批量部署/无人值守用）
                bool autoUpdate = Environment.GetEnvironmentVariable("VSLAN_AUTO_UPDATE") == "1";
                if (!autoUpdate)
                {
                    DialogResult dr = MessageBox.Show(
                        "检测到新版本 " + p[1] + "（当前 " + cur + "）\n\n是否现在更新？更新会下载并自动重启。",
                        "发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (dr != DialogResult.Yes) return;
                }

                // 下载过程用统一进度窗，把百分比和已下字节都显示出来
                UpdateForm pg = new UpdateForm("正在更新助手", "新版本 " + p[1] + "，共 " + P.Size(size));
                pg.Begin();
                pg.Set(0, "正在下载…");
                string file = null;
                try
                {
                    file = Updater.Download(Profile.NodeHost, Profile.NodePort, size > 1 ? 0 : size, p[3],
                        delegate (int got, int total)
                        {
                            int pct = total > 0 ? (int)((long)got * 100 / total) : 0;
                            pg.Set(pct, "正在下载 " + pct + "%（" + P.Size(got) + " / " + P.Size(total) + "）");
                        });
                }
                finally { pg.Close2(); }

                if (file == null)
                {
                    MessageBox.Show("下载失败，请检查网络后再试", "更新");
                    return;
                }
                if (Updater.ApplyAndRestart(file))
                {
                    try { main.ReallyExit = true; main.Close(); } catch { }
                    Application.Exit();
                }
                else MessageBox.Show("更新失败，请手动重新安装", "更新");
            }
            catch (Exception e) { Profile.Log("[更新] 异常: " + e.Message); }
        }
    }
}
