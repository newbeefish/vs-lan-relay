using System;
using System.Drawing;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>
    /// 统一的下载/更新进度窗（AntdUI 版）：程序更新和游戏文件更新都用它。
    /// 用法：new UpdateForm("正在下载新版本", 副标题) → Begin() → Set(百分比, 文字) → Close2()
    /// 内部 DoEvents，调用方在哪个线程都能刷。
    /// </summary>
    internal class UpdateForm : Form
    {
        readonly AntdUI.Label lblText;
        readonly AntdUI.Progress bar;
        readonly AntdUI.Label lblSub;
        bool closing;
        int lastPct = -1;   // 进度只许往前，避免多文件时百分比来回跳（蹦迪）
        bool indeterminate;

        public UpdateForm(string title, string subtitle)
        {
            try { Icon = Resources.AppIcon; } catch { }
            Text = title;
            ClientSize = new Size(440, 140);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Color.White;
            Font = Style.FontUI;
            ShowInTaskbar = false;

            AntdUI.Label head = new AntdUI.Label();
            head.Text = title;
            head.Font = new Font("Microsoft YaHei", 10F, FontStyle.Bold);
            head.ForeColor = Style.Text;
            head.Location = new Point(20, 14);
            head.Size = new Size(400, 24);
            Controls.Add(head);

            lblSub = new AntdUI.Label();
            lblSub.Text = subtitle;
            lblSub.Font = Style.FontSmall;
            lblSub.ForeColor = Style.Muted;
            lblSub.Location = new Point(20, 42);
            lblSub.Size = new Size(400, 20);
            Controls.Add(lblSub);

            // AntdUI 的进度条：自带圆角、动画、深浅色适配
            bar = new AntdUI.Progress();
            bar.Location = new Point(20, 68);
            bar.Size = new Size(400, 20);
            bar.Value = 0F;
            Controls.Add(bar);

            lblText = new AntdUI.Label();
            lblText.Text = "准备中…";
            lblText.Font = Style.FontSmall;
            lblText.ForeColor = Style.Muted;
            lblText.Location = new Point(20, 96);
            lblText.Size = new Size(400, 20);
            Controls.Add(lblText);
        }

        /// <summary>非模态用法（调用方自己就是 UI 线程外的独立线程）</summary>
        public void Begin()
        {
            Show();
            Application.DoEvents();
        }

        /// <summary>百分比 + 文字；percent &lt; 0 表示不确定进度（转圈）</summary>
        public void Set(int percent, string text)
        {
            if (closing) return;
            try
            {
                if (percent < 0)
                {
                    if (!indeterminate)
                    {
                        indeterminate = true;
                        bar.Loading = true;      // AntdUI 的不确定进度动效
                                }
                }
                else
                {
                    if (indeterminate)
                    {
                        indeterminate = false;
                        bar.Loading = false;
                    }
                    int v = percent < 0 ? 0 : (percent > 100 ? 100 : percent);
                    // 进度条只许单调前进：多个文件各自 0→100% 时不会来回跳
                    if (v < lastPct) v = lastPct;
                    lastPct = v;
                    bar.Value = v / 100F;
                }
                if (text != null) lblText.Text = text;
                Application.DoEvents();
            }
            catch { }
        }

        public void Sub(string s)
        {
            try { lblSub.Text = s; Application.DoEvents(); } catch { }
        }

        public void Close2()
        {
            closing = true;
            try { Close(); } catch { }
            try { Application.DoEvents(); } catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 下载过程中别让用户关掉它
            if (!closing && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }
    }
}
