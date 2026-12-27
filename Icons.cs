using System.Drawing;
using System.Drawing.Drawing2D;

namespace InputRouter
{
    static class Icons
    {
        public static readonly Color Blue = Color.FromArgb(30, 120, 255), Red = Color.FromArgb(235, 45, 50);

        /// <summary>Rounded tile, split diagonally when the colours differ, with a white pointer on top.</summary>
        public static Bitmap Draw(int n, Color a, Color b)
        {
            var bmp = new Bitmap(n, n);
            using (var g = Graphics.FromImage(bmp))
            using (var tile = new GraphicsPath())
            using (var arrow = new GraphicsPath())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(n / 100f, n / 100f);

                const float m = 3, d = 44, e = 97 - d;
                tile.AddArc(m, m, d, d, 180, 90);
                tile.AddArc(e, m, d, d, 270, 90);
                tile.AddArc(e, e, d, d, 0, 90);
                tile.AddArc(m, e, d, d, 90, 90);
                tile.CloseFigure();
                Fill(g, tile, a);
                if (a != b)
                {
                    g.SetClip(new Region(Half()), CombineMode.Replace);
                    Fill(g, tile, b);
                    g.ResetClip();
                }

                arrow.AddPolygon(new[]
                {
                    new PointF(33, 18), new PointF(33, 74), new PointF(46, 62), new PointF(55, 83),
                    new PointF(66, 78), new PointF(57, 58), new PointF(74, 57)
                });
                if (n >= 32)
                    using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                    {
                        g.TranslateTransform(3, 4);
                        g.FillPath(shadow, arrow);
                        g.TranslateTransform(-3, -4);
                    }
                using (var pen = new Pen(Color.White, 5) { LineJoin = LineJoin.Round }) g.DrawPath(pen, arrow);
                g.FillPath(Brushes.White, arrow);
            }
            return bmp;
        }

        static GraphicsPath Half()
        {
            var p = new GraphicsPath();
            p.AddPolygon(new[] { new PointF(68, 0), new PointF(100, 0), new PointF(100, 100), new PointF(32, 100) });
            return p;
        }

        static void Fill(Graphics g, GraphicsPath p, Color c)
        {
            using (var br = new LinearGradientBrush(new PointF(0, 0), new PointF(0, 100), Lighter(c), c)) g.FillPath(br, p);
        }

        static Color Lighter(Color c) =>
            Color.FromArgb(c.R + (255 - c.R) / 5, c.G + (255 - c.G) / 5, c.B + (255 - c.B) / 5);

        /// <summary>The handle lives as long as the program, so it is never destroyed.</summary>
        public static Icon Tray(Color c)
        {
            using (var b = Draw(System.Windows.Forms.SystemInformation.SmallIconSize.Width, c, c)) return Icon.FromHandle(b.GetHicon());
        }
    }
}
