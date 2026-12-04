using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using Timer = System.Windows.Forms.Timer;
using System.Windows.Forms;

namespace VsLan
{
    internal class MainForm : Form
    {
        // ---- 组件 ----
        readonly RelayClient relay = new RelayClient();
        readonly ControlClient ctrl = new ControlClient();
        readonly BridgeServer bridge = new BridgeServer();
        readonly GameProtocol game = new GameProtocol();
        OverlayForm overlay;
        KeyHook hook;

        List<NodeInfo> nodes = new List<NodeInfo>();
        NodeInfo currentNode;

        // ---- 控件 ----
        AntdUI.Label lblHead, lblVer, lblState;
        AntdUI.Input txtCode, txtNick, txtPeer;
        AntdUI.Button btnCopy, btnPair, btnBreak;
        AntdUI.Label lblConn, lblConnSub, lblTraffic, lblBridge, lblGameState;
        AntdUI.Label lblSponsor;
        AntdUI.Button btnSponsor;
        ListView lvNodes;
        AntdUI.Button btnImport, btnRefresh;
        AntdUI.Input txtLog;
        CheckBox chkSimple;
        Timer uiTimer;

        volatile string pendingPeer = "";
        DateTime pendingAt = DateTime.MinValue;
        DateTime nickTyping = DateTime.MinValue;
        string nickPending = null;
        bool confirmShowing = false;

        // ---- 选路协商 ----
        readonly System.Threading.ManualResetEvent planReceived = new System.Threading.ManualResetEvent(false);
        string peerPlanRaw = "";
        bool planRunning = false;
        string planMigrateTo = "";      // 迁移目标 host:port，用于自动同意重连后的配对
        DateTime lastSwitchBack = DateTime.MinValue;

        public bool ReallyExit = false;
        public NotifyIcon Tray;
        bool gameSeen = false;
        volatile bool gameAliveCache = false;
        long lastAliveAt = 0;

        public MainForm()
        {
            try { Icon = Resources.AppIcon; } catch { }
            BuildUi();
            WireRelay();
            WireGame();
            LoadNodes();

            overlay = new OverlayForm();
            overlay.Show();
            overlay.Hide();
            hook = new KeyHook();
            hook.OnEmojiKey += delegate (int idx) { OnEmoji(idx); };
            hook.Install();

            Shown += delegate { Boot(); };
            FormClosing += OnFormClosing;

            // 枚举全部进程很慢（几百毫秒到几秒），放到后台线程，UI 只读缓存
            System.Threading.Thread dog = new System.Threading.Thread(delegate ()
            {
                while (true)
                {
                    bool alive = false;
                    try { alive = GameWindow.GameAlive(); } catch { }
                    gameAliveCache = alive;
                    if (alive) lastAliveAt = DateTime.Now.Ticks;
                    System.Threading.Thread.Sleep(3000);
                }
            });
            dog.IsBackground = true;
            dog.Start();
        }

        // ==================================================================
        //  界面
        // ==================================================================
        void BuildUi()
        {
            Text = "VSLanPlayer 联机助手";
            ClientSize = new Size(1000, 672);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Style.Bg;
            Font = Style.FontUI;
            DoubleBuffered = true;

            lblHead = Style.Label("VSLanPlayer  联机助手", 22, 16, Style.Text,
                new Font("Microsoft YaHei", 17F, FontStyle.Bold));
            Controls.Add(lblHead);
            lblVer = Style.Label("v" + Updater.CurrentVersion, 320, 30, Style.Muted, Style.FontSmall);
            Controls.Add(lblVer);
            AntdUI.Label sub = Style.Label("云节点中转 · 游戏内直接接管收发 · 填对方代号即可联机", 24, 52, Style.Muted, Style.FontSmall);
            Controls.Add(sub);

            // 赞助：左边一行灰字 + 一个小按钮，都跟着「已连接」右侧对齐
            lblSponsor = Style.Label("苦逼高中生要没钱买咖啡了\n可以赞助一点助力开发吗", 380, 20, Style.Muted,
                new Font("Microsoft YaHei", 7.5F));
            lblSponsor.AutoSize = false;
            lblSponsor.Size = new Size(190, 36);
            lblSponsor.TextAlign = ContentAlignment.MiddleRight;
            lblSponsor.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            lblSponsor.Cursor = Cursors.Hand;
            lblSponsor.Click += delegate { ShowSponsor(); };
            Controls.Add(lblSponsor);

            btnSponsor = new AntdUI.Button();
            btnSponsor.Text = "赞助开发";
            btnSponsor.Location = new Point(578, 25);
            btnSponsor.Size = new Size(96, 25);
            btnSponsor.BackColor = Color.FromArgb(255, 248, 232);
            btnSponsor.ForeColor = Color.FromArgb(176, 122, 20);
            btnSponsor.Font = new Font("Microsoft YaHei", 8.5F);
            btnSponsor.Cursor = Cursors.Hand;
            btnSponsor.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSponsor.Click += delegate { ShowSponsor(); };
            Controls.Add(btnSponsor);

            lblState = Style.Label("● 正在启动…", 690, 26, Style.Muted, Style.FontUI);
            lblState.AutoSize = false;
            lblState.Size = new Size(290, 24);
            lblState.TextAlign = ContentAlignment.MiddleRight;
            lblState.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(lblState);

            ToolTip tipState = new ToolTip();
            tipState.SetToolTip(lblState, "这里只表示云节点连接状态；\n对局延迟看左侧，节点延迟看右侧服务器栏。");

            Panel line = new Panel();
            line.Location = new Point(0, 80);
            line.Size = new Size(1000, 1);
            line.BackColor = Style.Line;
            line.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(line);

            BuildLeft();
            BuildRight();
            BuildBottom();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitToScreen();
            EmojiArt.EnsureDefaults();
            AskGameDirOnStart();
            EmojiTestHook();
            SponsorTestHook();
        }

        /// <summary>小屏幕/高缩放时整窗缩到工作区内，避免右侧跑到屏幕外</summary>
        void FitToScreen()
        {
            try
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int maxW = wa.Width - 16;
                int maxH = wa.Height - 56;

                int v;
                if (int.TryParse(Environment.GetEnvironmentVariable("VSLAN_UI_MAXW"), out v) && v > 320) maxW = v;
                if (int.TryParse(Environment.GetEnvironmentVariable("VSLAN_UI_MAXH"), out v) && v > 240) maxH = v;

                // 系统缩放 125%/150% 时，按 DPI 比例整体放大，避免控件框不变而文字变大导致重叠
                float dpiK = 1f;
                try
                {
                    using (Graphics g = CreateGraphics())
                        dpiK = g.DpiX / 96f;
                    if (dpiK > 1.01f || dpiK < 0.99f)
                    {
                        Scale(new SizeF(dpiK, dpiK));
                        Profile.Log("[界面] DPI 缩放 " + dpiK.ToString("0.00") + "x → " + Width + "x" + Height);
                    }
                }
                catch { dpiK = 1f; }

                float k = 1f;
                if (Width > maxW) k = Math.Min(k, (float)maxW / Width);
                if (Height > maxH) k = Math.Min(k, (float)maxH / Height);
                if (k < 0.999f)
                {
                    Scale(new SizeF(k, k));
                    Profile.Log("[界面] 可用区 " + wa.Width + "x" + wa.Height +
                                "，整窗缩放 " + k.ToString("0.00") + " → " + Width + "x" + Height);
                }
                Location = new Point(wa.X + Math.Max(0, (wa.Width - Width) / 2),
                                     wa.Y + Math.Max(0, (wa.Height - Height) / 2));
            }
            catch (Exception e) { Profile.Log("[界面] 适配失败: " + e.Message); }
        }

