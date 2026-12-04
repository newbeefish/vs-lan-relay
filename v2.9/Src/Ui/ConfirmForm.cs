using System;
using System.Drawing;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>有人请求配对时的确认窗（30 秒不点视为拒绝）</summary>
    internal class ConfirmForm : Form
    {
        readonly Timer tick;
        int left = 30;
        public bool Accepted = false;

        public ConfirmForm(string peerCode, string peerNick)
        {
            try { Icon = Resources.AppIcon; } catch { }
            Text = "联机请求";
            ClientSize = new Size(400, 216);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            BackColor = Color.White;
            Font = Style.FontUI;

            AntdUI.Label title = Style.Label("对方想和你联机", 24, 18, Style.Text,
                new Font("Microsoft YaHei", 13F, FontStyle.Bold));
            Controls.Add(title);

            AntdUI.Label who = Style.Label(peerNick, 24, 56, Style.AccentDark,
                new Font("Microsoft YaHei", 16F, FontStyle.Bold));
            Controls.Add(who);

            AntdUI.Label code = Style.Label("代号 " + peerCode, 24, 96, Style.Muted, Style.FontUI);
            Controls.Add(code);

            AntdUI.Label hint = Style.Label("同意后对方会出现在你的房间列表里", 24, 124, Style.Muted, Style.FontSmall);
            Controls.Add(hint);

            // AntdUI 的按钮：自带抗锯齿、圆角、DPI 自适应（库已嵌进 exe，运行时从内存加载）
            AntdUI.Button ok = new AntdUI.Button();
            ok.Text = "同意";
            ok.Type = AntdUI.TTypeMini.Primary;
            ok.Radius = 6;
            ok.Font = new Font(Style.FontUI.FontFamily, 11F, FontStyle.Bold);
            ok.SetBounds(24, 156, 168, 40);
            ok.Click += delegate { Accepted = true; Close(); };
            Controls.Add(ok);

            AntdUI.Button no = new AntdUI.Button();
            no.Text = "拒绝";
            no.Radius = 6;
            no.Font = new Font(Style.FontUI.FontFamily, 11F, FontStyle.Regular);
            no.SetBounds(208, 156, 168, 40);
            no.Click += delegate { Accepted = false; Close(); };
            Controls.Add(no);

            tick = new Timer();
            tick.Interval = 1000;
            tick.Tick += delegate
            {
                left--;
                if (left <= 0) { Accepted = false; Close(); return; }
                hint.Text = "同意后对方会出现在你的房间列表里（" + left + " 秒后自动拒绝）";
            };
            tick.Start();

            Shown += delegate
            {
                try
                {
                    Activate();
                    BringToFront();
                }
                catch { }
            };
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { tick.Stop(); tick.Dispose(); } catch { }
            base.OnFormClosed(e);
        }
    }
}
