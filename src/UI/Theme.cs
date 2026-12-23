using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace PingWatch
{
    static class Theme
    {
        public static readonly Color Bg = Hex(0x0E1014);
        public static readonly Color Sidebar = Hex(0x13161C);
        public static readonly Color Card = Hex(0x191D25);
        public static readonly Color CardHi = Hex(0x222733);
        public static readonly Color Input = Hex(0x111419);
        public static readonly Color Border = Hex(0x272C37);
        public static readonly Color Text = Hex(0xE8EBF1);
        public static readonly Color Sub = Hex(0x9AA3B4);
        public static readonly Color Muted = Hex(0x646C7E);
        public static readonly Color Accent = Hex(0x7C8CFF);
        public static readonly Color Ok = Hex(0x34D399);
        public static readonly Color Warn = Hex(0xFBBF24);
        public static readonly Color Bad = Hex(0xF87171);
        public static readonly Color Info = Hex(0x60A5FA);
        public static readonly Color[] Series = { Hex(0x38BDF8), Hex(0xA78BFA), Hex(0x34D399), Hex(0xF472B6), Hex(0xFBBF24), Hex(0x94A3B8) };

        // UI 배율. 모니터 DPI를 따르되 화면이 작으면 MainForm.FitScale이 줄인다.
        public static float Scale = 1f;

        public static int S(float v)
        {
            return (int)Math.Round(v * Scale);
        }

        // 바뀌었으면 true. 글꼴은 픽셀 단위라 배율이 바뀌면 캐시를 새로 만든다.
        // 예전 Font 객체는 아직 컨트롤이 쓰고 있을 수 있어 Dispose하지 않는다 (배율 변경은 드물다).
        public static bool SetScale(float s)
        {
            if (s <= 0 || Math.Abs(s - Scale) < 0.01f) return false;
            Scale = s;
            fonts.Clear();
            Array.Clear(uiFonts, 0, uiFonts.Length);
            Array.Clear(boldFonts, 0, boldFonts.Length);
            Array.Clear(numFonts, 0, numFonts.Length);
            Array.Clear(glyphFonts, 0, glyphFonts.Length);
            return true;
        }

        static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
        // 0.5pt 단위 크기는 pt*2를 칸 번호로 바로 찾는다 (23.5pt까지). 그 밖의 크기만 위 사전을 쓴다.
        static readonly Font[] uiFonts = new Font[48];
        static readonly Font[] boldFonts = new Font[48];
        static readonly Font[] numFonts = new Font[48];
        static readonly Font[] glyphFonts = new Font[48];

        public static Font Ui(float pt) { return Get(uiFonts, "Malgun Gothic", pt, FontStyle.Regular); }
        public static Font Bold(float pt) { return Get(boldFonts, "Malgun Gothic", pt, FontStyle.Bold); }
        public static Font Num(float pt) { return Get(numFonts, "Segoe UI Semibold", pt, FontStyle.Regular); }
        public static Font Glyph(float pt) { return Get(glyphFonts, "Segoe MDL2 Assets", pt, FontStyle.Regular); }

        // 포인트 단위 글꼴은 시스템 DPI로만 커지므로, 현재 모니터 배율을 반영한 픽셀 크기로 만든다.
        static Font Get(Font[] table, string family, float pt, FontStyle style)
        {
            int slot = (int)(pt * 2f);
            if (slot >= 0 && slot < table.Length && slot * 0.5f == pt)
            {
                Font cached = table[slot];
                if (cached == null)
                {
                    cached = new Font(family, pt * 96f / 72f * Scale, style, GraphicsUnit.Pixel);
                    table[slot] = cached;
                }
                return cached;
            }
            string key = family + "|" + pt + "|" + (int)style;
            Font f;
            if (!fonts.TryGetValue(key, out f))
            {
                f = new Font(family, pt * 96f / 72f * Scale, style, GraphicsUnit.Pixel);
                fonts[key] = f;
            }
            return f;
        }

        public static Color Hex(int rgb)
        {
            return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        }

        public static Color Fade(Color c, int alpha)
        {
            return Color.FromArgb(alpha, c.R, c.G, c.B);
        }

        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Box(Graphics g, Rectangle r, Color fill, Color border, int radius)
        {
            if (r.Width <= 1 || r.Height <= 1) return;
            var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1);
            using (GraphicsPath p = Round(rf, radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, p);
                if (border.A > 0)
                {
                    using (var pen = new Pen(border)) g.DrawPath(pen, p);
                }
            }
        }

        public static void Dot(Graphics g, float cx, float cy, float d, Color c)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, cx - d / 2, cy - d / 2, d, d);
        }

        public const TextFormatFlags L = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        public const TextFormatFlags R = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        public const TextFormatFlags C = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        public const TextFormatFlags Wrap = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak;
        // 칸보다 길면 온전히 들어가는 줄까지만 보이고 끝에 …이 붙는다. TextBoxControl이 없으면 …은 안 붙고 마지막 줄이 반쯤 잘려 보인다.
        public const TextFormatFlags Fold = Wrap | TextFormatFlags.EndEllipsis | TextFormatFlags.TextBoxControl;

        public static void Draw(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags)
        {
            // 배율에 따라 글자의 줄 높이가 칸보다 1~2픽셀 커진다(125%, 175%). 그 때문에 한 줄이 통째로 빠지지 않게 조금 봐준다.
            if ((flags & Fold) == Fold) r.Height += S(2);
            TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        // 목록 한 줄에 들어가는 글. 한 줄에 다 안 들어가면 두 줄로 접어 세로 가운데에 그린다.
        public static void DrawRow(Graphics g, string s, Font f, Color c, Rectangle r)
        {
            Size one = Measure(s, f);
            if (one.Width <= r.Width)
            {
                Draw(g, s, f, c, r, L);
                return;
            }
            int h = Math.Min(WrapHeight(s, f, r.Width), one.Height * 2);
            Draw(g, s, f, c, new Rectangle(r.X, r.Y + (r.Height - h) / 2, r.Width, h), Fold);
        }

        // Graphics 없는 MeasureText 오버로드는 NoPadding을 무시해서 폭이 크게 나온다. 화면 DC로 잰다(UI 스레드 전용).
        static Graphics measurer;

        static Graphics Measurer
        {
            get
            {
                if (measurer == null) measurer = Graphics.FromHwnd(IntPtr.Zero);
                return measurer;
            }
        }

        public static Size Measure(string s, Font f)
        {
            return TextRenderer.MeasureText(Measurer, s, f, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        public static int WrapHeight(string s, Font f, int width)
        {
            if (string.IsNullOrEmpty(s) || width <= 0) return 0;
            return TextRenderer.MeasureText(Measurer, s, f, new Size(width, int.MaxValue), Wrap | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Height;
        }

        // 둥근 알약 모양 라벨. 그린 폭을 돌려준다.
        public static int Chip(Graphics g, string text, Font f, Color fg, Color bg, int x, int y, int h)
        {
            int w = Measure(text, f).Width + S(16);
            Box(g, new Rectangle(x, y, w, h), bg, Color.Transparent, h / 2);
            Draw(g, text, f, fg, new Rectangle(x, y, w, h), C);
            return w;
        }

        public static Color For(Category c)
        {
            switch (c)
            {
                case Category.Local: return Hex(0xFB923C);
                case Category.Line: return Warn;
                case Category.Beyond: return Hex(0xA78BFA);
                default: return Hex(0x94A3B8);
            }
        }

        public static Color For(Level l)
        {
            return l == Level.Warn ? Warn : l == Level.Ok ? Ok : Info;
        }
    }

    static class Icons
    {
        static PointF P(RectangleF r, float x, float y)
        {
            return new PointF(r.X + r.Width * x, r.Y + r.Height * y);
        }

        public static void Pulse(Graphics g, RectangleF r, Color color, float width)
        {
            PointF[] pts = { P(r, .16f, .56f), P(r, .36f, .56f), P(r, .46f, .28f), P(r, .58f, .76f), P(r, .68f, .48f), P(r, .84f, .48f) };
            using (var pen = new Pen(color, width))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLines(pen, pts);
            }
        }

        public static void Logo(Graphics g, Rectangle r)
        {
            using (GraphicsPath path = Theme.Round(r, r.Width * 0.3f))
            using (var b = new LinearGradientBrush(r, Theme.Accent, Theme.Series[0], 45f))
            {
                g.FillPath(b, path);
            }
            Pulse(g, r, Color.White, Math.Max(1.5f, r.Width / 12f));
        }

        // 트레이 아이콘: 상태 색 사각형 + 흰 맥박선. 반환된 handle은 다 쓰면 DestroyIcon 해야 한다.
        public static Icon Tray(Color c, out IntPtr handle)
        {
            int sz = SystemInformation.SmallIconSize.Width;
            using (var bmp = new Bitmap(sz, sz, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    var r = new RectangleF(0.5f, 0.5f, sz - 1f, sz - 1f);
                    using (GraphicsPath path = Theme.Round(r, sz * 0.28f))
                    using (var b = new SolidBrush(c))
                    {
                        g.FillPath(b, path);
                    }
                    Pulse(g, r, Color.White, Math.Max(1.4f, sz / 9f));
                }
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }
    }
}
