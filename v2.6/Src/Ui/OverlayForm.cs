using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>游戏内叠加层：显示双方昵称、延迟、表情气泡（逐像素透明，鼠标穿透）</summary>
    internal class OverlayForm : Form
    {
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT ppsrc,
            int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }

        const int ULW_ALPHA = 2;
        const byte AC_SRC_OVER = 0, AC_SRC_ALPHA = 1;
        const int WS_EX_TRANSPARENT = 0x00000020;
        const int WS_EX_TOOLWINDOW = 0x00000080;
        const int WS_EX_LAYERED = 0x00080000;
        const int WS_EX_NOACTIVATE = 0x08000000;

        public new bool Enabled = true;
        public bool IAm1P = true;
        public string MyNick = "";
        public string PeerNick = "", PeerCode = "";
        public int Rtt = -1;

        IntPtr gameHwnd = IntPtr.Zero;
        DateTime lastScan = DateTime.MinValue;
        Rectangle content;

        class Bubble { public bool Mine; public int Idx; public DateTime Born; }
        readonly Bubble[] bubbles = new Bubble[2];

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;

            Timer t = new Timer();
            t.Interval = 60;
            t.Tick += delegate { Tick(); };
            t.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void Emoji(bool mine, int idx)
        {
            bubbles[mine ? 0 : 1] = new Bubble { Mine = mine, Idx = idx, Born = DateTime.Now };
        }

        void Tick()
        {
            if (!Enabled || string.IsNullOrEmpty(PeerNick)) { if (Visible) Hide(); return; }

            if (gameHwnd == IntPtr.Zero || !IsWindowVisible(gameHwnd))
            {
                if ((DateTime.Now - lastScan).TotalMilliseconds < 2000) { if (Visible) Hide(); return; }
                lastScan = DateTime.Now;
                gameHwnd = GameWindow.Find();
                if (gameHwnd == IntPtr.Zero) { if (Visible) Hide(); return; }
            }
            if (GetForegroundWindow() != gameHwnd) { if (Visible) Hide(); return; }

            RECT r;
            if (!GetClientRect(gameHwnd, out r)) { if (Visible) Hide(); return; }
            POINT p = new POINT();
            ClientToScreen(gameHwnd, ref p);
            int w = r.R - r.L, h = r.B - r.T;
            if (w <= 0 || h <= 0) { if (Visible) Hide(); return; }

            content = Content43(p.X, p.Y, w, h);
            for (int i = 0; i < 2; i++)
                if (bubbles[i] != null && (DateTime.Now - bubbles[i].Born).TotalMilliseconds > 1800)
                    bubbles[i] = null;

            Render(p.X, p.Y, w, h);
            if (!Visible) Show();
        }

        static Rectangle Content43(int sx, int sy, int w, int h)
        {
            const double Ratio = 4.0 / 3.0;
            double cur = (double)w / h;
            int cw, ch;
            if (cur > Ratio) { ch = h; cw = (int)Math.Round(h * Ratio); }
            else { cw = w; ch = (int)Math.Round(w / Ratio); }
            return new Rectangle(sx + (w - cw) / 2, sy + (h - ch) / 2, cw, ch);
        }

        void Render(int x, int y, int w, int h)
        {
            try
            {
                using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    int cx = content.X - x, cy = content.Y - y;
                    int cw = content.Width, ch = content.Height;

                    string left = IAm1P ? MyNick : PeerNick;
                    string right = IAm1P ? PeerNick : MyNick;
                    bool leftIsMe = IAm1P;

                    int idY = cy + (int)(ch * 0.02);
                    DrawName(g, cx + (int)(cw * 0.14), idY, left, leftIsMe ? Style.Accent : Color.FromArgb(210, 120, 30), true);
                    DrawName(g, cx + (int)(cw * 0.86), idY, right, leftIsMe ? Color.FromArgb(210, 120, 30) : Style.Accent, false);

                    for (int i = 0; i < 2; i++)
                    {
                        Bubble b = bubbles[i];
                        if (b == null) continue;
                        bool onLeft = (b.Mine == IAm1P);
                        DrawBubble(g, b, onLeft, cx, cy, cw, ch);
                    }

                    if (Rtt >= 0) DrawRtt(g, cx, cy, cw, ch);

                    PushToWindow(bmp, x, y, w, h);
                }
            }
            catch { }
        }

        void PushToWindow(Bitmap bmp, int x, int y, int w, int h)
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(mem, hbmp);
            try
            {
                SIZE sz = new SIZE { CX = w, CY = h };
                POINT src = new POINT { X = 0, Y = 0 };
                POINT dst = new POINT { X = x, Y = y };
                BLENDFUNCTION bf = new BLENDFUNCTION { Op = AC_SRC_OVER, Flags = 0, Alpha = 255, Format = AC_SRC_ALPHA };
                UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref bf, ULW_ALPHA);
            }
            finally
            {
                SelectObject(mem, old);
                DeleteObject(hbmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        static GraphicsPath Round(Rectangle r, int rad)
        {
            GraphicsPath p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void DrawName(Graphics g, int x, int y, string text, Color color, bool leftSide)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (Font f = new Font("Microsoft YaHei", 11.5F, FontStyle.Bold))
            {
                SizeF sz = g.MeasureString(text, f);
                int padX = 10, padY = 4;
                int bw = (int)sz.Width + padX * 2;
                int bh = (int)sz.Height + padY * 2;
                int bx = leftSide ? x : x - bw;
                Rectangle box = new Rectangle(bx, y, bw, bh);
                using (GraphicsPath gp = Round(box, 7))
                {
                    using (SolidBrush fill = new SolidBrush(Color.FromArgb(232, 0, 0, 0)))
                        g.FillPath(fill, gp);
                    using (Pen pen = new Pen(Color.FromArgb(200, color), 2))
                        g.DrawPath(pen, gp);
                }
                using (SolidBrush br = new SolidBrush(color))
                    g.DrawString(text, f, br, bx + padX, y + padY);
            }
        }

        void DrawRtt(Graphics g, int cx, int cy, int cw, int ch)
        {
            string t = Rtt + " ms";
            using (Font f = new Font("Microsoft YaHei", 9.5F))
            {
                SizeF sz = g.MeasureString(t, f);
                int padX = 7, padY = 3;
                int bw = (int)sz.Width + padX * 2, bh = (int)sz.Height + padY * 2;
                int bx = cx + cw - bw - (int)(cw * 0.012);
                int by = cy + ch - bh - (int)(ch * 0.012);
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
                using (GraphicsPath gp = Round(new Rectangle(bx, by, bw, bh), 4))
                    g.FillPath(bg, gp);
                using (SolidBrush br = new SolidBrush(Color.White))
                    g.DrawString(t, f, br, bx + padX, by + padY);
            }
        }

        void DrawBubble(Graphics g, Bubble b, bool left, int cx, int cy, int cw, int ch)
        {
            double age = (DateTime.Now - b.Born).TotalMilliseconds;
            int alpha = age > 1400 ? (int)(255 * (1800 - age) / 400) : 255;
            if (alpha < 0) alpha = 0;
            if (alpha > 255) alpha = 255;

            int size = Math.Max(86, (int)(ch * 0.18));
            int bx = left ? cx + (int)(cw * 0.03) : cx + (int)(cw * 0.97) - size;
            int by = cy + (int)(ch * 0.09);

            double t = Math.Min(1.0, age / 220.0);
            double ease = 1 - Math.Pow(1 - t, 3);
            int size2 = (int)(size * (0.25 + 0.75 * ease));
            if (size2 < 6) size2 = 6;

            using (SolidBrush bg = new SolidBrush(Color.FromArgb(Math.Min(alpha, 190), 255, 255, 255)))
            using (GraphicsPath gp = Round(new Rectangle(bx, by, size, size), 10))
                g.FillPath(bg, gp);
            using (Pen pen = new Pen(Color.FromArgb(alpha, 120, 80, 40), 3))
            using (GraphicsPath gp2 = Round(new Rectangle(bx, by, size, size), 10))
                g.DrawPath(pen, gp2);

            DrawEmoji(g, new Rectangle(bx + (size - size2) / 2, by + (size - size2) / 2, size2, size2), b.Idx, alpha);
        }

        void DrawEmoji(Graphics g, Rectangle r, int idx, int alpha)
        {
            // 优先用用户自定义图片
            try
            {
                string p = System.IO.Path.Combine(Profile.EmojiDir, "e" + (idx % 6 + 1) + ".png");
                if (System.IO.File.Exists(p))
                {
                    using (Image im = Image.FromFile(p))
                    {
                        ImageAttributes ia = new ImageAttributes();
                        ColorMatrix cm = new ColorMatrix();
                        cm.Matrix33 = alpha / 255f;
                        ia.SetColorMatrix(cm);
                        g.DrawImage(im, r, 0, 0, im.Width, im.Height, GraphicsUnit.Pixel, ia);
                        ia.Dispose();
                    }
                    return;
                }
            }
            catch { }

            // 没有图片就画一个像素表情
            int w = r.Width, h = r.Height;
            Color ink = Color.FromArgb(alpha, 52, 58, 66);
            Color red = Color.FromArgb(alpha, 216, 68, 68);
            Color blue = Color.FromArgb(alpha, 60, 130, 220);
            using (SolidBrush b = new SolidBrush(ink))
            using (Pen pen = new Pen(ink, Math.Max(2, w / 14)))
            using (Pen pred = new Pen(red, Math.Max(2, w / 12)))
            using (SolidBrush bblue = new SolidBrush(blue))
            {
                int eye = Math.Max(2, w / 7);
                switch (idx % 6)
                {
                    case 0:   // 生气
                        g.DrawLine(pen, r.X + w / 4, r.Y + h / 4, r.X + w / 2 - w / 8, r.Y + h / 3);
                        g.DrawLine(pen, r.X + w * 3 / 4, r.Y + h / 4, r.X + w / 2 + w / 8, r.Y + h / 3);
                        g.DrawArc(pred, r.X + w / 5, r.Y + h / 2, w * 3 / 5, h / 3, 200, 140);
                        break;
                    case 1:   // 得意
                        g.FillEllipse(b, r.X + w / 5, r.Y + h / 3, eye, eye / 2);
                        g.FillEllipse(b, r.X + w * 3 / 5, r.Y + h / 3, eye, eye / 2);
                        g.DrawArc(pen, r.X + w / 4, r.Y + h / 2, w / 2, h / 3, 10, 160);
                        break;
                    case 2:   // 皱眉
                        g.DrawLine(pen, r.X + w / 5, r.Y + h / 3, r.X + w * 2 / 5, r.Y + h / 3);
                        g.DrawLine(pen, r.X + w * 3 / 5, r.Y + h / 3, r.X + w * 4 / 5, r.Y + h / 3);
                        g.DrawLine(pen, r.X + w / 3, r.Y + h * 2 / 3, r.X + w * 2 / 3, r.Y + h * 2 / 3);
                        break;
                    case 3:   // 摸头
                        g.FillEllipse(b, r.X + w / 5, r.Y + h / 2, eye, eye);
                        g.FillEllipse(b, r.X + w * 3 / 5, r.Y + h / 2, eye, eye);
                        g.DrawArc(pen, r.X + w / 4, r.Y + h / 2, w / 2, h / 4, 20, 140);
                        g.FillRectangle(b, r.X + w / 4, r.Y + h / 5, w / 2, Math.Max(2, h / 16));
                        break;
                    case 4:   // 大笑
                        g.DrawArc(pen, r.X + w / 5, r.Y + h / 4, w / 4, h / 4, 200, 140);
                        g.DrawArc(pen, r.X + w * 3 / 5, r.Y + h / 4, w / 4, h / 4, 200, 140);
                        g.FillPie(b, r.X + w / 5, r.Y + h / 2, w * 3 / 5, h / 3, 0, 180);
                        break;
                    default:  // 吐气
                        g.FillEllipse(bblue, r.X + w / 5, r.Y + h / 3, eye, eye);
                        g.FillEllipse(bblue, r.X + w * 3 / 5, r.Y + h / 3, eye, eye);
                        g.DrawArc(pen, r.X + w / 3, r.Y + h * 2 / 3, w / 4, h / 6, 200, 140);
                        break;
                }
            }
        }
    }
}
