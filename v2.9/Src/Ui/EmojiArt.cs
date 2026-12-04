using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace VsLan
{
    /// <summary>
    /// 6 个默认表情图案：程序自己画，不依赖外部图片。
    /// 用户没自定义时就用这些（存在 %数据目录%\emoji\e1..e6.png，可被 EmojiForm 覆盖/恢复）。
    /// </summary>
    internal static class EmojiArt
    {
        public static string PathOf(int idx)
        {
            return System.IO.Path.Combine(Profile.EmojiDir, "e" + (idx % 6 + 1) + ".png");
        }

        /// <summary>缺哪个补哪个，不动用户自己选过的图</summary>
        public static void EnsureDefaults()
        {
            try
            {
                Directory.CreateDirectory(Profile.EmojiDir);
                for (int i = 0; i < 6; i++)
                {
                    string p = PathOf(i);
                    if (File.Exists(p) && new FileInfo(p).Length > 0) continue;
                    using (Bitmap b = Draw(i)) b.Save(p, ImageFormat.Png);
                }
            }
            catch (Exception e) { Profile.Log("[表情] 生成默认图案失败：" + e.Message); }
        }

        /// <summary>强制重画（「恢复」按钮用）</summary>
        public static bool Restore(int idx)
        {
            try
            {
                Directory.CreateDirectory(Profile.EmojiDir);
                string p = PathOf(idx);
                if (File.Exists(p)) File.Delete(p);
                using (Bitmap b = Draw(idx)) b.Save(p, ImageFormat.Png);
                return true;
            }
            catch { return false; }
        }

        /// <summary>默认图案的 PNG 字节（用来判断磁盘上那份是不是还是默认的）</summary>
        public static byte[] DefaultPng(int idx)
        {
            try
            {
                using (Bitmap b = Draw(idx))
                using (MemoryStream ms = new MemoryStream())
                {
                    b.Save(ms, ImageFormat.Png);
                    return ms.ToArray();
                }
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------
        static Bitmap Draw(int idx)
        {
            const int S = 128;
            Bitmap bmp = new Bitmap(S, S, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;

                Color face, line;
                switch (idx)
                {
                    case 0: face = Color.FromArgb(255, 205, 60); line = Color.FromArgb(150, 105, 10); break;   // 笑
                    case 1: face = Color.FromArgb(255, 190, 40); line = Color.FromArgb(150, 95, 0); break;     // 大笑
                    case 2: face = Color.FromArgb(240, 92, 84); line = Color.FromArgb(140, 30, 24); break;     // 怒
                    case 3: face = Color.FromArgb(120, 180, 255); line = Color.FromArgb(20, 80, 150); break;   // 哭
                    case 4: face = Color.FromArgb(255, 168, 90); line = Color.FromArgb(150, 80, 20); break;    // 惊
                    default: face = Color.FromArgb(130, 205, 140); line = Color.FromArgb(30, 110, 60); break;  // 汗
                }

                Rectangle body = new Rectangle(10, 10, S - 20, S - 20);
                using (LinearGradientBrush br = new LinearGradientBrush(
                    new Rectangle(0, 0, S, S), Lighten(face, 40), face, 90f))
                {
                    g.FillEllipse(br, body);
                }
                using (Pen p = new Pen(line, 6f)) g.DrawEllipse(p, body);

                SolidBrush ink = new SolidBrush(line);
                SolidBrush white = new SolidBrush(Color.White);
                try
                {
                    int eyeY = 52, lx = 44, rx = 84, eyeR = 9;

                    if (idx == 1)   // 大笑：眼睛画成弯线
                    {
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        {
                            g.DrawArc(p, lx - 12, eyeY - 10, 24, 18, 200, 140);
                            g.DrawArc(p, rx - 12, eyeY - 10, 24, 18, 200, 140);
                        }
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.FillPie(ink, new Rectangle(38, 64, 52, 46), 0, 180);
                        g.FillPie(white, new Rectangle(46, 76, 36, 26), 0, 180);
                    }
                    else if (idx == 2)   // 怒：斜眉 + 下弯嘴
                    {
                        g.FillEllipse(ink, lx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        g.FillEllipse(ink, rx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        {
                            g.DrawLine(p, lx - 14, eyeY - 20, lx + 8, eyeY - 10);
                            g.DrawLine(p, rx + 14, eyeY - 20, rx - 8, eyeY - 10);
                            g.DrawArc(p, new Rectangle(42, 84, 44, 26), 200, 140);
                        }
                    }
                    else if (idx == 3)   // 哭：竖眼 + 泪 + 下弯嘴
                    {
                        g.FillEllipse(ink, lx - eyeR + 2, eyeY - eyeR + 4, eyeR * 2 - 4, eyeR * 2 + 2);
                        g.FillEllipse(ink, rx - eyeR + 2, eyeY - eyeR + 4, eyeR * 2 - 4, eyeR * 2 + 2);
                        using (SolidBrush tear = new SolidBrush(Color.FromArgb(70, 150, 235)))
                        {
                            g.FillEllipse(tear, lx - 5, eyeY + 10, 10, 22);
                            g.FillEllipse(tear, rx - 5, eyeY + 10, 10, 22);
                        }
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(p, new Rectangle(42, 86, 44, 26), 200, 140);
                    }
                    else if (idx == 4)   // 惊：大眼 + O 嘴
                    {
                        g.FillEllipse(white, lx - 14, eyeY - 14, 28, 28);
                        g.FillEllipse(white, rx - 14, eyeY - 14, 28, 28);
                        using (Pen p = new Pen(line, 5f))
                        {
                            g.DrawEllipse(p, lx - 14, eyeY - 14, 28, 28);
                            g.DrawEllipse(p, rx - 14, eyeY - 14, 28, 28);
                        }
                        g.FillEllipse(ink, lx - 6, eyeY - 6, 12, 12);
                        g.FillEllipse(ink, rx - 6, eyeY - 6, 12, 12);
                        g.FillEllipse(ink, 54, 84, 20, 26);
                    }
                    else if (idx == 5)   // 汗：微笑 + 汗滴
                    {
                        g.FillEllipse(ink, lx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        g.FillEllipse(ink, rx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(p, new Rectangle(44, 74, 40, 30), 20, 140);
                        using (SolidBrush tear = new SolidBrush(Color.FromArgb(90, 175, 245)))
                        {
                            PointF[] pts = { new PointF(104, 34), new PointF(114, 56), new PointF(94, 56) };
                            g.FillPolygon(tear, pts);
                            g.FillEllipse(tear, 94, 46, 20, 18);
                        }
                    }
                    else            // 笑：弯眼 + 微笑
                    {
                        g.FillEllipse(ink, lx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        g.FillEllipse(ink, rx - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                        using (Pen p = new Pen(line, 6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                            g.DrawArc(p, new Rectangle(40, 70, 48, 34), 10, 160);
                        using (SolidBrush blush = new SolidBrush(Color.FromArgb(70, 255, 120, 120)))
                        {
                            g.FillEllipse(blush, 24, 74, 20, 13);
                            g.FillEllipse(blush, 84, 74, 20, 13);
                        }
                    }
                }
                finally { ink.Dispose(); white.Dispose(); }
            }
            return bmp;
        }

        static Color Lighten(Color c, int d)
        {
            return Color.FromArgb(255,
                Math.Min(255, c.R + d), Math.Min(255, c.G + d), Math.Min(255, c.B + d));
        }
    }
}
