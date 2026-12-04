using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>表情设置：6 个表情的触发键 + 图片</summary>
    internal class EmojiForm : Form
    {
        readonly AntdUI.Button[] keyBtns = new AntdUI.Button[6];
        readonly AntdUI.Label[] imgLabels = new AntdUI.Label[6];
        readonly PictureBox[] previews = new PictureBox[6];
        readonly Keys[] keys;

        public EmojiForm()
        {
            try { Icon = Resources.AppIcon; } catch { }
            keys = (Keys[])KeyHook.EmojiKeys.Clone();
            EmojiArt.EnsureDefaults();

            Text = "表情按键设置";
            ClientSize = new Size(560, 380);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.White;
            Font = Style.FontUI;

            Controls.Add(Style.Label("打游戏时按下面的键，双方都会看到这个表情", 24, 14, Style.Muted, Style.FontSmall));

            for (int i = 0; i < 6; i++)
            {
                int idx = i;
                int y = 44 + i * 48;

                Controls.Add(Style.Label("表情 " + (i + 1), 24, y + 8, Style.Text, Style.FontUI));

                AntdUI.Button b = Style.Ghost(KeyName(keys[i]), 96, y, 96, 32);
                b.Click += delegate
                {
                    b.Text = "按键…";
                    b.Focus();
                };
                b.KeyDown += delegate (object s, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Escape) { b.Text = KeyName(keys[idx]); return; }
                    keys[idx] = e.KeyCode;
                    b.Text = KeyName(keys[idx]);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                };
                keyBtns[i] = b;
                Controls.Add(b);

                PictureBox pv = new PictureBox();
                pv.SizeMode = PictureBoxSizeMode.Zoom;
                pv.Location = new Point(206, y + 2);
                pv.Size = new Size(44, 44);
                pv.BackColor = Color.FromArgb(249, 250, 252);
                pv.BorderStyle = BorderStyle.FixedSingle;
                LoadPreview(pv, i);
                previews[i] = pv;
                Controls.Add(pv);

                bool custom = IsCustom(i);
                AntdUI.Label lab = Style.Label(custom ? "自定义" : "默认", 258, y + 14, custom ? Style.Ok : Style.Muted, Style.FontSmall);
                imgLabels[i] = lab;
                Controls.Add(lab);

                AntdUI.Button pick = Style.Ghost("选择图片…", 330, y, 96, 32);
                pick.Click += delegate
                {
                    using (OpenFileDialog ofd = new OpenFileDialog())
                    {
                        ofd.Filter = "图片 (*.png;*.jpg;*.bmp)|*.png;*.jpg;*.bmp";
                        if (ofd.ShowDialog(this) != DialogResult.OK) return;
                        try
                        {
                            Directory.CreateDirectory(Profile.EmojiDir);
                            using (Image src = Image.FromFile(ofd.FileName))
                            using (Bitmap bmp = new Bitmap(src))
                                bmp.Save(Path.Combine(Profile.EmojiDir, "e" + (idx + 1) + ".png"),
                                         System.Drawing.Imaging.ImageFormat.Png);
                            imgLabels[idx].Text = "自定义";
                            imgLabels[idx].ForeColor = Style.Ok;
                            LoadPreview(previews[idx], idx);
                        }
                        catch (Exception ex) { MessageBox.Show(this, "失败：" + ex.Message); }
                    }
                };
                Controls.Add(pick);

                AntdUI.Button clear = Style.Ghost("恢复", 434, y, 70, 32);
                clear.Click += delegate
                {
                    try
                    {
                        EmojiArt.Restore(idx);
                        imgLabels[idx].Text = "默认";
                        imgLabels[idx].ForeColor = Style.Muted;
                        LoadPreview(previews[idx], idx);
                    }
                    catch { }
                };
                Controls.Add(clear);
            }

            AntdUI.Button ok = Style.Primary("保存", 240, 330, 110, 34);
            ok.Click += delegate
            {
                KeyHook.SaveKeys(keys);
                KeyHook.EmojiKeys = keys;
                Close();
            };
            Controls.Add(ok);

            AntdUI.Button cancel = Style.Ghost("取消", 366, 330, 110, 34);
            cancel.Click += delegate { Close(); };
            Controls.Add(cancel);
        }

        /// <summary>把表情图片读进预览框（读不到就用内存里的默认图案）</summary>
        static void LoadPreview(PictureBox box, int i)
        {
            try
            {
                string p = EmojiArt.PathOf(i);
                if (box.Image != null) { Image old = box.Image; box.Image = null; old.Dispose(); }
                if (File.Exists(p))
                {
                    using (FileStream fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (Image src = Image.FromStream(fs))
                    {
                        Bitmap copy = new Bitmap(96, 96);
                        using (Graphics g = Graphics.FromImage(copy))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            g.DrawImage(src, 0, 0, 96, 96);
                        }
                        box.Image = copy;
                    }
                }
            }
            catch { }
        }

        /// <summary>磁盘上那份是不是用户自己选的（和默认图案字节不同）</summary>
        static bool IsCustom(int i)
        {
            try
            {
                string p = EmojiArt.PathOf(i);
                if (!File.Exists(p)) return false;
                byte[] cur = File.ReadAllBytes(p);
                byte[] def = EmojiArt.DefaultPng(i);
                if (def == null || cur.Length != def.Length) return true;
                for (int k = 0; k < cur.Length; k++) if (cur[k] != def[k]) return true;
                return false;
            }
            catch { return false; }
        }

        static bool HasImage(int i)
        {
            try { return File.Exists(Path.Combine(Profile.EmojiDir, "e" + (i + 1) + ".png")); }
            catch { return false; }
        }

        public static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((int)(k - Keys.D0)).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "小键盘" + ((int)(k - Keys.NumPad0));
            if (k >= Keys.A && k <= Keys.Z) return k.ToString();
            if (k == Keys.Space) return "空格";
            if (k == Keys.ShiftKey || k == Keys.LShiftKey) return "Shift";
            if (k == Keys.ControlKey || k == Keys.LControlKey) return "Ctrl";
            if (k == Keys.Menu || k == Keys.LMenu) return "Alt";
            return k.ToString();
        }
    }
}