        void BuildLeft()
        {
            Panel card = Style.CardPanel(20, 96, 588, 296);
            Controls.Add(card);

            card.Controls.Add(Style.Label("我的代号（发给对方）", 20, 14, Style.Muted, Style.FontSmall));
            txtCode = Style.Box(20, 36, 196, 40);
            txtCode.ReadOnly = true;
            txtCode.Font = Style.FontMono;
            txtCode.TextAlign = HorizontalAlignment.Center;
            txtCode.BackColor = Color.FromArgb(244, 246, 250);
            card.Controls.Add(txtCode);

            btnCopy = Style.Ghost("复制", 224, 38, 62, 36);
            btnCopy.Click += delegate
            {
                try { Clipboard.SetText(txtCode.Text); Log("代号已复制到剪贴板"); } catch { }
            };
            card.Controls.Add(btnCopy);

            card.Controls.Add(Style.Label("昵称（对方能看到）", 306, 14, Style.Muted, Style.FontSmall));
            txtNick = Style.Box(306, 38, 256, 32);
            txtNick.MaxLength = 12;
            txtNick.TextChanged += delegate
            {
                nickPending = txtNick.Text.Trim();
                nickTyping = DateTime.Now;
            };
            txtNick.Leave += delegate { ApplyNick(); };
            card.Controls.Add(txtNick);

            Panel sep = new Panel();
            sep.Location = new Point(20, 90);
            sep.Size = new Size(548, 1);
            sep.BackColor = Style.Line;
            card.Controls.Add(sep);

            card.Controls.Add(Style.Label("对方代号（对方界面上那串）", 20, 104, Style.Muted, Style.FontSmall));
            txtPeer = Style.Box(20, 126, 196, 40);
            txtPeer.Font = Style.FontMono;
            txtPeer.TextAlign = HorizontalAlignment.Center;
            txtPeer.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; DoPair(); }
            };
            card.Controls.Add(txtPeer);

            btnPair = Style.Primary("请求联机", 224, 126, 128, 40);
            btnPair.Click += delegate { DoPair(); };
            card.Controls.Add(btnPair);

            btnBreak = Style.Ghost("断开", 360, 126, 78, 38);
            btnBreak.Click += delegate
            {
                lastManualBreak = DateTime.Now;
                if (ctrl.Running) ctrl.Unpair(); else relay.Unpair();
                // 本地状态也要清：否则界面还停在"已配对"（控制面那边已经解除了）
                relay.Paired = false;
                relay.PeerCode = ""; relay.PeerNick = "";
                if (ctrl != null) { ctrl.Paired = false; }
                pendingPeer = "";
                Log("已断开与对方的会话");
                RefreshUi();
            };
            card.Controls.Add(btnBreak);

            lblConn = Style.Label("空闲", 20, 184, Style.Text, new Font("Microsoft YaHei", 14F, FontStyle.Bold));
            card.Controls.Add(lblConn);

            lblConnSub = Style.Label("填对方代号后点「请求联机」，对方同意即可", 20, 216, Style.Muted, Style.FontSmall);
            card.Controls.Add(lblConnSub);

            lblTraffic = Style.Label("↑ 0 B    ↓ 0 B", 20, 240, Style.Muted, Style.FontSmall);
            card.Controls.Add(lblTraffic);

            lblGameState = Style.Label("游戏：未接入", 20, 262, Style.Muted, Style.FontSmall);
            card.Controls.Add(lblGameState);

            lblBridge = Style.Label("桥接：等待游戏启动", 306, 262, Style.Muted, Style.FontSmall);
            card.Controls.Add(lblBridge);

            AntdUI.Label tip = Style.Label(
                "怎么联机：\r\n" +
                "① 把「我的代号」发给朋友\r\n" +
                "② 两边分别填对方的代号，对方点同意\r\n" +
                "③ 一方建房，另一方刷新房间列表",
                306, 176, Style.Muted, Style.FontSmall);
            tip.AutoSize = false;
            tip.Size = new Size(266, 80);
            card.Controls.Add(tip);
        }

        void BuildRight()
        {
            Panel card = Style.CardPanel(620, 96, 360, 296);
            card.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            Controls.Add(card);

            card.Controls.Add(Style.Label("服务器", 16, 12, Style.Text,
                new Font("Microsoft YaHei", 10F, FontStyle.Bold)));
            btnRefresh = Style.Ghost("测速刷新", 244, 8, 100, 26);
            btnRefresh.Font = Style.FontSmall;
            btnRefresh.Click += delegate { LoadNodes(); };
            card.Controls.Add(btnRefresh);

            lvNodes = new ListView();
            lvNodes.Location = new Point(16, 40);
            lvNodes.Size = new Size(328, 168);
            lvNodes.View = View.Details;
            lvNodes.FullRowSelect = true;
            lvNodes.MultiSelect = false;
            lvNodes.HideSelection = false;
            lvNodes.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvNodes.BackColor = Color.White;
            lvNodes.Font = Style.FontUI;
            lvNodes.Columns.Add("节点", 168);
            lvNodes.Columns.Add("延迟", 92);
            lvNodes.DoubleClick += delegate { SwitchSelected(); };
            card.Controls.Add(lvNodes);

            btnImport = Style.Primary("+  一键导入服务器", 16, 216, 328, 36);
            btnImport.Font = new Font("Microsoft YaHei", 9.5F, FontStyle.Bold);
            btnImport.Click += delegate { DoImport(); };
            card.Controls.Add(btnImport);

            card.Controls.Add(Style.Label("双击切换节点 · 官方服务器常驻", 16, 258, Style.Muted, Style.FontSmall));
            card.Controls.Add(Style.Label("导入后自动成为新节点并加入节点池", 16, 274, Style.Muted, Style.FontSmall));
        }

        void BuildBottom()
        {
            Panel card = Style.CardPanel(20, 404, 960, 196);
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(card);

            card.Controls.Add(Style.Label("运行日志", 16, 10, Style.Text,
                new Font("Microsoft YaHei", 9.5F, FontStyle.Bold)));

            txtLog = new AntdUI.Input();
            txtLog.Location = new Point(16, 34);
            txtLog.Size = new Size(928, 150);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.Multiline = true;
            txtLog.BackColor = Color.White;
            txtLog.ForeColor = Color.FromArgb(70, 76, 84);
            txtLog.Font = new Font("Consolas", 8.5F);
            txtLog.WordWrap = false;
            card.Controls.Add(txtLog);

            AntdUI.Button btnEmoji = Style.Ghost("表情按键", 20, 612, 96, 34);
            btnEmoji.Click += delegate
            {
                using (EmojiForm f = new EmojiForm()) f.ShowDialog(this);
            };
            Controls.Add(btnEmoji);

            AntdUI.Button btnBridge = Style.Ghost("安装桥接", 124, 612, 96, 34);
            btnBridge.Click += delegate { InstallBridge(); };
            Controls.Add(btnBridge);

            AntdUI.Button btnGame = Style.Ghost("更新游戏", 228, 612, 96, 34);
            btnGame.Click += delegate { CheckGameFiles(true); };
            Controls.Add(btnGame);

            chkSimple = new CheckBox();
            chkSimple.Text = "极简模式（不显示游戏内叠加层）";
            chkSimple.Location = new Point(336, 619);
            chkSimple.AutoSize = true;
            chkSimple.ForeColor = Style.Muted;
            chkSimple.Font = Style.FontSmall;
            chkSimple.Checked = Profile.Simplified;
            chkSimple.CheckedChanged += delegate
            {
                Profile.Simplified = chkSimple.Checked;
                Profile.Save();
                if (overlay != null) overlay.Enabled = !chkSimple.Checked;
            };
            Controls.Add(chkSimple);

            AntdUI.Button btnTray = Style.Ghost("收进托盘", 860, 612, 120, 34);
            btnTray.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnTray.Click += delegate
            {
                Hide();
                if (Tray != null)
                {
                    try
                    {
                        Tray.ShowBalloonTip(1500, "VSLanPlayer 联机助手",
                            "已收进托盘，双击图标可以回来", ToolTipIcon.Info);
                    }
                    catch { }
                }
            };
            Controls.Add(btnTray);

            uiTimer = new Timer();
            uiTimer.Interval = 500;
            uiTimer.Tick += delegate { RefreshUi(); };
            uiTimer.Start();
        }

        // ==================================================================
        //  启动 / 节点
        // ==================================================================
        void Boot()
        {
            txtCode.Text = Profile.Code;
            txtNick.Text = Profile.Nick;

            game.Attach(bridge, relay);
            bridge.Start();
            Log("本机代号 " + Profile.Code + "，昵称 " + Profile.Nick + "，本机桥接通道 127.0.0.1:" + bridge.Port);
            StartNode(MainServer());   // 握手统一走主服

            // 开机后台比对游戏文件（有差异才弹窗问）
            ThreadPool.QueueUserWorkItem(delegate (object _) { System.Threading.Thread.Sleep(2500); CheckGameFiles(false); });
        }

        NodeInfo FindNode(string host, int port)
        {
            foreach (NodeInfo n in nodes) if (n.Host == host && n.Port == port) return n;
            return nodes.Count > 0 ? nodes[0] : new NodeInfo("联机助手官方服务器", Profile.OfficialHost, Profile.OfficialPort, true);
        }

        void LoadNodes()
        {
            nodes = Profile.LoadNodes();
            FillNodeList();
            // 握手/配对/节点下发走 Cloudflare 控制面（数据仍走 relay）
            EnsureControl();

            // 看门狗：控制面断了（网络抖动/CF 短时不可达）每 20 秒自动重连，
            // 不需要用户重开助手。ControlClient 收到 Close 会把 Running 置 false，
            // 这里就会重新 Start。
            System.Windows.Forms.Timer ctrlWatch = new System.Windows.Forms.Timer();
            ctrlWatch.Interval = 20000;
            ctrlWatch.Tick += delegate
            {
                try { if (!ctrl.Running) { Log("[控制面] 断线，正在重连…"); EnsureControl(); } }
                catch { }
                // 顺便刷新当前节点的延迟，省得用户非得点"测速刷新"
                try
                {
                    NodeInfo cur = currentNode;
                    if (cur != null)
                    {
                        System.Threading.Thread th = new System.Threading.Thread(delegate ()
                        {
                            cur.Rtt = NodePool.Ping(cur.Host, cur.Port, 2000);
                            cur.Reachable = cur.Rtt >= 0;
                            Ui(delegate () { FillNodeList(); RefreshUi(); });
                        });
                        th.IsBackground = true;
                        th.Start();
                    }
                }
                catch { }
            };
            ctrlWatch.Start();
            Log("正在拉取节点池并测速…");
            NodeInfo prime = nodes[0];
            System.Threading.Thread t = new System.Threading.Thread(delegate ()
            {
                List<string> fetched = NodePool.Fetch(prime.Host, prime.Port, 2500);
                Ui(delegate ()
                {
                    int added = NodePool.Merge(nodes, fetched);
                    if (added > 0) { Profile.SaveNodes(nodes); Log("节点池新增 " + added + " 个节点"); }
                    FillNodeList();
                });
                foreach (NodeInfo n in nodes.ToArray())
                {
                    NodeInfo cur = n;
                    System.Threading.Thread th = new System.Threading.Thread(delegate ()
                    {
                        cur.Rtt = NodePool.Ping(cur.Host, cur.Port, 2000);
                        cur.Reachable = cur.Rtt >= 0;
                        Ui(delegate () { FillNodeList(); });
                    });
                    th.IsBackground = true;
                    th.Start();
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void FillNodeList()
        {
            if (lvNodes == null) return;
            lvNodes.BeginUpdate();
            lvNodes.Items.Clear();
            // 握手服务器（Cloudflare 控制面）也列出来，它不转发游戏数据
            ListViewItem hs = new ListViewItem();
            hs.Text = "☁ 握手服务器（Cloudflare）";
            hs.SubItems.Add(ctrl.Connected ? "已连接" : (ctrl.Running ? "连接中…" : "未连接"));
            hs.ForeColor = ctrl.Running ? Color.FromArgb(0, 122, 204) : Style.Muted;
            hs.Tag = "handshake";
            lvNodes.Items.Add(hs);
            foreach (NodeInfo n in nodes)
            {
                ListViewItem it = new ListViewItem();
                string mark = (currentNode != null && n.Host == currentNode.Host && n.Port == currentNode.Port) ? "● " : "   ";
                it.Text = mark + n.Name;
                it.SubItems.Add(n.Rtt >= 0 ? n.Rtt + " ms" : (n.Reachable ? "…" : "—"));

                if (n.Rtt >= 0 && n.Rtt < 120) it.ForeColor = Style.Ok;
                else if (n.Rtt >= 200) it.ForeColor = Style.Warn;
                lvNodes.Items.Add(it);
            }
            lvNodes.EndUpdate();
        }

        void SwitchSelected()
        {
            if (lvNodes.SelectedIndices.Count == 0) return;
            int i = lvNodes.SelectedIndices[0];
            if (i == 0) { Log("握手服务器只做配对，不转发游戏数据；请选下面的节点"); return; }
            i--;                                   // 第 0 行是"握手服务器"
            if (i < 0 || i >= nodes.Count) return;
            StartNode(nodes[i]);
        }

        // ================= 选路协商 =================
        /// <summary>
        /// 配对成功后：双方各测所有节点延迟，交换后共同选「两边最大延迟最小」的那个。
        /// 只有 1 个节点时也能跑（结论必然是它），加节点后自动生效。
        /// </summary>
        void BeginNodePlan()
        {
            if (planRunning) return;
            planRunning = true;
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    System.Threading.Thread.Sleep(300);

                    // 1) 测速（含当前节点）
                    StringBuilder sb = new StringBuilder();
                    if (nodes.Count == 0) { sb.Append(currentNode != null ? currentNode.Host + ":" + currentNode.Port + "=" + relay.NodeRtt : ""); }
                    foreach (NodeInfo n in nodes.ToArray())
                    {
                        int rtt = NodePool.Ping(n.Host, n.Port, 2500);
                        n.Rtt = rtt;
                        n.Reachable = rtt >= 0;
                        if (sb.Length > 0) sb.Append(';');
                        sb.Append(n.Host + ":" + n.Port + "=" + rtt);
                    }
                    string mine = sb.ToString();
                    Log("[选路] 本机测速：" + PrettyPlan(mine));
                    Ui(delegate () { FillNodeList(); });

                    // 2) 交换
                    planReceived.Reset();
                    peerPlanRaw = "";
                    relay.SendNodePlan(mine);
                    bool got = planReceived.WaitOne(3500);
                    if (!got)
                    {
                        Log("[选路] 对端没有回测速表（可能旧版本），本机仍用当前节点");
                        return;
                    }
                    string theirs = peerPlanRaw;
                    Log("[选路] 对端测速：" + PrettyPlan(theirs));

                    // 3) 决策：max(两边延迟) 最小；并列时按地址字典序，保证双方算出同一个
                    Dictionary<string, int> a = ParsePlan(mine), b = ParsePlan(theirs);
                    string best = null; int bestScore = int.MaxValue;
                    foreach (KeyValuePair<string, int> kv in a)
                    {
                        int rb;
                        if (!b.TryGetValue(kv.Key, out rb)) continue;
                        if (kv.Value < 0 || rb < 0) continue;          // 有一方连不上就不选
                        int score = kv.Value + rb;    // 双方延迟之和最低
                        if (score < bestScore || (score == bestScore && string.CompareOrdinal(kv.Key, best) < 0))
                        {
                            bestScore = score;
                            best = kv.Key;
                        }
                    }
                    if (best == null)
                    {
                        Log("[选路] 没有双方都能连上的节点，保持当前节点");
                        return;
                    }
                    string cur = currentKey();
                    if (best == cur)
                    {
                        Log("[选路] 当前节点就是双方最优（合计 " + bestScore + " ms）");
                        return;
                    }

                    // 护栏 1：差距太小不值得断一次重连
                    int curScore = -1;
                    int ra, rb2;
                    if (a.TryGetValue(cur, out ra) && b.TryGetValue(cur, out rb2) && ra >= 0 && rb2 >= 0)
                        curScore = ra + rb2;
                    int gain = curScore > 0 ? curScore - bestScore : 999;
                    if (gain < 25)
                    {
                        Log("[选路] 更优节点只快 " + gain + " ms（合计 " + bestScore +
                            " vs 当前 " + curScore + "），不值得断线重连，保持当前节点");
                        return;
                    }

                    // 护栏 2：已经进对局了就别切，切了会把游戏连接打断
                    if (game != null && game.ConnCount > 0)
                    {
                        Log("[选路] 游戏已有 " + game.ConnCount + " 条连接在进行，本次不切节点（下次配对再选）");
                        return;
                    }

                    Log("[选路] 游戏数据改走 " + best + "（双方延迟合计 " + bestScore + " ms，当前节点 " +
                        curScore + " ms，快 " + gain + " ms；握手/在线状态仍在主服）");
                    int colon2 = best.LastIndexOf(':');
                    if (colon2 > 0)
                    {
                        string bh = best.Substring(0, colon2);
                        int bp;
                        if (int.TryParse(best.Substring(colon2 + 1), out bp))
                            game.SwitchDataPlane(bh, bp, relay.PeerCode);
                    }
                }
                catch (Exception e) { Log("[选路] 出错：" + e.Message); }
                finally { planRunning = false; }
            });
            th.IsBackground = true;
            th.Start();
        }

        string currentKey()
        {
            return currentNode != null ? (currentNode.Host + ":" + currentNode.Port) : "";
        }

        static Dictionary<string, int> ParsePlan(string s)
        {
            Dictionary<string, int> d = new Dictionary<string, int>();
            if (string.IsNullOrEmpty(s)) return d;
            foreach (string part in s.Split(';'))
            {
                int eq = part.LastIndexOf('=');
                if (eq <= 0) continue;
                int rtt;
                if (!int.TryParse(part.Substring(eq + 1), out rtt)) continue;
                d[part.Substring(0, eq)] = rtt;
            }
            return d;
        }

        static string PrettyPlan(string s)
        {
            Dictionary<string, int> d = ParsePlan(s);
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, int> kv in d)
            {
                if (sb.Length > 0) sb.Append("  ");
                sb.Append(kv.Key).Append(kv.Value >= 0 ? " " + kv.Value + "ms" : " 不可达");
            }
            return sb.ToString();
        }

        /// <summary>迁到指定节点：换节点 → 注册 → 自动重新配对</summary>
        void MigrateTo(string key)
        {
            int colon = key.LastIndexOf(':');
            if (colon <= 0) return;
            string host = key.Substring(0, colon);
            int port;
            if (!int.TryParse(key.Substring(colon + 1), out port)) return;
            string peer = relay.PeerCode;

            NodeInfo target = null;
            foreach (NodeInfo n in nodes)
                if (n.Host == host && n.Port == port) { target = n; break; }
            if (target == null) { target = new NodeInfo(host, host, port, false); nodes.Add(target); }

            planMigrateTo = key;
            StartNode(target);
            Log("[选路] 已连到 " + key + "，等待注册…");
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                for (int i = 0; i < 40; i++)
                {
                    System.Threading.Thread.Sleep(150);
                    if (relay.Registered) break;
                }
                System.Threading.Thread.Sleep(200);
                if (relay.Registered && peer.Length > 0)
                {
                    Log("[选路] 在新节点上重新配对 " + peer);
                    relay.Pair(peer);
                }
                else Log("[选路] 迁移失败，可手动切回原节点");
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>对局结束/解配后回主服，保证下一次握手也在主服</summary>
        void SwitchBackToMain()
        {
            NodeInfo m = MainServer();
            if (m == null) return;
            if (currentNode != null && currentNode.Host == m.Host && currentNode.Port == m.Port) return;
            Log("[选路] 回到主服 " + m.Host + ":" + m.Port + "（下次握手在这里进行）");
            StartNode(m);
        }

        /// <summary>主服（握手统一走它）：节点池里标了 Official 的那个，找不到就用内置官方地址</summary>
        NodeInfo MainServer()
        {
            foreach (NodeInfo n in nodes)
                if (n.Official) return n;
            NodeInfo m = new NodeInfo("联机助手官方服务器", Profile.OfficialHost, Profile.OfficialPort, true);
            m.Official = true;
            return m;
        }

        /// <summary>两个主机名/地址是否指向同一台机器（域名先解析成 IP 再比）</summary>
        static bool SameHost(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                System.Net.IPAddress ia = GameFiles.Resolve(a), ib = GameFiles.Resolve(b);
                if (ia != null && ib != null) return ia.Equals(ib);
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 配对成功后测一遍所有节点的延迟，上报控制面；控制面拿到双方数据后
        /// 选"两边加起来最小"的那个节点，同时下发给两人（保证切到同一个）。
        /// </summary>
        void ReportMeasurements()
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    System.Text.StringBuilder sb = new System.Text.StringBuilder();
                    foreach (NodeInfo n in nodes.ToArray())
                    {
                        int rtt = NodePool.Ping(n.Host, n.Port, 1500);
                        if (sb.Length > 0) sb.Append(';');
                        sb.Append(n.Host).Append(':').Append(rtt);
                    }
                    if (sb.Length == 0) return;
                    ctrl.SendMeasure(sb.ToString());
                    Log("[选路] 已上报测速：" + sb.ToString());
                }
                catch { }
            });
            th.IsBackground = true;
            th.Start();
        }

        DateTime lastManualBreak = DateTime.MinValue;   // 手动断开的时间，30秒内不自动恢复配对

        void StartNode(NodeInfo n)
        {
            if (n == null) return;
            currentNode = n;
            Log("切换到节点 " + n.Name + " (" + n.Addr + ")");
            if (!relay.Start(n.Host, n.Port, Profile.Code, Profile.Nick))
            {
                Log("节点连接失败：" + relay.LastError);
                return;
            }
            Profile.NodeHost = n.Host;
            Profile.NodePort = n.Port;
            Profile.Save();
            // 换节点会重建 relay，配对状态要补回来：
            // 否则切完之后 relay.Paired=false → 不发 PeerPing → 一直"对局测延迟中"、也搜不到房间
            if (ctrl != null && ctrl.Paired && ctrl.PeerCode.Length > 0 &&
                (DateTime.Now - lastManualBreak).TotalSeconds > 30)
            {
                relay.PeerCode = ctrl.PeerCode;
                relay.PeerNick = ctrl.PeerNick;
                relay.Paired = true;
                Log("[选路] 已在新节点恢复配对状态：" + ctrl.PeerNick + "（" + ctrl.PeerCode + "）");
            }
            FillNodeList();
            RefreshUi();
        }

        // ==================================================================
        //  业务
        // ==================================================================
        void DoPair()
        {
            string code = txtPeer.Text.Trim().ToUpperInvariant();
            if (!P.ValidCode(code))
            {
                Log("对方代号格式不对");
                MessageBox.Show(this, "对方代号应该是 VS 开头加 6 位数字，例如 VS123456。\n\n让对方打开助手，界面上「我的代号」那一栏就是。",
                    "代号格式不对", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (code == Profile.Code)
            {
                Log("不能和自己配对");
                MessageBox.Show(this, "这是你自己的代号。", "提示");
                return;
            }
            if (!relay.Running) { Log("节点未连接，无法配对"); return; }
            pendingPeer = code;
            pendingAt = DateTime.Now;
            if (ctrl.Running) ctrl.Pair(code); else relay.Pair(code);
            RefreshUi();
        }

        void ApplyNick()
        {
            string v = (nickPending != null ? nickPending : txtNick.Text).Trim().Replace("|", "");
            nickPending = null;
            if (v.Length == 0) v = "玩家";
            if (v.Length > 12) v = v.Substring(0, 12);
            if (v == Profile.Nick) return;
            Profile.Nick = v;
            Profile.Save();
            relay.MyNick = v;
            Log("昵称改为「" + v + "」");
            if (relay.Running) { relay.SendRegister(v); relay.SendHello(v); }
            if (overlay != null) overlay.MyNick = v;
        }

        void OnEmoji(int idx)
        {
            if (overlay != null && !Profile.Simplified) overlay.Emoji(true, idx);
            if (relay.Paired) relay.SendEmoji(idx);
        }

        void DoImport()
        {
            using (ImportServerForm f = new ImportServerForm())
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string name = f.NodeName;
                string host = f.Host;
                int port = Profile.OfficialPort;
                bool exists = false;
                foreach (NodeInfo n in nodes) if (n.Host == host && n.Port == port) { exists = true; break; }
                if (!exists)
                {
                    nodes.Add(new NodeInfo(name, host, port, false));
                    Profile.SaveNodes(nodes);
                    FillNodeList();
                    Log("已加入节点列表：" + name + " (" + host + ":" + port + ")");
                }
                // 同步到云端节点池：注册可能慢一拍，这里后台重试几次，避免"导入了但池子里没有"
                string nm = name, hs = host; int pt = port;
                System.Threading.Thread th = new System.Threading.Thread(delegate ()
                {
                    for (int i = 0; i < 20; i++)
                    {
                        try
                        {
                            if (RegisterNodeToCloud(nm, hs, pt)) { Log("已登记到控制面节点池：" + hs + ":" + pt); return; }
                            if (relay.Registered) { relay.AddNode(nm, hs, pt); Log("已登记到节点池（旧通道）：" + hs + ":" + pt); return; }
                        }
                        catch { }
                        System.Threading.Thread.Sleep(500);
                    }
                    Log("节点池登记失败（未连上主服），本机列表已保存：" + hs + ":" + pt);
                });
                th.IsBackground = true;
                th.Start();
                StartNode(FindNode(host, port));
            }
        }

        /// <summary>比对服务器下发的游戏文件清单，有差异才问用户</summary>
        /// <summary>更新完文件/桥接后，把正在跑的游戏关掉重开（不关的话游戏读的还是旧文件）</summary>
        /// <summary>把正在运行的游戏进程杀掉（更新文件时防占用，防呆用）</summary>
        static int KillGameProcess()
        {
            int n = 0;
            try
            {
                foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("Bleach vs. Naruto"))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(4000);
                        n++;
                    }
                    catch { }
                }
            }
            catch { }
            return n;
        }

        void RestartGame(string dir)
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    bool wasRunning = false;
                    foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("Bleach vs. Naruto"))
                    {
                        wasRunning = true;
                        try
                        {
                            Log("[自动更新] 关闭正在运行的游戏 pid=" + p.Id);
                            p.CloseMainWindow();
                            if (!p.WaitForExit(4000)) { p.Kill(); p.WaitForExit(3000); }
                        }
                        catch { }
                    }
                    if (!wasRunning)
                    {
                        Log("[自动更新] 游戏没有在运行，文件已就绪（下次启动就是新版）");
                        return;
                    }
                    System.Threading.Thread.Sleep(600);
                    string exe = Path.Combine(dir, "Bleach vs. Naruto.exe");
                    if (File.Exists(exe))
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = exe,
                            WorkingDirectory = dir,
                            UseShellExecute = true
                        });
                        Log("[自动更新] 已重新启动游戏");
                    }
                }
                catch (Exception e) { Log("[自动更新] 重启游戏失败：" + e.Message); }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>把捐赠的节点登记到 Cloudflare 控制面（x-secret 校验），客户端的"一键导入"就是靠这个进池子</summary>
        static bool RegisterNodeToCloud(string name, string host, int port)
        {
            try
            {
                string body = "{\"name\":\"" + (name ?? "").Replace("\"", "") + "\",\"host\":\"" + host +
                              "\",\"port\":" + port + ",\"api\":50501}";
                byte[] data = System.Text.Encoding.UTF8.GetBytes(body);
                System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://" + Profile.ControlHost + "/api/node/register");
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Headers.Add("x-secret", Profile.NodeSecret);
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                using (System.IO.Stream st = req.GetRequestStream()) st.Write(data, 0, data.Length);
                using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
                    return (int)resp.StatusCode == 200;
            }
            catch { return false; }
        }

        void CheckGameFiles(bool manual)
        {
            // 游戏文件只在主服上，清单/下载/校验统一走主服
            string host = MainServer().Host;
            int port = MainServer().Port;
            string dir = FindGameDir();
            if (dir == null && manual) dir = AskGameDir("没找到游戏目录（自动扫盘没扫到）。");
            if (dir == null)
            {
                Log("没找到游戏目录，跳过游戏文件校验");
                if (manual) Ui(delegate { MessageBox.Show(this, "没找到游戏目录，无法校验。\n可以再点一次「更新游戏」手动选择。", "更新游戏"); });
                return;
            }
            System.Threading.Thread t = new System.Threading.Thread(delegate ()
            {
                string gameVer = LocalGameVersion(dir);
                Log("[游戏] 检测到游戏版本 " + (gameVer ?? "未知（没有 version.json）") + "，本助手要求 " + P.GameVersion);
                if (gameVer != null && gameVer != P.GameVersion)
                {
                    Log("[游戏] 版本不符：本地 " + gameVer + "，要求 " + P.GameVersion + "，不会安装桥接");
                    WarnGameVersion(dir, gameVer);
                    return;
                }

                WarnIfGameRunningElsewhere(dir);

                // 桥接是助手自己的东西：清单里不放它，改由这里静默补齐/升级
                string be = EnsureBridge(dir, false);
                RunBridgeSelfTest(Path.Combine(Path.Combine(Path.Combine(dir, "assets"), "bridge"), "LANBridge.exe"));
                CheckServerNotice();
                if (be != null) Log("[桥接] 暂未更新：" + be + "（不影响联机，桥接本身能用）");
                else Log("[桥接] 已就位（" + Path.Combine(Path.Combine(Path.Combine(dir, "assets"), "bridge"), "LANBridge.exe") + "）");

                // 先比版本：本机版本 >= 服务器版本时一律不动文件。
            // 否则会把玩家自己换上的新构建（比如开发者给的定制版）覆盖回旧版。
            string lv = GameFiles.LocalVersion(dir);
            string sv = GameFiles.ServerVersion(host, port);
            if (lv.Length > 0 && sv.Length > 0 && GameFiles.CompareVersion(lv, sv) > 0)
            {
                Log("本地游戏版本 " + lv + " 比服务器 " + sv + " 新，跳过文件校验（不降级）");
                return;
            }

            List<GameFiles.Entry> all = GameFiles.List(host, port);
                if (all.Count == 0)
                {
                    Ui(delegate ()
                    {
                        Log("服务器没有下发游戏文件清单，跳过");
                        if (manual) MessageBox.Show(this, "服务器没有下发游戏文件清单。", "更新游戏");
                    });
                    return;
                }
                List<GameFiles.Entry> bad = GameFiles.Check(host, port, dir);
                if (bad.Count == 0)
                {
                    Ui(delegate ()
                    {
                        Log("游戏文件校验通过（" + all.Count + " 个文件）");
                        if (manual) MessageBox.Show(this, "游戏文件已是最新。", "更新游戏");
                    });
                    return;
                }
                Ui(delegate () { AskGameUpdate(dir, bad); });
            });
            t.IsBackground = true;
            t.Start();
        }

        void AskGameUpdate(string dir, List<GameFiles.Entry> bad)
        {
            long total = 0;
            StringBuilder detail = new StringBuilder();
            foreach (GameFiles.Entry e in bad)
            {
                total += e.Size;
                string local = GameFiles.FindLocal(dir, e.Name);
                string state = local == null ? "本地没有" :
                    ("本地 " + P.Size(new FileInfo(local).Length));
                detail.Append("\n· " + e.Name + "（" + state + " / 服务器 " + P.Size(e.Size) + "）");
            }
            string gameVer = LocalGameVersion(dir);
            // 游戏文件不对就进不了联机：不再询问，直接自动更新（下面弹置顶窗口告知）
            Log("[自动更新] " + bad.Count + " 个文件不一致，共约 " + P.Size(total) + "，开始自动更新");





            // 游戏文件只在主服上，清单/下载/校验统一走主服
            string host = MainServer().Host;
            int port = MainServer().Port;
            UpdateForm f = new UpdateForm("正在自动更新游戏文件",
                "共 " + bad.Count + " 个文件，约 " + P.Size(total) + "。\n更新完成后会自动重启游戏，期间请不要操作。");
            f.TopMost = true;
            f.Set(0, "准备下载…");
            System.Threading.Thread w = new System.Threading.Thread(delegate ()
            {
                // 防呆：更新前先把游戏关掉，避免文件被占用导致更新失败
                int killed = KillGameProcess();
                if (killed > 0) Log("[自动更新] 已关闭 " + killed + " 个游戏进程，准备更新文件");
                System.Threading.Thread.Sleep(600);

                string err = GameFiles.Fix(host, port, dir, bad,
                    delegate (string s) { try { f.BeginInvoke((Action)delegate { f.Set(-1, s); }); } catch { } },
                    delegate (long done, long tot)
                    {
                        int pct = tot > 0 ? (int)(done * 100 / tot) : 0;
                        try
                        {
                            f.BeginInvoke((Action)delegate
                            {
                                f.Set(pct, P.Size(done) + " / " + P.Size(tot) + "（" + pct + "%）");
                            });
                        }
                        catch { }
                    });
                try { f.BeginInvoke((Action)delegate { f.Close2(); }); } catch { }
                Ui(delegate ()
                {
                    if (err == null)
                    {
                        Log("游戏文件更新完成，自动重启游戏");
                        try { BringToFront(); Activate(); } catch { }
                        RestartGame(dir);
                    }
                    else
                    {
                        // 遇到文件占用/拒绝：再杀一次游戏进程，重试一轮（防呆）
                        if (err.IndexOf("拒绝") >= 0 || err.IndexOf("占用") >= 0 ||
                            err.IndexOf("being used", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Log("[自动更新] 文件被占用，强制关闭游戏后重试：" + err);
                            int k2 = KillGameProcess();
                            Log("[自动更新] 又关闭了 " + k2 + " 个游戏进程，重试");
                            System.Threading.Thread.Sleep(1000);
                            try
                            {
                                string err2 = GameFiles.Fix(host, port, dir, bad, null, null);
                                if (err2 == null) { Log("游戏文件更新完成（重试成功），自动重启游戏"); RestartGame(dir); return; }
                                err = err2;
                            }
                            catch { }
                        }
                        Log("游戏文件更新失败：" + err);
                        string hint = (err.IndexOf("拒绝") >= 0 || err.IndexOf("占用") >= 0 ||
                                       err.IndexOf("being used", StringComparison.OrdinalIgnoreCase) >= 0)
                            ? "\n\n文件被占用或没有写权限：先把游戏完全关掉再试；\n还是不行就用管理员身份运行助手。"
                            : "\n\n可以先关掉游戏重试；还不行就检查到节点的网络。";
                        MessageBox.Show(this, err + hint, "游戏文件更新");
                    }
                });
            });
            w.IsBackground = true;
            w.Start();
            f.ShowDialog(this);
        }

        /// <summary>让用户手动挑游戏目录（自动扫盘扫不到的时候用），选一次就记住</summary>
        string AskGameDir(string why)
        {
            DialogResult r = MessageBox.Show(this,
                why + "\n\n要手动指定游戏目录吗？\n（选里面有 Bleach vs. Naruto.exe 的那一层，选一次以后就记住了）",
                "选择游戏目录", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return null;
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "选择游戏目录（里面有 Bleach vs. Naruto.exe 的那一层）";
                if (!string.IsNullOrEmpty(Profile.GameDir) && Directory.Exists(Profile.GameDir))
                    d.SelectedPath = Profile.GameDir;
                if (d.ShowDialog(this) != DialogResult.OK) return null;
                string picked = d.SelectedPath;
                if (!Looks(picked))
                {
                    DialogResult again = MessageBox.Show(this,
                        "这个目录里没有 Bleach vs. Naruto.exe：\n" + picked + "\n\n要再选一次吗？",
                        "选择游戏目录", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    return again == DialogResult.Yes ? AskGameDir(why) : null;
                }
                string v = LocalGameVersion(picked);
                if (v != null && v != P.GameVersion)
                {
                    DialogResult again2 = MessageBox.Show(this,
                        "这个目录的版本是 " + v + "，不是 " + P.GameVersion + "：\n" + picked +
                        "\n\n要重新选吗？（选「否」就用这个目录，但联机功能不会生效）",
                        "游戏版本不符", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (again2 == DialogResult.Yes) return AskGameDir(why);
                }
                Profile.GameDir = picked;
                Profile.Save();
                Log("[游戏] 手动指定游戏目录 " + picked + "（版本 " + (v ?? "未知") + "）");
                return picked;
            }
        }

        /// <summary>第一次用还没指定游戏目录时，弹一次手动选择（只弹一次）</summary>
        void AskGameDirOnStart()
        {
            try
            {
                if (FindGameDir() != null) return;
                Log("[游戏] 还没指定游戏目录（现在只支持手动选择，不扫盘）");
                Timer t = new Timer();
                t.Interval = 900;
                t.Tick += delegate (object s, EventArgs e)
                {
                    t.Stop(); t.Dispose();
                    string d = AskGameDir("还没有指定游戏目录。\n（只支持手动选择，不会自动扫盘）");
                    if (d == null) { Log("[游戏] 没指定游戏目录，联机前请点「安装桥接」选一次"); return; }
                    CheckGameFiles(true);
                };
                t.Start();
            }
            catch { }
        }

        /// <summary>
        /// 桥接自检：助手自己把 LANBridge.exe 拉起来一次，验证两件事——
        /// ① 程序在这台机器上能执行（杀毒拦了会立刻失败）② 它能连上本机助手端口。
        /// 用 VSLAN_SELFTEST=1 让它发自检握手，不会被当成真游戏。
        /// </summary>
        /// <summary>
        /// 「桥接起不来」常见原因之一：游戏其实跑在另一个目录（旧版本/另一份拷贝），
        /// 桥接写进了配置目录的那份里，玩家开的却是另一份。这里主动查并提示。
        /// </summary>
        void WarnIfGameRunningElsewhere(string configured)
        {
            try
            {
                foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("Bleach vs. Naruto"))
                {
                    string path = null;
                    try { path = p.MainModule == null ? null : p.MainModule.FileName; } catch { }
                    if (string.IsNullOrEmpty(path)) continue;
                    string dir = Path.GetDirectoryName(path);
                    if (string.IsNullOrEmpty(dir)) continue;
                    if (!string.Equals(Path.GetFullPath(dir).TrimEnd('\\'),
                                       Path.GetFullPath(configured).TrimEnd('\\'),
                                       StringComparison.OrdinalIgnoreCase))
                    {
                        Log("[游戏] 注意：运行中的游戏在 " + dir + "，但助手配置的是 " + configured +
                            " —— 桥接会写到错误目录，游戏里会显示未接入");
                    }
                    return;
                }
            }
            catch { }
        }

        /// <summary>
        /// 拉服务器公告：每次发布都会生成新 id，客户端只在「没弹过这个 id」时弹一次。
        /// 公告走 HTTP（主服 /api/notice），域名会被备案拦截，所以先解析成 IP。
        /// </summary>
        void CheckServerNotice()
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    string host = GameFiles.Resolve(MainServer().Host) != null
                        ? GameFiles.Resolve(MainServer().Host).ToString() : MainServer().Host;
                    string url = "https://" + Profile.ControlHost + "/api/notice";
                    System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    string body;
                    using (System.Net.HttpWebResponse resp = (System.Net.HttpWebResponse)req.GetResponse())
                    using (System.IO.StreamReader sr = new System.IO.StreamReader(resp.GetResponseStream(), System.Text.Encoding.UTF8))
                        body = sr.ReadToEnd();

                    Dictionary<string, object> root = Json.Parse(body);
                    if (root == null) return;
                    object o;
                    if (!root.TryGetValue("notice", out o)) return;
                    Dictionary<string, object> n = o as Dictionary<string, object>;
                    if (n == null) return;
                    string id = Json.Str(n, "id");
                    string title = Json.Str(n, "title");
                    string text = Json.Str(n, "body");
                    if (id.Length == 0 || (title.Length == 0 && text.Length == 0)) return;
                    if (id == Profile.LastNotice) return;

                    Ui(delegate ()
                    {
                        try
                        {
                            Show();
                            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                            Activate();
                        }
                        catch { }
                        MessageBox.Show(this,
                            (title.Length > 0 ? title + "\n\n" : "") + text,
                            "联机助手公告", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        Profile.LastNotice = id;
                        Profile.Save();
                        Log("[公告] 已展示 " + id + "：" + title);
                    });
                }
                catch { }
            });
            th.IsBackground = true;
            th.Start();
        }

        void RunBridgeSelfTest(string exe)
        {
            System.Threading.Thread th = new System.Threading.Thread(delegate ()
            {
                try
                {
                    System.Diagnostics.ProcessStartInfo psi =
                        new System.Diagnostics.ProcessStartInfo(exe);
                    psi.WorkingDirectory = Path.GetDirectoryName(exe);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardInput = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.EnvironmentVariables["VSLAN_SELFTEST"] = "1";
                    using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
                    {
                        bool ok = p.WaitForExit(3000) ? false : true;
                        if (ok) { try { p.Kill(); } catch { } }
                        if (bridge != null && bridge.SelfTestPassed)
                            Log("[桥接] 自检通过：程序能运行，本机端口可达");
                        else if (!ok)
                            Log("[桥接] 自检失败：桥接程序启动后立刻退出（可能被杀毒拦截，或被系统策略阻止），游戏里会显示未接入");
                        else
                            Log("[桥接] 自检超时：桥接程序 3 秒内没连上助手端口（端口可能被占用或防火墙拦截）");
                    }
                }
                catch (Exception e)
                {
                    Log("[桥接] 自检失败：无法启动桥接程序 —— " + e.Message +
                        "（常见原因：杀毒拦截、目录只读、被组策略禁用）");
                }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>测试钩子：VSLAN_SHOW_EMOJI=1 启动时直接打开表情设置窗</summary>
        void EmojiTestHook()
        {
            try
            {
                if (Environment.GetEnvironmentVariable("VSLAN_SHOW_EMOJI") != "1") return;
                Timer t = new Timer();
                t.Interval = 900;
                t.Tick += delegate (object s, EventArgs e)
                {
                    t.Stop(); t.Dispose();
                    using (EmojiForm f = new EmojiForm()) f.ShowDialog(this);
                };
                t.Start();
            }
            catch { }
        }

        /// <summary>测试钩子：VSLAN_SHOW_SPONSOR=1 启动时直接弹出赞助窗口</summary>
        void SponsorTestHook()
        {
            try
            {
                if (Environment.GetEnvironmentVariable("VSLAN_SHOW_SPONSOR") != "1") return;
                Timer t = new Timer();
                t.Interval = 800;
                t.Tick += delegate (object s, EventArgs e) { t.Stop(); t.Dispose(); ShowSponsor(); };
                t.Start();
            }
            catch { }
        }

        void ShowSponsor()
        {
            try
            {
                using (SponsorForm f = new SponsorForm())
                {
                    f.ShowDialog(this);
                }
            }
            catch (Exception e) { Log("赞助窗口打不开：" + e.Message); }
        }

        void InstallBridge()
        {
            string dir = FindGameDir();
            if (dir == null) dir = AskGameDir("没找到游戏目录（自动扫盘没扫到）。");
            if (dir == null)
            {
                MessageBox.Show(this, "没找到游戏目录，没有装桥接。\n\n可以再点一次「安装桥接」手动选择。", "安装桥接");
                return;
            }
            string file = Path.Combine(Path.Combine(Path.Combine(dir, "assets"), "bridge"), "LANBridge.exe");
            string err = EnsureBridge(dir, true);
            if (err != null)
            {
                Log("[桥接] 写入失败：" + err);
                MessageBox.Show(this, "写入失败：" + err + "\n\n先关掉游戏再试；还不行就用管理员身份运行助手。", "安装桥接");
                return;
            }
            Log("桥接已写入 " + file);
            MessageBox.Show(this, "桥接已就位：\n" + file + "\n\n重新进游戏点「联机」即可。", "安装桥接");
        }

        /// <summary>桥接进程是否正在跑（跑着的时候它的 exe 是映像文件，写不进去）</summary>
        public static bool BridgeRunning()
        {
            try { return System.Diagnostics.Process.GetProcessesByName("LANBridge").Length > 0; }
            catch { return false; }
        }

        /// <summary>确保游戏目录里的桥接是最新版本（顺手删掉老协议文件）。返回 null 表示就位</summary>
        public static string EnsureBridge(string dir, bool force)
        {
            byte[] exe = Resources.BridgeExe;
            if (exe == null || exe.Length == 0) return "客户端里没有桥接文件（打包有问题）";
            // 版本不对不装桥接：游戏侧接口只在指定版本上成立
            string ver = LocalGameVersion(dir);
            if (ver != null && ver != P.GameVersion)
                return "游戏版本是 " + ver + "，本助手只支持 " + P.GameVersion + "，不装桥接";
            try
            {
                string bridgeDir = Path.Combine(Path.Combine(dir, "assets"), "bridge");
                string file = Path.Combine(bridgeDir, "LANBridge.exe");
                Directory.CreateDirectory(bridgeDir);
                bool same = false;
                if (File.Exists(file))
                {
                    try
                    {
                        byte[] cur = File.ReadAllBytes(file);
                        if (cur.Length == exe.Length)
                        {
                            same = true;
                            for (int i = 0; i < cur.Length; i++) if (cur[i] != exe[i]) { same = false; break; }
                        }
                    }
                    catch { }
                }
                if (!same || force)
                {
                    // 桥接正在被游戏跑着的时候，exe 是映像文件，写入只会得到「访问被拒绝」
                    if (BridgeRunning()) return "游戏正在运行，桥接占用中（关掉游戏后会自动更新）";
                    try
                    {
                        DeleteOldPatch(bridgeDir);
                        File.WriteAllBytes(file, exe);
                        Profile.Unblock(file);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // 只读目录（Program Files / 系统盘 / 别的用户目录）是最常见的「桥接起不来」原因
                        return "游戏目录没有写权限（游戏装在 Program Files 等受保护位置时，" +
                               "右键助手「以管理员身份运行」，或把游戏挪到可写目录），路径：" + bridgeDir;
                    }
                }
                DeleteOldPatch(bridgeDir);
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        bool warnedVersion = false;

        /// <summary>游戏版本不对：提示一次，并可以直接换一个游戏目录</summary>
        void WarnGameVersion(string dir, string ver)
        {
            if (warnedVersion) return;
            warnedVersion = true;
            Ui(delegate ()
            {
                DialogResult r = MessageBox.Show(this,
                    "当前使用的游戏目录：\n" + dir +
                    "\n\n检测到版本：" + ver + "\n本助手只支持：" + P.GameVersion +
                    "\n\n" + P.GameVersion + " 和旧版不只是主程序不一样，角色等内容都不同，" +
                    "助手没法替你更新游戏。\n\n" +
                    "如果这台机器上还装了 " + P.GameVersion + " 的副本，点「是」换成那个目录；\n" +
                    "没有的话点「否」，先用游戏自带的更新升到 " + P.GameVersion + "。",
                    "游戏版本不符", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes) return;
                string picked = AskGameDir("换一个游戏目录（要选 " + P.GameVersion + " 的那一份）。");
                if (picked == null) return;
                warnedVersion = false;                 // 换了目录允许再判定一次
                CheckGameFiles(true);
            });
        }

        /// <summary>读游戏目录里的 version.json，拿到本机游戏版本（读不到返回 null）</summary>
        public static string LocalGameVersion(string dir)
        {            try
            {
                string f = Path.Combine(dir, "version.json");
                if (!File.Exists(f)) return null;
                string text = File.ReadAllText(f, Encoding.UTF8);
                int i = text.IndexOf("\"version\"");
                if (i < 0) return null;
                int q1 = text.IndexOf('"', text.IndexOf(':', i) + 1);
                if (q1 < 0) return null;
                int q2 = text.IndexOf('"', q1 + 1);
                if (q2 < 0) return null;
                return text.Substring(q1 + 1, q2 - q1 - 1);
            }
            catch { return null; }
        }

        /// <summary>老版本（文本协议）留在游戏目录里的 LANDiscovery.* 全部删掉：现在只走桥接</summary>
        public static void DeleteOldPatch(string bridgeDir)
        {
            try
            {
                foreach (string name in new string[] { "LANDiscovery.exe", "LANDiscovery.exe.bak", "LANDiscovery.exe.old", "LANDiscovery.log" })
                {
                    string src = Path.Combine(bridgeDir, name);
                    if (!File.Exists(src)) continue;
                    File.Delete(src);
                    Profile.Log("[桥接] 已删除旧协议文件 " + name);
                }
                string junk = Path.Combine(bridgeDir, "_old_lan_discovery");
                if (Directory.Exists(junk)) { Directory.Delete(junk, true); Profile.Log("[桥接] 已删除 _old_lan_discovery"); }
            }
            catch { }
        }

        /// <summary>游戏目录：只认「手动指定」和环境变量，不做任何扫盘</summary>
        public static string FindGameDir()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("VSLAN_GAME_DIR");
                if (!string.IsNullOrEmpty(env) && Looks(env)) return env;
                if (!string.IsNullOrEmpty(Profile.GameDir) && Looks(Profile.GameDir)) return Profile.GameDir;
            }
            catch { }
            return null;
        }
        static bool Looks(string dir)
        {
            try
            {
                return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Bleach vs. Naruto.exe"));
            }
            catch { return false; }
        }

        // ==================================================================
        //  事件
        // ==================================================================
        volatile bool wireDone;

        /// <summary>连接控制面（Cloudflare）：握手/配对/节点下发全走这里，数据仍走 relay</summary>
        void EnsureControl()
        {
            if (ctrl.Running) return;
            if (!ctrl.Start(Profile.ControlHost, Profile.Code, Profile.Nick))
            {
                Log("控制面连接失败：" + ctrl.LastError);
                return;
            }
            if (!wireDone) { wireDone = true; WireControl(); }
        }

        void WireControl()
        {
            ctrl.Log += delegate (string s) { Ui(delegate () { Log(s); }); };
            ctrl.Changed += delegate { Ui(delegate () { RefreshUi(); }); };
            ctrl.CodeAssigned += delegate (string code)
            {
                Ui(delegate ()
                {
                    Profile.Code = code;
                    Profile.Save();
                    txtCode.Text = code;
                });
            };
            ctrl.PairRequest += delegate (string code, string nick) { Ui(delegate () { AskPair(code, nick); }); };
            ctrl.PairFailed += delegate (string reason, string code)
            {
                Ui(delegate ()
                {
                    relay.Paired = false; relay.PeerCode = ""; relay.PeerNick = "";
                    pendingPeer = null;
                    Log(RelayClient.DescribeFailure(reason));
                    RefreshUi();
                });
            };
            ctrl.PairedNow += delegate
            {
                Ui(delegate ()
                {
                    // 配对成功必须同步到 relay：界面状态、游戏通道、表情都读 relay.*
                    pendingPeer = null;
                    relay.PeerCode = ctrl.PeerCode;
                    relay.PeerNick = ctrl.PeerNick;
                    relay.Paired = true;
                    Log("配对成功：" + ctrl.PeerNick + "（" + ctrl.PeerCode + "），开始双方测速选路");
                    ReportMeasurements();
                    RefreshUi();
                });
            };
            // 服务端指定中继节点 → 连数据面（月抛服务器换了这里会自动更新）
            ctrl.RelayAssigned += delegate (string host, int port)
            {
                Ui(delegate ()
                {
                    // 控制面每次配对/心跳都可能下发同一个中继；
                    // 已经在它上面就别再切，否则会 主服↔中继 反复跳，配对被打断（"秒掉"）
                    // 同一台机器可能一个用域名一个用 IP（lantest.bvn-sports.com vs <NODE_SHANGHAI>），
                    // 直接比字符串会当成两个节点 → 切过去 = 重建连接 = 对局秒掉。这里按解析后的 IP 比。
                    if (currentNode != null && currentNode.Port == port && SameHost(currentNode.Host, host)) return;
                    StartNode(new NodeInfo("中继节点", host, port, false));
                });
            };
        }
        void WireRelay()
        {
            relay.CodeAssigned += delegate (string code)
            {
                Ui(delegate ()
                {
                    Profile.Code = code;
                    Profile.Save();
                    txtCode.Text = code;
                    if (Tray != null)
                    {
                        try
                        {
                            Tray.ShowBalloonTip(4000, "代号已变更",
                                "这个代号被别的机器占用了，服务器分配了新代号 " + code + "。\n记得重新发给朋友。",
                                ToolTipIcon.Warning);
                        }
                        catch { }
                    }
                });
            };
            relay.Log += delegate (string s) { Ui(delegate () { Log(s); }); };
            relay.Changed += delegate { Ui(delegate () { RefreshUi(); }); };
            relay.PairRequest += delegate (string code, string nick) { Ui(delegate () { AskPair(code, nick); }); };
        // 配对成功 → 协商游戏节点（握手统一在主服完成，之后游戏数据走最优节点）
        relay.PairedNow += delegate
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { BeginNodePlan(); });
        };
        relay.NodePlanFromPeer += delegate (string plan)
        {
            peerPlanRaw = plan;
            planReceived.Set();
        };
            relay.Changed += delegate
        {
            // 配对结束/断开后回到主服（加节流，避免 Changed 频繁触发导致反复重连）
            // 已配对（含控制面容配）时绝不回主服：正在对局，切走就断
            if (relay.Paired || planRunning) return;
            if (ctrl != null && ctrl.Paired) return;
            if (currentNode == null || currentNode.Official) return;
            if ((DateTime.Now - lastSwitchBack).TotalSeconds < 15) return;
            lastSwitchBack = DateTime.Now;
            SwitchBackToMain();
        };
        relay.PairFailed += delegate (string reason, string code)
            {
                Ui(delegate ()
                {
                    pendingPeer = "";
                    string text = RelayClient.DescribeFailure(reason);
                    Log(text + (code.Length > 0 ? "（" + code + "）" : ""));
                    if (reason != "REFUSED" && reason != "TIMEOUT")
                        MessageBox.Show(this, text, "配对", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                });
            };
            relay.EmojiFromPeer += delegate (int idx)
            {
                Ui(delegate () { if (overlay != null && !Profile.Simplified) overlay.Emoji(false, idx); });
            };
        }

        void WireGame()
        {
            game.Log += delegate (string s) { Ui(delegate () { Log(s); }); };
            game.UiChanged += delegate { Ui(delegate () { RefreshUi(); }); };
        }

        /// <summary>对方请求配对 → 弹窗确认（30 秒不点算拒绝）</summary>
        void AskPair(string code, string nick)
        {
            if (confirmShowing) return;
            // 联调/自动化测试用：VSLAN_AUTO_ACCEPT=1 时直接同意，不走弹窗
            // 选路迁移后对方发来的同一个人的配对请求，直接同意，不再弹窗
            if (planMigrateTo.Length > 0 && pendingPeer == code)
            {
                if (ctrl.Running) ctrl.PairAccept(code); else relay.PairAccept(code);
                Log("[选路] 自动确认 " + nick + "（" + code + "）的重新配对");
                RefreshUi();
                return;
            }
            if (Environment.GetEnvironmentVariable("VSLAN_AUTO_ACCEPT") == "1")
            {
                if (ctrl.Running) ctrl.PairAccept(code); else relay.PairAccept(code);
                Log("自动同意 " + nick + "（" + code + "）的配对请求（测试模式）");
                RefreshUi();
                return;
            }
            confirmShowing = true;
            try
            {
                Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
            }
            catch { }
            try
            {
                using (ConfirmForm f = new ConfirmForm(code, nick))
                {
                    f.ShowDialog(this);
                    if (f.Accepted)
                    {
                        pendingPeer = code;
                        pendingAt = DateTime.Now;
                        if (ctrl.Running) ctrl.PairAccept(code); else relay.PairAccept(code);
                        Log("已同意 " + nick + "（" + code + "）的配对请求");
                    }
                    else
                    {
                        if (ctrl.Running) ctrl.PairReject(code); else relay.PairReject(code);
                        Log("已拒绝 " + nick + "（" + code + "）的配对请求");
                    }
                }
            }
            finally { confirmShowing = false; }
            RefreshUi();
        }

        void RefreshUi()
        {
            if (txtCode.Text != Profile.Code) txtCode.Text = Profile.Code;

            if (nickPending != null && (DateTime.Now - nickTyping).TotalMilliseconds > 700)
                ApplyNick();

            // Running = 与节点的套接字还活着；Connected 依赖"最近 25 秒收到过包"，
            // 空闲时永远收不到，会一直显示"重连中"，所以这里以 Running 为准
            bool nodeOk = relay.Running;
            if (!relay.Running)
            {
                lblState.Text = "● 节点未连接";
                lblState.ForeColor = Style.Bad;
            }
            else if (!nodeOk)
            {
                lblState.Text = "● 节点重连中…";
                lblState.ForeColor = Style.Warn;
            }
            else
            {
                // 控制面（握手服）连上且节点可达 = 已连接；
                // 其它情况给更准确的措辞，避免一直显示"连接中"
                bool ctrlOk = ctrl != null && ctrl.Connected;
                lblState.Text = ctrlOk ? "● 已连接" : "● 节点已连（控制面重连中…）";
                lblState.ForeColor = ctrlOk ? Style.Ok : Style.Warn;
            }

            if (relay.Paired)
            {
                lblConn.Text = "已配对  " + (relay.PeerNick.Length > 0 ? relay.PeerNick : "玩家");
                lblConn.ForeColor = Style.Ok;
                string gameMs = relay.PeerRtt >= 0 ? ("对局 " + relay.PeerRtt + " ms") : "对局测延迟中…";
                string nodeMs = relay.NodeRtt >= 0 ? ("节点 " + relay.NodeRtt + " ms") : "节点 --";
                lblConnSub.Text = "对方代号 " + relay.PeerCode + "    " + gameMs + "    " + nodeMs;
                btnPair.Text = "已配对";
                btnPair.BackColor = Style.Ok;
                pendingPeer = "";
                if (overlay != null)
                {
                    overlay.PeerNick = relay.PeerNick;
                    overlay.PeerCode = relay.PeerCode;
                    overlay.Rtt = relay.PeerRtt;
                }
            }
            else
            {
                btnPair.Text = "请求联机";
                btnPair.BackColor = Style.Accent;
                if (pendingPeer.Length > 0 && (DateTime.Now - pendingAt).TotalSeconds < 40)
                {
                    lblConn.Text = "等对方确认…";
                    lblConn.ForeColor = Style.Warn;
                    lblConnSub.Text = "已向 " + pendingPeer + " 发出请求，对方点了同意才能联机";
                }
                else
                {
                    lblConn.Text = "空闲";
                    lblConn.ForeColor = Style.Text;
                    lblConnSub.Text = "填对方代号后点「请求联机」，对方同意即可";
                }
                if (overlay != null) { overlay.PeerNick = ""; overlay.PeerCode = ""; }
            }

            if (overlay != null)
            {
                overlay.MyNick = Profile.Nick;
            // 表情气泡分左右：谁最后搜房间谁是 2P（右），建房那方是 1P（左）
            if (game != null) overlay.IAm1P = !game.AmPlayer2;
                overlay.Enabled = !Profile.Simplified;
            }

            // 桥接 / 游戏状态
            if (game.BridgeReady)
            {
                lblBridge.Text = "桥接：已接入（协议 2）";
                lblBridge.ForeColor = Style.Ok;
            }
            else if (bridge.HasSession)
            {
                lblBridge.Text = "桥接：握手…";
                lblBridge.ForeColor = Style.Warn;
            }
            else
            {
                lblBridge.Text = "桥接：等待游戏启动";
                lblBridge.ForeColor = Style.Muted;
            }

            if (game.BridgeReady)
            {
                string s = "游戏：" + PhaseText(game.Phase);
                if (game.RoomName.Length > 0) s += "  房间「" + game.RoomName + "」";
                if (game.PlayerCount > 0) s += "  " + game.PlayerCount + " 人";
                if (game.ConnCount > 0) s += "  连接 " + game.ConnCount;
                lblGameState.Text = s;
                lblGameState.ForeColor = game.Phase == "fighting" ? Style.Ok : Style.Text;
            }
            else
            {
                lblGameState.Text = "游戏：未接入";
                lblGameState.ForeColor = Style.Muted;
            }

            lblTraffic.Text = "↑ " + P.Size(relay.BytesOut) + "    ↓ " + P.Size(relay.BytesIn);

            // 游戏状态只看进程，不因为游戏退出就自动关掉助手
            if (gameAliveCache) gameSeen = true;
        }

        static string PhaseText(string p)
        {
            switch (p)
            {
                case "lan_menu": return "局域网菜单";
                case "searching": return "搜索房间中";
                case "querying": return "查询 IP 中";
                case "joining": return "正在加入";
                case "room": return "等待房间";
                case "countdown": return "开始倒计时";
                case "selecting": return "选角色";
                case "loading": return "加载中";
                case "fighting": return "对战中";
                case "round_end": return "回合结束";
                case "result": return "结算";
                case "outside": return "已离开";
                default: return p.Length > 0 ? p : "已接入";
            }
        }

        void Ui(Action a)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        public void Log(string s)
        {
            try
            {
                string line = DateTime.Now.ToString("HH:mm:ss") + "  " + s;
                Profile.Log(s);
                if (txtLog == null) return;
                if (txtLog.Lines.Length > 400)
                {
                    List<string> keep = new List<string>(txtLog.Lines);
                    keep.RemoveRange(0, keep.Count - 300);
                    txtLog.Lines = keep.ToArray();
                }
                txtLog.AppendText(line + "\r\n");
            }
            catch { }
        }

        // ==================================================================
        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!ReallyExit)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            try { uiTimer.Stop(); } catch { }
            try { relay.Stop(); } catch { }
            try { bridge.Stop(); } catch { }
            try { if (hook != null) hook.Uninstall(); } catch { }
            try { if (overlay != null) { overlay.Enabled = false; overlay.Close(); } } catch { }
            try { if (Tray != null) { Tray.Visible = false; Tray.Dispose(); } } catch { }
        }
    }
}
