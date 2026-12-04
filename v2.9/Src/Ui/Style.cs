using System;
using System.Drawing;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>统一视觉风格 + 控件工厂（全部返回 AntdUI 控件）</summary>
    internal static class Style
    {
        public static readonly Color Bg = Color.White;
        public static readonly Color Card = Color.FromArgb(250, 251, 253);
        public static readonly Color Line = Color.FromArgb(226, 230, 236);
        public static readonly Color Accent = Color.FromArgb(22, 119, 255);
        public static readonly Color AccentDark = Color.FromArgb(9, 88, 217);
        public static readonly Color Text = Color.FromArgb(38, 42, 48);
        public static readonly Color Muted = Color.FromArgb(122, 130, 142);
        public static readonly Color Ok = Color.FromArgb(24, 150, 88);
        public static readonly Color Warn = Color.FromArgb(214, 138, 20);
        public static readonly Color Bad = Color.FromArgb(206, 62, 62);

        public static Font FontUI { get { return new Font("Microsoft YaHei", 9F); } }
        public static Font FontSmall { get { return new Font("Microsoft YaHei", 8F); } }
        public static Font FontBig { get { return new Font("Microsoft YaHei", 15F, FontStyle.Bold); } }
        public static Font FontMono { get { return new Font("Consolas", 13F, FontStyle.Bold); } }

        public static AntdUI.Label Label(string text, int x, int y, Color c, Font f)
        {
            AntdUI.Label l = new AntdUI.Label();
            l.Text = text;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            l.ForeColor = c;
            l.Font = f;
            l.BackColor = Color.Transparent;
            return l;
        }

        public static AntdUI.Button Primary(string text, int x, int y, int w, int h)
        {
            AntdUI.Button b = new AntdUI.Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Type = AntdUI.TTypeMini.Primary;
            b.Radius = 6;
            b.Font = new Font("Microsoft YaHei", 10F, FontStyle.Bold);
            b.Cursor = Cursors.Hand;
            return b;
        }

        public static AntdUI.Button Ghost(string text, int x, int y, int w, int h)
        {
            AntdUI.Button b = new AntdUI.Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Radius = 6;
            b.Font = FontUI;
            b.Cursor = Cursors.Hand;
            return b;
        }

        public static AntdUI.Input Box(int x, int y, int w, int h)
        {
            AntdUI.Input t = new AntdUI.Input();
            t.Location = new Point(x, y);
            t.Size = new Size(w, h);
            t.Font = FontUI;
            t.BackColor = Color.White;
            t.ForeColor = Text;
            return t;
        }

        public static Panel CardPanel(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.Location = new Point(x, y);
            p.Size = new Size(w, h);
            p.BackColor = Card;
            p.Paint += delegate (object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Line))
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            };
            return p;
        }
    }
}