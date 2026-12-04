using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VsLanSetup
{
    /// <summary>
    /// 死神VS火影 联机助手 —— 安装器（2.1.3 全新实现）
    ///
    ///   · 主程序是单文件，装到 C:\VSLanPlayer（可用 VSLAN_INSTALL_DIR 改）
    ///   · 游戏侧只装桥接 LANBridge.exe 到 游戏目录\assets\bridge\（协议 2）
    ///   · 老版本的东西（C:\VsGameRelay、旧快捷方式、旧防火墙规则、WireGuard 驱动、
    ///     老 LANDiscovery.* 补丁）全部清掉或挪走
    ///   · 注册到「程序和功能」，可从界面或 --uninstall 卸载
    ///   · --silent 静默安装，给远程/批量用
    /// </summary>
    internal static class Setup
    {
        const string AppName = "死神VS火影 联机助手";
        const string Publisher = "VSLanPlayer";
        const string RegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\VSLanPlayer";
        const string RegRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        // 装到用户自己的目录：全程不需要管理员，点开就不会再弹 UAC
        static string DefaultDir
        {
            get
            {
                return Path.Combine(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs"), "VSLanPlayer");
            }
        }
        const string LegacyDir1 = @"C:\VsGameRelay";
        const string LegacyDir2 = @"C:\VsLanPlayer";
        const string LegacyDir3 = @"C:\ProgramData\VSRelay";
        const string UninstallerName = "卸载_联机助手.exe";
        // 只支持这个游戏版本（游戏目录 version.json 的 version 字段）
        const string RequiredGameVersion = "3.8.8.6";

        /// <summary>读游戏版本；读不到返回 null</summary>
        static string ReadGameVersion(string gameDir)
        {
            try
            {
                if (string.IsNullOrEmpty(gameDir)) return null;
                string f = Path.Combine(gameDir, "version.json");
                if (!File.Exists(f)) return null;
                string text = File.ReadAllText(f, Encoding.UTF8);
                int i = text.IndexOf("\"version\"");
                if (i < 0) return null;
                int q1 = text.IndexOf('"', text.IndexOf(':', i) + 1);
                if (q1 < 0) return null;
                int q2 = text.IndexOf('"', q1 + 1);
                if (q2 < 0) return null;
                return text.Substring(q1 + 1, q2 - q1 - 1).Trim();
            }
            catch { return null; }
        }
        const string ClientExe = "VSLanPlayer.exe";
        const string BridgeExe = "LANBridge.exe";

        // ---- 界面 ----
        static Form form;
        static TextBox txtDir, txtGame;
        static CheckBox chkBridge, chkDesktop, chkStartMenu;
        static Label lblStatus, lblGameHint, lblVersion;
        static ProgressBar bar;
        static TextBox txtLog;
        static Button btnInstall, btnUninstall;

        static string appDir;

        static string AppDir
        {
            get
            {
                if (appDir == null)
                {
                    string env = Environment.GetEnvironmentVariable("VSLAN_INSTALL_DIR");
                    appDir = string.IsNullOrEmpty(env) ? DefaultDir : env;
                }
                return appDir;
            }
            set { appDir = value; }
        }

        static bool IsAdminPath(string dir)
        {
            try
            {
                string sys = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                return dir.StartsWith(@"C:\Program Files", StringComparison.OrdinalIgnoreCase) ||
                       dir.StartsWith(sys, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(dir.TrimEnd('\\'), @"C:\VSLanPlayer", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        static IEnumerable<string> CandidateDirs()
        {
            string env = Environment.GetEnvironmentVariable("VSLAN_INSTALL_DIR");
            if (!string.IsNullOrEmpty(env)) yield return env;
            // 已经装过就装回原处，别整出第二份
            string prev = null;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegKey))
                    if (k != null) prev = (string)k.GetValue("InstallLocation");
            }
            catch { }
            if (!string.IsNullOrEmpty(prev)) yield return prev;
            string la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string ad = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            // 助手本来就在往这里写日志，所以这个目录必然可写
            yield return Path.Combine(Path.Combine(la, "VSLanPlayer"), "app");
            yield return Path.Combine(Path.Combine(la, "Programs"), "VSLanPlayer");
            yield return Path.Combine(la, "VSLanPlayer");
            yield return Path.Combine(Path.Combine(ad, "VSLanPlayer"), "app");
            // 最后退到安装包旁边（绿色安装）
            string selfDir = null;
            try { selfDir = Path.GetDirectoryName(Application.ExecutablePath); } catch { }
            if (!string.IsNullOrEmpty(selfDir)) yield return Path.Combine(selfDir, "app");
        }

        /// <summary>真去写一下试试，别只看路径字符串</summary>
        static string TryWritable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".vs_write_test");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        /// <summary>所有候选都写不进去时，让用户自己选一个（仅界面模式）</summary>
        static string AskForFolder(Action<string> say)
        {
            if (form == null) return null;
            try
            {
                string chosen = (string)form.Invoke((Func<string>)delegate
                {
                    using (FolderBrowserDialog d = new FolderBrowserDialog())
                    {
                        d.Description = "自动挑选的目录都写不进去，请手动选一个能写的文件夹（会装成 所选文件夹\\VSLanPlayer）";
                        if (d.ShowDialog(form) != DialogResult.OK) return null;
                        return Path.Combine(d.SelectedPath, "VSLanPlayer");
                    }
                });
                if (chosen == null) return null;
                string err = TryWritable(chosen);
                if (err != null) { say("  这个目录也不行：" + err); return null; }
                say("  使用手动选择的目录：" + chosen);
                return chosen;
            }
            catch { return null; }
        }

        /// <summary>按顺序挑第一个真正可写的安装目录</summary>
        static string PickAppDir(Action<string> say)
        {
            string first = null;
            foreach (string c in CandidateDirs())
            {
                if (first == null) first = c;
                string err = TryWritable(c);
                if (err == null)
                {
                    if (say != null)
                    {
                        if (c == first) say("  安装位置：" + c);
                        else say("  默认位置写不进去（" + first + "），改用：" + c);
                    }
                    return c;
                }
                if (say != null) say("  跳过 " + c + "（" + err + "）");
            }
            if (say != null) say("  所有候选目录都写不进去（第一个是 " + first + "）");
            return null;
        }

        [STAThread]
        static void Main(string[] args)
        {
            bool silent = false, uninstall = false, cleanup = false;
            string gameArg = null;
            bool noBridge = false;
            foreach (string a in args)
            {
                if (a == "--silent" || a == "/S") silent = true;
                else if (a == "--uninstall" || a == "/U") uninstall = true;
                else if (a.StartsWith("--game=")) gameArg = a.Substring(7).Trim('"');
                else if (a == "--nobridge") noBridge = true;
                else if (a == "--cleanup") cleanup = true;
            }

            if (cleanup)
            {
                // 由安装器自己提权后回来干的活：删掉机器级旧版
                bool ok = CleanupLegacyElevated();
                Environment.Exit(ok ? 0 : 1);
                return;
            }

            if (silent)
            {
                Environment.Exit(uninstall
                    ? (UninstallWorker(true, false) ? 0 : 1)
                    : (InstallWorker(gameArg, noBridge, null, true, true) ? 0 : 1));
                return;
            }
            if (uninstall)
            {
                Application.EnableVisualStyles();
                DialogResult r = MessageBox.Show("确定要卸载 " + AppName + "？\n\n（代号和昵称会保留，下次装回来还是同一个号；游戏目录里的桥接不动）",
                    "卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                Environment.Exit(r == DialogResult.Yes && UninstallWorker(false, false) ? 0 : 1);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            BuildUi();
            // 防呆：启动就自动找游戏目录（注册表/SFX 残留/扫盘），用户不用点
            DetectGameAsync();
            // 自动查找（无需点击），找不到再让用户手动选
            Application.Run(form);
        }

        // ==================================================================
        //  界面
        // ==================================================================
        static void BuildUi()
        {
            form = new Form();
            form.Text = AppName + " 安装程序";
            form.ClientSize = new Size(680, 560);
            form.StartPosition = FormStartPosition.CenterScreen;
            form.FormBorderStyle = FormBorderStyle.FixedSingle;
            form.MaximizeBox = false;
            form.BackColor = Color.White;
            form.Font = new Font("Microsoft YaHei", 9F);

            Label t = new Label();
            t.Text = "VSLanPlayer  联机助手";
            t.Font = new Font("Microsoft YaHei", 18F, FontStyle.Bold);
            t.AutoSize = true;
            t.Location = new Point(24, 18);
            t.ForeColor = Color.FromArgb(38, 42, 48);
            form.Controls.Add(t);

            lblVersion = new Label();
            lblVersion.Text = "v" + Version + "   ·   云节点中转   ·   游戏侧只装桥接";
            lblVersion.AutoSize = true;
            lblVersion.Location = new Point(26, 56);
            lblVersion.ForeColor = Color.FromArgb(120, 128, 140);
            lblVersion.Font = new Font("Microsoft YaHei", 8.5F);
            form.Controls.Add(lblVersion);

            Panel line = new Panel();
            line.Location = new Point(0, 84);
            line.Size = new Size(680, 1);
            line.BackColor = Color.FromArgb(230, 233, 238);
            form.Controls.Add(line);

            form.Controls.Add(MkLabel("安装位置", 26, 100, true));
            txtDir = MkBox(112, 97, 400);
            txtDir.Text = AppDir;
            txtDir.ReadOnly = true;
            txtDir.TabStop = false;
            txtDir.BackColor = Color.FromArgb(247, 249, 251);
            form.Controls.Add(txtDir);
            form.Controls.Add(MkLabel("（主程序单文件，约 650 KB）", 520, 100, false));

            form.Controls.Add(MkLabel("游戏目录", 26, 138, true));
            txtGame = MkBox(112, 135, 400);
            form.Controls.Add(txtGame);

            Button findBtn = MkButton("自动查找", 520, 166, 90, 26, false);
            findBtn.Click += delegate
            {
                findBtn.Enabled = false;
                lblGameHint.Text = "正在查找（注册表 / 自解压残留 / 常见盘）…";
                Thread th = new Thread(delegate ()
                {
                    string d = DetectGame();
                    try
                    {
                        form.Invoke((MethodInvoker)delegate
                        {
                            findBtn.Enabled = true;
                            if (d != null) { txtGame.Text = d; CheckGame(); }
                            else lblGameHint.Text = "没找到，请点「浏览…」或把路径直接粘贴到上面那个框里";
                        });
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };
            form.Controls.Add(findBtn);

            // 支持直接粘贴路径：回车或失去焦点时校验
            txtGame.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; CheckGame(); }
            };
            txtGame.Leave += delegate { if (txtGame.Text.Trim().Length > 0) CheckGame(); };

            Button browse = MkButton("浏览…", 520, 134, 90, 28, false);
            browse.Click += delegate
            {
                using (FolderBrowserDialog d = new FolderBrowserDialog())
                {
                    d.Description = "选择游戏目录（里面有 Bleach vs. Naruto.exe 的那一层）";
                    if (d.ShowDialog() == DialogResult.OK) { txtGame.Text = d.SelectedPath; CheckGame(); }
                }
            };
            form.Controls.Add(browse);

            lblGameHint = MkLabel("正在查找游戏目录…", 26, 170, false);
            lblGameHint.ForeColor = Color.FromArgb(150, 156, 166);
            form.Controls.Add(lblGameHint);

            chkBridge = new CheckBox();
            chkBridge.Text = "安装游戏侧桥接（LANBridge.exe → assets\\bridge，协议 2 必需）";
            chkBridge.Location = new Point(24, 198);
            chkBridge.AutoSize = true;
            chkBridge.Checked = true;
            form.Controls.Add(chkBridge);

            chkDesktop = new CheckBox();
            chkDesktop.Text = "创建桌面快捷方式";
            chkDesktop.Location = new Point(24, 224);
            chkDesktop.AutoSize = true;
            chkDesktop.Checked = true;
            form.Controls.Add(chkDesktop);

            chkStartMenu = new CheckBox();
            chkStartMenu.Text = "创建开始菜单项";
            chkStartMenu.Location = new Point(300, 224);
            chkStartMenu.AutoSize = true;
            chkStartMenu.Checked = true;
            form.Controls.Add(chkStartMenu);

            bar = new ProgressBar();
            bar.Location = new Point(26, 262);
            bar.Size = new Size(628, 16);
            bar.Minimum = 0;
            bar.Maximum = 100;
            form.Controls.Add(bar);

            lblStatus = MkLabel("准备就绪，点「开始安装」", 26, 284, false);
            lblStatus.ForeColor = Color.FromArgb(100, 106, 116);
            form.Controls.Add(lblStatus);

            txtLog = new TextBox();
            txtLog.Location = new Point(26, 310);
            txtLog.Size = new Size(628, 150);
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            txtLog.BackColor = Color.FromArgb(249, 250, 252);
            txtLog.ForeColor = Color.FromArgb(70, 76, 84);
            txtLog.Font = new Font("Consolas", 8.5F);
            form.Controls.Add(txtLog);

            btnInstall = MkButton("开 始 安 装", 26, 498, 220, 44, true);
            btnInstall.Click += delegate { StartInstall(); };
            form.Controls.Add(btnInstall);

            btnUninstall = MkButton("卸载", 258, 498, 100, 44, false);
            btnUninstall.Enabled = File.Exists(Path.Combine(AppDir, ClientExe));
            btnUninstall.Click += delegate { DoUninstallFromUi(); };
            form.Controls.Add(btnUninstall);

            Button close = MkButton("关 闭", 554, 498, 100, 44, false);
            close.Click += delegate { form.Close(); };
            form.Controls.Add(close);

            Label foot = new Label();
            foot.Text = "装到当前用户目录，不需要管理员权限";
            foot.AutoSize = true;
            foot.Location = new Point(26, 470);
            foot.ForeColor = Color.FromArgb(176, 182, 192);
            foot.Font = new Font("Microsoft YaHei", 7.5F);
            form.Controls.Add(foot);
        }

        static Label MkLabel(string text, int x, int y, bool dark)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            l.ForeColor = dark ? Color.FromArgb(38, 42, 48) : Color.FromArgb(120, 128, 140);
            l.Font = new Font("Microsoft YaHei", dark ? 9F : 8F);
            return l;
        }

        static TextBox MkBox(int x, int y, int w)
        {
            TextBox b = new TextBox();
            b.Location = new Point(x, y);
            b.Size = new Size(w, 26);
            b.BorderStyle = BorderStyle.FixedSingle;
            b.Font = new Font("Microsoft YaHei", 9F);
            return b;
        }

        static Button MkButton(string text, int x, int y, int w, int h, bool primary)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat;
            if (primary)
            {
                b.FlatAppearance.BorderSize = 0;
                b.BackColor = Color.FromArgb(45, 127, 249);
                b.ForeColor = Color.White;
                b.Font = new Font("Microsoft YaHei", 11F, FontStyle.Bold);
            }
            else
            {
                b.FlatAppearance.BorderColor = Color.FromArgb(226, 230, 236);
                b.BackColor = Color.White;
                b.ForeColor = Color.FromArgb(38, 42, 48);
                b.Font = new Font("Microsoft YaHei", 9.5F);
            }
            b.Cursor = Cursors.Hand;
            return b;
        }

        static void Ui(Action a)
        {
            try
            {
                if (a == null) return;
                if (form == null) { a(); return; }
                if (form.IsDisposed) return;
                if (form.InvokeRequired) form.BeginInvoke(a);
                else a();
            }
            catch { }
        }

        static void Log(string s)
        {
            try
            {
                if (txtLog != null) txtLog.AppendText(s + "\r\n");
                else Console.WriteLine(s);
            }
            catch { }
        }

        static void Step(int percent, string text)
        {
            Ui(delegate ()
            {
                try
                {
                    if (percent >= 0) bar.Value = Math.Max(0, Math.Min(100, percent));
                    if (text != null) lblStatus.Text = text;
                    Application.DoEvents();
                }
                catch { }
            });
            if (text != null) Log(text);
        }

        // ==================================================================
        //  游戏目录探测
        // ==================================================================
        static bool Looks(string dir)
        {
            try
            {
                return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                       File.Exists(Path.Combine(dir, "Bleach vs. Naruto.exe"));
            }
            catch { return false; }
        }

        /// <summary>
        /// 从 WinRAR 自解压（SFX）留下的痕迹里找游戏目录：
        ///   ① HKCU\Software\WinRAR SFX\LastExtractPath   ② %TEMP%\RarSFX* 临时目录
        ///   ③ 卸载项里 DisplayIcon 指向 Bleach vs. Naruto.exe 的
        /// 找到只是候选，最终仍用 Looks() 校验里面有没有游戏 exe。
        /// </summary>
        static List<string> DetectFromSfx()
        {
            List<string> cand = new List<string>();
            try
            {
                Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\WinRAR SFX");
                if (k != null)
                {
                    object v = k.GetValue("LastExtractPath");
                    if (v != null) cand.Add(v.ToString());
                    k.Close();
                }
            }
            catch { }
            try
            {
                string tmp = Path.GetTempPath();
                foreach (string d in Directory.GetDirectories(tmp, "RarSFX*"))
                    cand.Add(d);
            }
            catch { }
            try
            {
                string[] roots = { @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
                                   @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" };
                foreach (string root in roots)
                {
                    using (Microsoft.Win32.RegistryKey u = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(root))
                    {
                        if (u == null) continue;
                        foreach (string sub in u.GetSubKeyNames())
                        {
                            using (Microsoft.Win32.RegistryKey s = u.OpenSubKey(sub))
                            {
                                if (s == null) continue;
                                object nm = s.GetValue("DisplayName");
                                object ic = s.GetValue("DisplayIcon");
                                object il = s.GetValue("InstallLocation");
                                string name = nm == null ? "" : nm.ToString();
                                bool hit = name.IndexOf("死神", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           name.IndexOf("Bleach", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           name.IndexOf("Naruto", StringComparison.OrdinalIgnoreCase) >= 0;
                                if (!hit) continue;
                                if (ic != null) cand.Add(Path.GetDirectoryName(ic.ToString().Trim('"')));
                                if (il != null) cand.Add(il.ToString().Trim('"'));
                            }
                        }
                    }
                }
            }
            catch { }
            return cand;
        }

        /// <summary>常见根目录下扫两层，找 Bleach vs. Naruto.exe（有上限，不会卡）</summary>
        static string ScanCommon()
        {
            string[] roots = { @"A:\", @"B:\", @"C:\", @"D:\", @"E:\", @"F:\", @"G:\" };
            string[] names = { "死神vs火影", "死神VS火影", "BVN", "bvn", "sihuo", "game" };
            int budget = 4000;
            foreach (string root in roots)
            {
                try { if (!Directory.Exists(root)) continue; } catch { continue; }
                List<string> level1 = new List<string>();
                try { level1.AddRange(Directory.GetDirectories(root)); } catch { }
                foreach (string d1 in level1)
                {
                    if (--budget <= 0) return null;
                    if (Looks(d1)) return d1;
                    string leaf = Path.GetFileName(d1);
                    bool nameHit = false;
                    foreach (string n in names) if (leaf.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) { nameHit = true; break; }
                    if (!nameHit) continue;
                    List<string> level2 = new List<string>();
                    try { level2.AddRange(Directory.GetDirectories(d1)); } catch { }
                    foreach (string d2 in level2)
                    {
                        if (--budget <= 0) return null;
                        if (Looks(d2)) return d2;
                    }
                }
            }
            return null;
        }

        /// <summary>沿用助手上次手动选过的目录（%LOCALAPPDATA%\VSLanPlayer\profile.ini 里的 game=），再按 SFX 痕迹和常见盘兜底</summary>
        static string DetectGame()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("VSLAN_GAME_DIR");
                if (Looks(env)) return env;
                string cfg = Path.Combine(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "VSLanPlayer"), "profile.ini");
                if (File.Exists(cfg))
                {
                    foreach (string line in File.ReadAllLines(cfg, Encoding.UTF8))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        if (line.Substring(0, eq).Trim().ToLowerInvariant() != "game") continue;
                        string v = line.Substring(eq + 1).Trim();
                        if (Looks(v)) return v;
                    }
                }
            }
            catch { }

            // 自解压（WinRAR SFX）留下的痕迹
            try
            {
                foreach (string c in DetectFromSfx())
                    if (Looks(c)) return c;
            }
            catch { }

            // 最后兜底：常见盘两层内扫一遍
            try { return ScanCommon(); } catch { }
            return null;
        }
        static void DetectGameAsync()
        {
            Thread t = new Thread(delegate ()
            {
                string d = DetectGame();
                Ui(delegate ()
                {
                    if (d != null) txtGame.Text = d;
                    CheckGame();
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        static void CheckGame()
        {
            if (lblGameHint == null) return;
            string p = txtGame.Text.Trim();
            if (p.Length == 0)
            {
                lblGameHint.Text = "请点「浏览…」选择游戏目录（里面有 Bleach vs. Naruto.exe 的那一层）；也可以不装桥接。";
                lblGameHint.ForeColor = Color.FromArgb(214, 138, 20);
            }
            else if (Looks(p))
            {
                string ver = ReadGameVersion(p);
                bool has = File.Exists(Path.Combine(Path.Combine(Path.Combine(p, "assets"), "bridge"), BridgeExe));
                if (ver == null)
                {
                    lblGameHint.Text = "已找到游戏，但读不到 version.json（版本未知）；" +
                                       (has ? "桥接已存在" : "安装时会写入桥接");
                    lblGameHint.ForeColor = Color.FromArgb(214, 138, 20);
                }
                else if (ver != RequiredGameVersion)
                {
                    lblGameHint.Text = "这个目录是 " + ver + "，本助手只支持 " + RequiredGameVersion +
                                       "：请点「浏览…」换成 " + RequiredGameVersion + " 那一份，或先升级游戏";
                    lblGameHint.ForeColor = Color.FromArgb(206, 62, 62);
                }
                else
                {
                    lblGameHint.Text = "已找到游戏 " + ver + (has ? "，桥接已存在（会覆盖为新版）" : "，安装时会写入桥接");
                    lblGameHint.ForeColor = Color.FromArgb(24, 150, 88);
                }
            }
            else
            {
                lblGameHint.Text = "这个目录里没有 Bleach vs. Naruto.exe，请重新选";
                lblGameHint.ForeColor = Color.FromArgb(206, 62, 62);
            }
            try { if (chkBridge != null) chkBridge.Checked = Looks(p); } catch { }
        }

        // ==================================================================
        //  安装
        // ==================================================================
        static void StartInstall()
        {
            btnInstall.Enabled = false;
            btnUninstall.Enabled = false;
            txtLog.Clear();
            string game = txtGame.Text.Trim();
            bool wantBridge = chkBridge.Checked && Looks(game);
            bool desktop = chkDesktop.Checked;
            bool startMenu = chkStartMenu.Checked;

            Thread t = new Thread(delegate ()
            {
                bool ok = InstallWorker(game, !wantBridge, delegate (string s) { Log(s); }, desktop, startMenu);
                Ui(delegate ()
                {
                    if (ok)
                    {
                        lblStatus.Text = "安装完成，正在启动助手…";
                        lblStatus.ForeColor = Color.FromArgb(24, 150, 88);
                        bar.Value = 100;
                        btnUninstall.Enabled = true;
                    }
                    else
                    {
                        lblStatus.Text = "安装失败，看上面的日志";
                        lblStatus.ForeColor = Color.FromArgb(206, 62, 62);
                        btnInstall.Enabled = true;
                    }
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        static bool InstallWorker(string game, bool skipBridge, Action<string> log, bool desktop, bool startMenu)
        {
            Action<string> say = log ?? delegate (string s) { Console.WriteLine(s); };
            try
            {
                say("=== " + AppName + " " + Version + " 安装开始 ===");
                say("本助手要求的游戏版本：" + RequiredGameVersion + "（游戏目录 version.json 里的 version）");

                Step(5, "结束正在运行的旧进程");
                KillAll("VSLanPlayer");
                KillAll("VsRelayUI");
                KillAll("VsRelayUI_Dev");
                KillAll("LANBridge");

                Step(15, "清理老版本残留");
                CleanLegacy(say);
                EnsureLegacyGone(say);

                Step(22, "选择安装位置");
                string picked = PickAppDir(say);
                if (picked == null) picked = AskForFolder(say);
                if (picked == null) throw new Exception("没有可写的安装目录：请把安装包换到有写权限的文件夹，或以管理员身份运行安装器");
                AppDir = picked;
                Ui(delegate () { try { if (txtDir != null) txtDir.Text = AppDir; } catch { } });

                Step(30, "写入主程序");
                Directory.CreateDirectory(AppDir);
                Extract("VSLanPlayer.exe", Path.Combine(AppDir, ClientExe));
                say("  主程序 → " + Path.Combine(AppDir, ClientExe));

                Step(50, "处理游戏侧桥接");
                if (!skipBridge)
                {
                    if (game == null) game = DetectGame();
                    if (Looks(game))
                    {
                        // 版本门：只给指定版本的游戏装桥接
                        string gameVer = ReadGameVersion(game);
                        say("  检测到游戏版本：" + (gameVer ?? "未知（游戏目录没有 version.json）"));
                        if (gameVer != null && gameVer != RequiredGameVersion)
                        {
                            say("  !! 游戏版本是 " + gameVer + "，本助手只支持 " + RequiredGameVersion + "：不安装桥接");
                            say("     " + RequiredGameVersion + " 和旧版不只是主程序不同（角色等内容也不一样），");
                            say("     助手不能替你更新游戏：请先用游戏自带的更新（或到 bvn-sports.com 下最新版）");
                            say("     把游戏装到 " + RequiredGameVersion + "，再回来点「安装桥接」。");
                            Ui(delegate ()
                            {
                                try
                                {
                                    lblGameHint.Text = "游戏版本 " + gameVer + "：请先把游戏更新到 " + RequiredGameVersion + " 再装桥接（助手不会替你更新游戏）";
                                    lblGameHint.ForeColor = Color.FromArgb(206, 62, 62);
                                }
                                catch { }
                            });
                            say("  桥接 → 已跳过（版本不符）");
                        }
                        else
                        {
                            // 游戏目录可能没权限（装在受保护盘 / 只读），桥接失败不能挡住助手安装
                            try
                            {
                                string bridgeDir = Path.Combine(Path.Combine(game, "assets"), "bridge");
                                Directory.CreateDirectory(bridgeDir);
                                string dst = Path.Combine(bridgeDir, BridgeExe);
                                if (File.Exists(dst)) { try { File.Copy(dst, dst + ".bak", true); } catch { } }
                                Extract("LANBridge.exe", dst);
                                say("  桥接 → " + dst + "（" + new FileInfo(dst).Length + " B）");
                                RetireOldPatch(bridgeDir, say);
                            }
                            catch (Exception be)
                            {
                                say("  !! 桥接写入失败（不影响助手本体）：" + be.Message);
                                say("     装完后可以在助手界面点「安装桥接」重试，或以管理员身份重装。");
                            }
                        }
                    }
                    else say("  跳过：没有指定游戏目录（装完打开助手，点「安装桥接」手动选一次即可）");
                }
                else say("  跳过：没有勾选安装桥接");

                Step(65, "复制卸载程序");
                string me = Application.ExecutablePath;
                string uninst = Path.Combine(AppDir, UninstallerName);
                if (!string.Equals(me, uninst, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Copy(me, uninst, true); Unblock(uninst); } catch (Exception e) { say("  卸载程序复制失败（不影响使用）：" + e.Message); }
                }

                Step(72, "解除文件锁定标记");
                try
                {
                    foreach (string f in Directory.GetFiles(AppDir, "*.exe")) Unblock(f);
                    say("  已解除下载锁定标记（不会再弹「无法验证发布者」）");
                }
                catch { }

                Step(78, "创建快捷方式");
                if (desktop) MakeShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk", say);
                if (startMenu) MakeShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk", say);

                Step(90, "注册卸载信息");
                RegisterUninstall();

                Step(100, "启动助手");
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(AppDir, ClientExe));
                    psi.WorkingDirectory = AppDir;
                    Process.Start(psi);
                    say("  已启动");
                }
                catch (Exception e) { say("  启动失败：" + e.Message); }

                say("=== 安装完成 ===");
                return true;
            }
            catch (Exception e)
            {
                say("!! 安装失败：" + e.Message);
                return false;
            }
        }

        static void CleanLegacy(Action<string> say)
        {
            foreach (string dir in new string[] { LegacyDir1, LegacyDir2, LegacyDir3 })
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(AppDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        say("  跳过 " + dir + "（就是当前安装目录）");
                        continue;
                    }
                    bool ours = File.Exists(Path.Combine(dir, "VsRelayUI.exe")) ||
                                File.Exists(Path.Combine(dir, "VSLanPlayer.exe")) ||
                                File.Exists(Path.Combine(dir, "VsRelay.exe"));
                    if (!ours) { say("  跳过 " + dir + "（不是本产品的目录）"); continue; }
                    Directory.Delete(dir, true);
                    say("  删除旧目录 " + dir);
                }
                catch (Exception e)
                {
                    say("  旧目录删不掉（没有管理员权限，可手动删除）：" + e.Message);
                }
            }

            CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), say);
            CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), say);
            CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs), say);

            try
            {
                string ps = "Get-NetFirewallRule -ErrorAction SilentlyContinue | " +
                            "Where-Object { $_.DisplayName -match 'VsRelay|LANDiscovery|BlockRadminBroadcast' } | " +
                            "Remove-NetFirewallRule -ErrorAction SilentlyContinue";
                Run("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"", 6000);
                say("  旧防火墙规则已清理");
            }
            catch { }

            // 下面这些是 1.x 时代的残留，清理需要管理员权限；
            // 装到用户目录后安装器不再申请提权（否则又弹 UAC），所以只提示不执行
            try
            {
                string wgDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard");
                if (Directory.Exists(wgDir))
                    say("  提示：检测到旧版 WireGuard（1.x 用过），如需清理请手动卸载");
            }
            catch { }

            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegRoot, true))
                    if (k != null) k.DeleteSubKeyTree("VsRelay", false);
                using (RegistryKey k2 = Registry.CurrentUser.OpenSubKey(RegRoot, true))
                    if (k2 != null) k2.DeleteSubKeyTree("VSLanPlayer", false);
            }
            catch { }
        }

        /// <summary>当前进程是不是管理员</summary>
        static bool IsElevated
        {
            get
            {
                try
                {
                    WindowsPrincipal p = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                    return p.IsInRole(WindowsBuiltInRole.Administrator);
                }
                catch { return false; }
            }
        }

        /// <summary>还能找到哪些「需要管理员权限」才能清的旧版残留</summary>
        static List<string> LegacyLeftovers()
        {
            List<string> found = new List<string>();
            foreach (string d in new string[] { LegacyDir1, LegacyDir2, LegacyDir3 })
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    if (string.Equals(Path.GetFullPath(d).TrimEnd('\\'), Path.GetFullPath(AppDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(Path.Combine(d, "VsRelayUI.exe")) || File.Exists(Path.Combine(d, "VSLanPlayer.exe")))
                        found.Add(d);
                }
                catch { }
            }
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegRoot))
                {
                    if (k != null)
                    {
                        foreach (string name in k.GetSubKeyNames())
                            if (name == "VSLanPlayer" || name == "VsRelay") { found.Add("HKLM:" + name); break; }
                    }
                }
            }
            catch { }
            return found;
        }

        /// <summary>旧版残留清不干净时，弹一次 UAC 让管理员来清（用户拒绝就跳过，不影响本次安装）</summary>
        static void EnsureLegacyGone(Action<string> say)
        {
            List<string> left = LegacyLeftovers();
            if (left.Count == 0) return;
            string list = "";
            foreach (string s in left) list += (list.Length == 0 ? "" : "、") + s;
            if (IsElevated)
            {
                say("  以管理员权限继续清理：" + list);
                CleanupLegacyElevated();
                return;
            }
            say("  发现需要管理员的旧版残留：" + list);
            say("  即将弹一次「用户账户控制」让管理员清理（只此一次；点否也能继续装）");
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "--cleanup");
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process p = Process.Start(psi);
                if (p != null && p.WaitForExit(120000)) say("  管理员清理完成");
                else say("  管理员清理超时");
            }
            catch (Exception e)
            {
                say("  已跳过提权清理（" + e.Message + "），旧版目录可手动删除");
            }
            List<string> after = LegacyLeftovers();
            if (after.Count > 0) say("  仍有残留：" + string.Join("、", after.ToArray()));
        }

        /// <summary>--cleanup 模式：只干「需要管理员」的旧版清理</summary>
        static bool CleanupLegacyElevated()
        {
            Action<string> say = delegate (string s) { Console.WriteLine(s); };
            try
            {
                KillAll("VSLanPlayer");
                KillAll("VsRelayUI");
                KillAll("VsRelayUI_Dev");
                KillAll("LANDiscovery");
                foreach (string dir in new string[] { LegacyDir1, LegacyDir2, LegacyDir3 })
                {
                    try
                    {
                        if (!Directory.Exists(dir)) continue;
                        if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(AppDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                        bool ours = File.Exists(Path.Combine(dir, "VsRelayUI.exe")) ||
                                    File.Exists(Path.Combine(dir, "VSLanPlayer.exe")) ||
                                    File.Exists(Path.Combine(dir, "VsRelay.exe"));
                        if (!ours) continue;
                        Directory.Delete(dir, true);
                        say("removed " + dir);
                    }
                    catch (Exception e) { say("cannot remove " + dir + ": " + e.Message); }
                }
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegRoot, true))
                    {
                        if (k != null)
                        {
                            k.DeleteSubKeyTree("VSLanPlayer", false);
                            k.DeleteSubKeyTree("VsRelay", false);
                        }
                    }
                    say("removed HKLM uninstall keys");
                }
                catch (Exception e) { say("cannot remove HKLM keys: " + e.Message); }
                // 公共桌面/开始菜单里指向旧目录的快捷方式
                foreach (string d in new string[] {
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms) })
                {
                    try
                    {
                        if (!Directory.Exists(d)) continue;
                        foreach (string f in Directory.GetFiles(d, "*联机助手*.lnk", SearchOption.AllDirectories))
                        {
                            try { File.Delete(f); say("removed " + f); } catch { }
                        }
                    }
                    catch { }
                }
                return LegacyLeftovers().Count == 0;
            }
            catch (Exception e)
            {
                say("cleanup failed: " + e.Message);
                return false;
            }
        }

        static void CleanShortcut(string dir, Action<string> say)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (string f in Directory.GetFiles(dir, "*联机助手*.lnk"))
                {
                    try { File.Delete(f); say("  删除旧快捷方式 " + Path.GetFileName(f)); } catch { }
                }
            }
            catch { }
        }

        /// <summary>老版本的文本协议补丁（LANDiscovery.*）直接删掉：现在只走桥接</summary>
        static void RetireOldPatch(string bridgeDir, Action<string> say)
        {
            try
            {
                int killed = 0;
                foreach (string name in new string[] { "LANDiscovery.exe", "LANDiscovery.exe.bak", "LANDiscovery.exe.old", "LANDiscovery.log" })
                {
                    string src = Path.Combine(bridgeDir, name);
                    if (!File.Exists(src)) continue;
                    File.Delete(src);
                    killed++;
                }
                string junk = Path.Combine(bridgeDir, "_old_lan_discovery");
                if (Directory.Exists(junk)) { Directory.Delete(junk, true); killed++; }
                if (killed > 0) say("  已删除旧协议文件 " + killed + " 项");
            }
            catch { }
        }

        // ==================================================================
        //  卸载
        // ==================================================================
        static void DoUninstallFromUi()
        {
            DialogResult r = MessageBox.Show(form,
                "确定要卸载 " + AppName + "？\n\n代号和昵称会保留（下次装回来还是同一个号）。\n游戏目录里的桥接不会动。",
                "卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            btnInstall.Enabled = false;
            btnUninstall.Enabled = false;
            Thread t = new Thread(delegate ()
            {
                bool ok = UninstallWorker(false, false);
                Ui(delegate ()
                {
                    lblStatus.Text = ok ? "已卸载，可以关掉这个窗口" : "卸载没完全成功，看日志";
                    lblStatus.ForeColor = ok ? Color.FromArgb(24, 150, 88) : Color.FromArgb(206, 62, 62);
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        static bool UninstallWorker(bool silent, bool deleteProfile)
        {
            Action<string> say = silent ? delegate (string s) { Console.WriteLine(s); } : (Action<string>)Log;
            try
            {
                say("=== 卸载开始 ===");
                // 装在哪以注册表记录的为准，否则可能删错目录
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegKey))
                    {
                        string loc = k == null ? null : (string)k.GetValue("InstallLocation");
                        if (!string.IsNullOrEmpty(loc)) AppDir = loc;
                    }
                }
                catch { }
                KillAll("VSLanPlayer");
                KillAll("LANBridge");

                say("删除快捷方式");
                CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), say);
                CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), say);
                CleanShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs), say);

                say("清理旧版残留");
                EnsureLegacyGone(say);

                say("删除注册项");
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegRoot, true))
                        if (k != null) k.DeleteSubKeyTree("VSLanPlayer", false);
                }
                catch { }

                if (deleteProfile)
                {
                    try
                    {
                        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VSLanPlayer");
                        if (Directory.Exists(profile)) { Directory.Delete(profile, true); say("  配置已删除（代号会重新生成）"); }
                    }
                    catch { }
                }
                else say("  保留配置（代号/昵称）");

                string dir = AppDir;
                if (Directory.Exists(dir))
                {
                    // 批处理放哪都行，TEMP 写不进去就退到安装目录旁边
                    string bat = null;
                    foreach (string cand in new string[] {
                        Path.Combine(Path.GetTempPath(), "vslan_uninst.bat"),
                        Path.Combine(Path.GetDirectoryName(dir.TrimEnd('\\')) ?? ".", "vslan_uninst.bat"),
                        Path.Combine(Path.GetDirectoryName(dir.TrimEnd('\\')) ?? ".", "vslan_uninst_" + DateTime.Now.Ticks + ".bat") })
                    {
                        try
                        {
                            File.WriteAllText(cand, "@echo off\r\n", Encoding.Default);
                            bat = cand;
                            break;
                        }
                        catch { }
                    }
                    if (bat == null) { try { Directory.Delete(dir, true); say("  已直接删除安装目录"); return true; } catch (Exception de) { say("  删除失败：" + de.Message); return false; } }
                    string script =
                        "@echo off\r\n" +
                        "ping 127.0.0.1 -n 3 >nul\r\n" +
                        "rmdir /s /q \"" + dir + "\" 2>nul\r\n" +
                        "del \"%~f0\"\r\n";
                    File.WriteAllText(bat, script, Encoding.Default);
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"");
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        Process.Start(psi);
                    }
                    catch { try { Directory.Delete(dir, true); } catch { } }
                    say("  安装目录已安排删除：" + dir);
                }

                say("=== 卸载完成 ===");
                return true;
            }
            catch (Exception e)
            {
                say("!! 卸载失败：" + e.Message);
                return false;
            }
        }

        // ==================================================================
        //  杂活
        // ==================================================================
        static string Version
        {
            get
            {
                try
                {
                    string v = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion;
                    return string.IsNullOrEmpty(v) ? "2.1.3" : v;
                }
                catch { return "2.1.3"; }
            }
        }

        static void KillAll(string name)
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        static void Run(string exe, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process p = Process.Start(psi);
                p.WaitForExit(timeoutMs);
            }
            catch { }
        }

        static void MakeShortcut(string dir, string name, Action<string> say)
        {
            string lnk = null;
            try
            {
                Directory.CreateDirectory(dir);
                lnk = Path.Combine(dir, name);
                string target = Path.Combine(AppDir, ClientExe);
                Type shT = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(shT);
                object sc = shT.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                shT.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                shT.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { AppDir });
                shT.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { AppName });
                shT.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                shT.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                say("  快捷方式 → " + lnk);
            }
            catch (Exception e)
            {
                string why = e.Message;
                for (Exception i = e.InnerException; i != null; i = i.InnerException) why = i.Message;
                // COM 偶尔抽风：退回用 PowerShell 建
                if (!MakeShortcutWithPowerShell(lnk, say))
                    say("  快捷方式创建失败：" + why);
            }
        }

        static bool MakeShortcutWithPowerShell(string lnk, Action<string> say)
        {
            if (lnk == null) return false;
            try
            {
                string target = Path.Combine(AppDir, ClientExe);
                string ps =
                    "$s = (New-Object -ComObject WScript.Shell).CreateShortcut('" + lnk.Replace("'", "''") + "'); " +
                    "$s.TargetPath = '" + target.Replace("'", "''") + "'; " +
                    "$s.WorkingDirectory = '" + AppDir.Replace("'", "''") + "'; " +
                    "$s.IconLocation = '" + (target + ",0").Replace("'", "''") + "'; " +
                    "$s.Save(); if (Test-Path '" + lnk.Replace("'", "''") + "') { exit 0 } else { exit 1 }";
                if (RunExit("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"", 20000) == 0)
                {
                    say("  快捷方式 → " + lnk);
                    return true;
                }
            }
            catch { }
            return false;
        }

        static int RunExit(string exe, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process p = Process.Start(psi);
                if (!p.WaitForExit(timeoutMs)) return -1;
                return p.ExitCode;
            }
            catch { return -1; }
        }

        static void RegisterUninstall()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegKey))
                {
                    if (k == null) return;
                    string main = Path.Combine(AppDir, ClientExe);
                    k.SetValue("DisplayName", AppName);
                    k.SetValue("DisplayVersion", Version);
                    k.SetValue("Publisher", Publisher);
                    k.SetValue("DisplayIcon", main + ",0");
                    k.SetValue("InstallLocation", AppDir);
                    k.SetValue("UninstallString", "\"" + Path.Combine(AppDir, UninstallerName) + "\" --uninstall");
                    k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    try { k.SetValue("EstimatedSize", (int)(new FileInfo(main).Length / 1024), RegistryValueKind.DWord); }
                    catch { }
                }
            }
            catch { }
        }

        static byte[] Read(string suffix)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string n in asm.GetManifestResourceNames())
            {
                bool hit = n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                           n.EndsWith(suffix + ".gz", StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
                using (Stream s = asm.GetManifestResourceStream(n))
                {
                    if (s == null) continue;
                    if (n.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
                    {
                        using (System.IO.Compression.GZipStream gz =
                            new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress))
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
            return null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFileW(string path);

        /// <summary>去掉「来自网络」标记：否则装好的程序每次双击都会弹「无法验证发布者」</summary>
        static void Unblock(string path)
        {
            try { if (File.Exists(path)) DeleteFileW(path + ":Zone.Identifier"); } catch { }
        }

        static void Extract(string resSuffix, string dst)
        {
            byte[] data = Read(resSuffix);
            if (data == null) throw new Exception("安装包缺少 " + resSuffix);
            string tmp = dst + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(dst)) { try { File.Delete(dst); } catch { } }
            File.Move(tmp, dst);
            Unblock(dst);
        }
    }
}
