using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>赞助窗口：中间放收款码，下面一句求赞助</summary>
    internal class SponsorForm : Form
    {
        public SponsorForm()
        {
            Text = "赞助开发";
            ClientSize = new Size(392, 552);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei", 9F);

            Label title = new Label();
            title.Text = "赞助开发";
            title.Font = new Font("Microsoft YaHei", 15F, FontStyle.Bold);
            title.ForeColor = Color.FromArgb(38, 42, 48);
            title.AutoSize = true;
            title.Location = new Point(20, 14);
            Controls.Add(title);

            Label hint = new Label();
            hint.Text = "苦逼高中生要没钱买咖啡了\n可以赞助一点助力开发吗";
            hint.Font = new Font("Microsoft YaHei", 8.5F);
            hint.ForeColor = Color.FromArgb(150, 156, 166);
            hint.AutoSize = true;
            hint.Location = new Point(22, 48);
            Controls.Add(hint);

            Panel line = new Panel();
            line.Location = new Point(0, 94);
            line.Size = new Size(ClientSize.Width, 1);
            line.BackColor = Color.FromArgb(232, 236, 241);
            Controls.Add(line);

            PictureBox pic = new PictureBox();
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.FromArgb(249, 250, 252);
            pic.BorderStyle = BorderStyle.FixedSingle;
            pic.Location = new Point(66, 106);
            pic.Size = new Size(260, 330);
            Image img = LoadQr();
            if (img != null)
            {
                pic.Image = img;
            }
            else
            {
                Label err = new Label();
                err.Text = "（收款码没打包进来）";
                err.AutoSize = true;
                err.ForeColor = Color.FromArgb(200, 60, 60);
                err.Location = new Point(60, 150);
                pic.Controls.Add(err);
            }
            Controls.Add(pic);

            Label thanks = new Label();
            thanks.Text = "赞助一点吧，求求了 ♡";
            thanks.Font = new Font("Microsoft YaHei", 12F, FontStyle.Bold);
            thanks.ForeColor = Color.FromArgb(24, 158, 88);
            thanks.AutoSize = false;
            thanks.Size = new Size(ClientSize.Width, 30);
            thanks.TextAlign = ContentAlignment.MiddleCenter;
            thanks.Location = new Point(0, 446);
            Controls.Add(thanks);

            Label sub = new Label();
            sub.Text = "微信扫码 · 金额随意 · 一点都是心意";
            sub.Font = new Font("Microsoft YaHei", 8F);
            sub.ForeColor = Color.FromArgb(160, 166, 176);
            sub.AutoSize = false;
            sub.Size = new Size(ClientSize.Width, 20);
            sub.TextAlign = ContentAlignment.MiddleCenter;
            sub.Location = new Point(0, 476);
            Controls.Add(sub);

            Button close = new Button();
            close.Text = "关闭";
            close.Size = new Size(104, 34);
            close.Location = new Point((ClientSize.Width - 104) / 2, 506);
            close.FlatStyle = FlatStyle.Flat;
            close.FlatAppearance.BorderColor = Color.FromArgb(226, 230, 236);
            close.BackColor = Color.White;
            close.ForeColor = Color.FromArgb(38, 42, 48);
            close.Font = new Font("Microsoft YaHei", 9.5F);
            close.Cursor = Cursors.Hand;
            close.Click += delegate { Close(); };
            Controls.Add(close);
        }

        static Image LoadQr()
        {
            try
            {
                byte[] data = Resources.SponsorImage;
                if (data == null || data.Length == 0) return null;
                using (MemoryStream ms = new MemoryStream(data))
                {
                    Image src = Image.FromStream(ms);
                    // 复制一份，避免 MemoryStream 释放后图片失效
                    Bitmap copy = new Bitmap(src.Width, src.Height);
                    using (Graphics g = Graphics.FromImage(copy)) g.DrawImage(src, 0, 0);
                    src.Dispose();
                    return copy;
                }
            }
            catch { return null; }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            base.OnKeyDown(e);
        }
    }
}
