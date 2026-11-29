using System;
using System.Drawing;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>
    /// 统一的下载/更新进度窗：程序更新和游戏文件更新都用它。
    /// 用法：new UpdateForm("正在下载新版本") → Show() → 循环里 Set("45%（440/980 KB）", 45) → Close()
    /// 内部 DoEvents，调用方在哪个线程都能刷。
    /// </summary>
    internal class UpdateForm : Form
    {
        readonly Label lblText;
        readonly ProgressBar bar;
        readonly Label lblSub;
        bool closing;

        public UpdateForm(string title, string subtitle)
        {
            Text = title;
            ClientSize = new Size(420, 132);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ControlBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Color.White;
            Font = Style.FontUI;
            ShowInTaskbar = false;

            Label head = Style.Label(title, 20, 14, Style.Text,
                new Font("Microsoft YaHei", 10F, FontStyle.Bold));
            Controls.Add(head);

            lblSub = Style.Label(subtitle, 20, 40, Style.Muted, Style.FontSmall);
            Controls.Add(lblSub);

            bar = new ProgressBar();
            bar.Location = new Point(20, 62);
            bar.Size = new Size(380, 18);
            bar.Minimum = 0;
            bar.Maximum = 100;
            bar.Style = ProgressBarStyle.Continuous;
            Controls.Add(bar);

            lblText = Style.Label("准备中…", 20, 88, Style.Muted, Style.FontSmall);
            Controls.Add(lblText);
        }

        /// <summary>非模态用法（调用方自己就是 UI 线程外的独立线程）</summary>
        public void Begin()
        {
            Show();
            Application.DoEvents();
        }

        /// <summary>百分比 + 文字；percent < 0 表示不确定进度</summary>
        public void Set(int percent, string text)
        {
            if (closing) return;
            try
            {
                if (percent < 0)
                {
                    if (bar.Style != ProgressBarStyle.Marquee)
                    {
                        bar.Style = ProgressBarStyle.Marquee;
                        bar.MarqueeAnimationSpeed = 30;
                    }
                }
                else
                {
                    if (bar.Style != ProgressBarStyle.Continuous)
                    {
                        bar.Style = ProgressBarStyle.Continuous;
                    }
                    int v = percent < 0 ? 0 : (percent > 100 ? 100 : percent);
                    bar.Value = v;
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
