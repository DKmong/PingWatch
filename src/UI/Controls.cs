using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace PingWatch
{
    // 직접 그리는 컨트롤의 공통 바탕. 자식 창(HWND)을 줄이려고 화면 대부분을 이걸로 그린다.
    class Canvas : Control
    {
        public Canvas()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            // 대부분은 보기만 하는 그림이라 Tab으로 거치지 않는다. 누를 수 있는 것만 AllowFocus를 부른다.
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
        }

        protected void AllowFocus()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
        }

        // 키보드로 옮겨 온 초점에만 테두리를 그린다 (마우스로 누른 것까지 그리면 어수선하다).
        protected bool ShowRing { get { return Focused && ShowFocusCues; } }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected static int S(float v)
        {
            return Theme.S(v);
        }

        // 이번 그리기에서 다시 칠해야 하는 영역. 일부만 무효화됐을 때 Render가 나머지를 건너뛰는 데 쓴다.
        protected Rectangle Dirty;

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Dirty = e.ClipRectangle;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Render(g);
        }

        protected virtual void Render(Graphics g) { }

        // 모니터 배율이 바뀌었을 때. 그림은 매번 Theme.S로 다시 계산되므로 미리 잰 값만 새로 잡으면 된다.
        public virtual void ScaleChanged()
        {
            Invalidate();
        }
    }

    sealed class Sidebar : Canvas
    {
        // 순서는 MainForm의 화면 번호와 같다.
        static readonly string[] Titles = { "대시보드", "튐 기록", "지난 기록", "튐 해결 가이드", "버벅임 기록", "점검 결과", "최적화", "설정" };
        static readonly string[] Glyphs = { "\uE9D2", "\uE81C", "\uE787", "\uE90F", "\uE7FC", "\uE9D5", "\uE945", "\uE713" };
        int selected;
        int hover = -1;
        readonly int[] Badges = new int[8];
        public readonly Color[] BadgeColors = { Theme.Accent, Theme.Bad, Theme.Accent, Theme.Accent, Theme.Warn, Theme.Warn, Theme.Warn, Theme.Accent };
        string StatusTitle = "준비 중";
        string StatusSub = "";
        public string Footer = "";
        Color StatusColor = Theme.Accent;
        public event Action<int> PageSelected;

        public Sidebar()
        {
            BackColor = Theme.Sidebar;
            AccessibleName = "화면 목록";
            AllowFocus();
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int to = e.KeyCode == Keys.Up ? selected - 1 : e.KeyCode == Keys.Down ? selected + 1 : -1;
            if (to < 0 || to >= Titles.Length) return;
            e.Handled = true;
            if (PageSelected != null) PageSelected(to);
        }

        public int SelectedIndex
        {
            get { return selected; }
            set
            {
                selected = value;
                Invalidate();
            }
        }

        Rectangle Item(int i)
        {
            return new Rectangle(S(14), S(104) + i * S(46), Width - S(28), S(40));
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < Titles.Length; i++) if (Item(i).Contains(p)) return i;
            return -1;
        }

        Rectangle StatusRect()
        {
            return new Rectangle(S(14), Height - S(112), Width - S(28), S(96));
        }

        // 매초 불리므로 바뀐 게 있을 때만, 상태 카드 자리만 다시 그린다.
        public void SetStatus(Color color, string title, string sub)
        {
            if (color.ToArgb() == StatusColor.ToArgb() && title == StatusTitle && sub == StatusSub) return;
            StatusColor = color;
            StatusTitle = title;
            StatusSub = sub;
            Invalidate(StatusRect());
        }

        public void SetBadge(int index, int count)
        {
            if (index < 0 || index >= Badges.Length || Badges[index] == count) return;
            Badges[index] = count;
            Invalidate(Item(index));
        }

        // 가장자리 안티앨리어싱이 사각형 밖 1px까지 번질 수 있어 여유를 두고 판단한다.
        bool Touches(Rectangle r)
        {
            return Dirty.IntersectsWith(Rectangle.Inflate(r, 2, 2));
        }

        protected override void Render(Graphics g)
        {
            var logo = new Rectangle(S(20), S(30), S(36), S(36));
            var name = new Rectangle(logo.Right + S(12), logo.Y - S(4), Width, S(26));
            var tag = new Rectangle(logo.Right + S(12), logo.Y + S(20), Width, S(18));
            if (Touches(logo) || Touches(name) || Touches(tag))
            {
                Icons.Logo(g, logo);
                Theme.Draw(g, "PingWatch", Theme.Num(13f), Theme.Text, name, Theme.L);
                Theme.Draw(g, "핑 튐 감시기", Theme.Ui(8.5f), Theme.Sub, tag, Theme.L);
            }

            for (int i = 0; i < Titles.Length; i++)
            {
                Rectangle r = Item(i);
                if (!Touches(r)) continue;
                bool sel = i == selected;
                if (sel || i == hover) Theme.Box(g, r, sel ? Theme.CardHi : Theme.Card, Color.Transparent, S(10));
                if (sel) Theme.Box(g, new Rectangle(r.X, r.Y + S(10), S(3), r.Height - S(20)), Theme.Accent, Color.Transparent, S(2));
                if (sel && ShowRing) Theme.Box(g, r, Color.Transparent, Theme.Accent, S(10));
                Theme.Draw(g, Glyphs[i], Theme.Glyph(11f), sel ? Theme.Accent : Theme.Sub, new Rectangle(r.X + S(12), r.Y, S(24), r.Height), Theme.C);
                Theme.Draw(g, Titles[i], sel ? Theme.Bold(10f) : Theme.Ui(10f), sel ? Theme.Text : Theme.Sub,
                    new Rectangle(r.X + S(46), r.Y, r.Width - S(46), r.Height), Theme.L);
                if (Badges[i] > 0)
                {
                    string t = Badges[i] > 99 ? "99+" : Badges[i].ToString();
                    Font f = Theme.Bold(8f);
                    int w = Math.Max(S(22), Theme.Measure(t, f).Width + S(12));
                    var br = new Rectangle(r.Right - w - S(10), r.Y + (r.Height - S(20)) / 2, w, S(20));
                    Theme.Box(g, br, Theme.Fade(BadgeColors[i], 48), Color.Transparent, S(10));
                    Theme.Draw(g, t, f, BadgeColors[i], br, Theme.C);
                }
            }

            Rectangle sr = StatusRect();
            if (!Touches(sr)) return;
            Theme.Box(g, sr, Theme.Card, Theme.Border, S(12));
            Theme.Dot(g, sr.X + S(20), sr.Y + S(24), S(18), Theme.Fade(StatusColor, 60));
            Theme.Dot(g, sr.X + S(20), sr.Y + S(24), S(9), StatusColor);
            Theme.Draw(g, StatusTitle, Theme.Bold(9.5f), Theme.Text, new Rectangle(sr.X + S(38), sr.Y + S(12), sr.Width - S(46), S(24)), Theme.L);
            Theme.Draw(g, StatusSub, Theme.Ui(8.5f), Theme.Sub, new Rectangle(sr.X + S(16), sr.Y + S(42), sr.Width - S(28), S(20)), Theme.L);
            Theme.Draw(g, Footer, Theme.Ui(8f), Theme.Muted, new Rectangle(sr.X + S(16), sr.Y + S(64), sr.Width - S(28), S(20)), Theme.L);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            if (h != hover)
            {
                hover = h;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1)
            {
                hover = -1;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = HitTest(e.Location);
            if (e.Button != MouseButtons.Left || h < 0) return;
            SelectedIndex = h;
            if (PageSelected != null) PageSelected(h);
        }
    }

    sealed class VerdictCard : Canvas
    {
        public string Glyph = "\uE895";
        public string Title = "";
        public string Detail = "";
        public string Stat = "";
        public string StatSub = "";
        public Color Tone = Theme.Accent;

        protected override void Render(Graphics g)
        {
            Rectangle r = ClientRectangle;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            int d = S(48);
            int cx = S(22) + d / 2, cy = r.Height / 2;
            Theme.Dot(g, cx, cy, d, Theme.Fade(Tone, 46));
            Theme.Draw(g, Glyph, Theme.Glyph(15f), Tone, new Rectangle(cx - d / 2, cy - d / 2, d, d), Theme.C);

            int x = S(22) + d + S(18);
            int rightW = S(170);
            int textW = r.Width - x - rightW - S(24);
            Theme.Draw(g, Title, Theme.Bold(13f), Theme.Text, new Rectangle(x, S(16), textW, S(28)), Theme.L);
            Theme.Draw(g, Detail, Theme.Ui(9.5f), Theme.Sub, new Rectangle(x, S(48), textW, r.Height - S(56)), Theme.Fold);

            var rr = new Rectangle(r.Width - rightW - S(22), S(16), rightW, S(34));
            Theme.Draw(g, Stat, Theme.Num(18f), Theme.Text, rr, Theme.R);
            Theme.Draw(g, StatSub, Theme.Ui(8.5f), Theme.Sub, new Rectangle(rr.X, rr.Bottom + S(2), rightW, S(20)), Theme.R);
        }
    }

    sealed class TileData
    {
        public string Label = "", Address = "", Value = "", Unit = "", Side = "", Sub = "", Badge = "";
        public Color Dot = Theme.Accent;
        public Color ValueColor = Theme.Text;
        public bool Alert;
    }

    // 구간별 현재 핑 카드 한 줄.
    sealed class TileRow : Canvas
    {
        public TileData[] Tiles = new TileData[0];
        public string Empty = "경로를 확인하는 중이에요";

        protected override void Render(Graphics g)
        {
            if (Tiles.Length == 0)
            {
                Theme.Box(g, ClientRectangle, Theme.Card, Theme.Border, S(16));
                Theme.Draw(g, Empty, Theme.Ui(9.5f), Theme.Muted, ClientRectangle, Theme.C);
                return;
            }
            int gap = S(12), n = Tiles.Length;
            int w = (Width - gap * (n - 1)) / n;
            for (int i = 0; i < n; i++)
            {
                TileData t = Tiles[i];
                int x = i * (w + gap);
                var r = new Rectangle(x, 0, i == n - 1 ? Width - x : w, Height);
                Theme.Box(g, r, Theme.Card, t.Alert ? Theme.Fade(Theme.Bad, 190) : Theme.Border, S(16));
                Theme.Dot(g, r.X + S(22), r.Y + S(24), S(8), t.Dot);
                int badgeW = 0;
                if (t.Badge.Length > 0)
                {
                    Font bf = Theme.Bold(8f);
                    badgeW = Theme.Measure(t.Badge, bf).Width + S(16);
                    Theme.Chip(g, t.Badge, bf, Theme.Bad, Theme.Fade(Theme.Bad, 44), r.Right - badgeW - S(14), r.Y + S(13), S(22));
                }
                Theme.Draw(g, t.Label, Theme.Bold(9.5f), Theme.Text, new Rectangle(r.X + S(34), r.Y + S(13), r.Width - S(52) - badgeW, S(22)), Theme.L);
                Theme.Draw(g, t.Address, Theme.Ui(8f), Theme.Muted, new Rectangle(r.X + S(34), r.Y + S(34), r.Width - S(48), S(18)), Theme.L);

                Font vf = Theme.Num(21f);
                Size vs = Theme.Measure(t.Value, vf);
                int vy = r.Y + S(54);
                Theme.Draw(g, t.Value, vf, t.ValueColor, new Rectangle(r.X + S(18), vy, vs.Width + S(2), S(38)), Theme.L);
                if (t.Unit.Length > 0)
                    Theme.Draw(g, t.Unit, Theme.Ui(9f), Theme.Sub, new Rectangle(r.X + S(22) + vs.Width, vy + S(8), S(40), S(30)), Theme.L);
                int sx = r.X + S(48) + vs.Width;
                Theme.Draw(g, t.Side, Theme.Ui(8.5f), Theme.Muted, new Rectangle(sx, vy + S(9), Math.Max(0, r.Right - S(16) - sx), S(30)), Theme.R);
                Theme.Draw(g, t.Sub, Theme.Ui(8.5f), Theme.Sub, new Rectangle(r.X + S(18), r.Bottom - S(32), r.Width - S(24), S(20)), Theme.L);
            }
        }
    }

    // 최근 지연 그래프. 빨간 띠 = 튄 구간. 마우스를 올리면 그 순간의 값을 보여 준다.
    sealed class LatencyChart : Canvas
    {
        static readonly int[] Ranges = { 600, 3600 };
        static readonly string[] RangeNames = { "10분", "1시간" };

        public HistoryPoint[] Points = new HistoryPoint[0];
        public string[] Labels = new string[0];
        public Color[] Colors = new Color[0];
        public double WindowSeconds = 600;
        public double IntervalSeconds = 1;
        public event Action RangeChanged;
        // 선분 좌표 버퍼. 매 그리기마다 새 리스트를 키우지 않으려고 재사용한다(UI 스레드 전용).
        readonly List<PointF> seg = new List<PointF>();
        int mouseX = -1;   // 그래프 위의 마우스 위치. 밖이면 -1

        public LatencyChart()
        {
            AllowFocus();
            AccessibleName = "지연 그래프";
        }

        void SetRange(int seconds)
        {
            if (WindowSeconds == seconds) return;
            WindowSeconds = seconds;
            if (RangeChanged != null) RangeChanged();
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Left && e.KeyCode != Keys.Right) return;
            e.Handled = true;
            SetRange(Ranges[e.KeyCode == Keys.Left ? 0 : Ranges.Length - 1]);
        }

        Rectangle Plot { get { return new Rectangle(S(56), S(64), Width - S(56) - S(22), Height - S(64) - S(36)); } }

        Rectangle RangeChip(int i)
        {
            return new Rectangle(S(66) + i * S(56), S(15), S(52), S(22));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool chip = false;
            for (int i = 0; i < Ranges.Length; i++) chip |= RangeChip(i).Contains(e.Location);
            Cursor = chip ? Cursors.Hand : Cursors.Default;
            int x = Plot.Contains(e.Location) ? e.X : -1;
            if (x == mouseX) return;
            mouseX = x;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (mouseX < 0) return;
            mouseX = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            for (int i = 0; i < Ranges.Length; i++)
            {
                if (e.Button == MouseButtons.Left && RangeChip(i).Contains(e.Location)) SetRange(Ranges[i]);
            }
        }

        protected override void Render(Graphics g)
        {
            Rectangle card = ClientRectangle;
            Theme.Box(g, card, Theme.Card, Theme.Border, S(16));
            Theme.Draw(g, "지연", Theme.Bold(10f), Theme.Text, new Rectangle(S(20), S(14), S(44), S(24)), Theme.L);
            for (int i = 0; i < Ranges.Length; i++)
            {
                bool on = WindowSeconds == Ranges[i];
                Theme.Box(g, RangeChip(i), on ? Theme.Fade(Theme.Accent, 60) : Theme.CardHi, on && ShowRing ? Theme.Accent : Color.Transparent, S(11));
                Theme.Draw(g, RangeNames[i], on ? Theme.Bold(8.5f) : Theme.Ui(8.5f), on ? Theme.Text : Theme.Sub, RangeChip(i), Theme.C);
            }
            Theme.Draw(g, "ms · 빨간 띠는 튄 구간", Theme.Ui(8.5f), Theme.Muted, new Rectangle(S(20), S(40), S(260), S(18)), Theme.L);

            int lx = Width - S(20);
            Font lf = Theme.Ui(8.5f);
            for (int i = Labels.Length - 1; i >= 0; i--)
            {
                int w = Theme.Measure(Labels[i], lf).Width;
                lx -= w;
                Theme.Draw(g, Labels[i], lf, Theme.Sub, new Rectangle(lx, S(16), w + S(2), S(20)), Theme.L);
                lx -= S(14);
                Theme.Dot(g, lx + S(5), S(26), S(8), Colors[i]);
                lx -= S(12);
            }

            Rectangle plot = Plot;
            if (plot.Width < 40 || plot.Height < 40) return;
            if (Points.Length < 2)
            {
                Theme.Draw(g, "데이터를 모으는 중이에요", Theme.Ui(9.5f), Theme.Muted, plot, Theme.C);
                return;
            }

            DateTime end = Points[Points.Length - 1].Time;
            double maxV = 0;
            // 창 안에 드는 첫 점. 그 앞은 아래 반복들이 아예 건너뛴다.
            int first = -1;
            for (int i = 0; i < Points.Length; i++)
            {
                HistoryPoint p = Points[i];
                // 마지막 점보다 새로운 점(시계가 뒤로 조정됨)은 그리지 않으므로 세로축에도 넣지 않는다.
                double age = (end - p.Time).TotalSeconds;
                if (age < 0 || age > WindowSeconds) continue;
                if (first < 0) first = i;
                foreach (float v in p.Rtt) if (!float.IsNaN(v) && v > maxV) maxV = v;
            }
            if (first < 0) first = Points.Length;
            double step = Nice(Math.Max(maxV, 40) / 4.0);
            double yMax = step * 4;

            using (var grid = new Pen(Theme.Fade(Theme.Border, 200)))
            {
                for (int k = 0; k <= 4; k++)
                {
                    float y = plot.Bottom - (float)(Math.Min(step * k, yMax) / yMax * plot.Height);
                    g.DrawLine(grid, plot.Left, y, plot.Right, y);
                    Theme.Draw(g, (step * k).ToString("0"), Theme.Ui(8f), Theme.Muted, new Rectangle(0, (int)y - S(9), plot.Left - S(10), S(18)), Theme.R);
                }
            }

            // 1초짜리 튐은 10분 폭에서 1px도 안 돼서 최소 폭을 둔다.
            float half = Math.Max(S(2.5f), (float)(IntervalSeconds / WindowSeconds * plot.Width / 2));
            using (var band = new SolidBrush(Theme.Fade(Theme.Bad, 60)))
            {
                // 이어진 띠는 하나로 합쳐 그린다. 겹쳐 칠하면 색이 진해져서 선이 안 보인다.
                float from = 0, to = 0;
                for (int i = first; i < Points.Length; i++)
                {
                    HistoryPoint p = Points[i];
                    if (!p.Spike) continue;
                    double age = (end - p.Time).TotalSeconds;
                    // 마지막 점보다 새로운 점(시계가 뒤로 조정됨)은 그림 오른쪽 밖이라 뺀다.
                    if (age < 0 || age > WindowSeconds) continue;
                    float x = plot.Right - (float)(age / WindowSeconds * plot.Width);
                    float x0 = Math.Max(plot.Left, x - half), x1 = Math.Min(plot.Right, x + half);
                    if (x0 > to || x0 < from)
                    {
                        g.FillRectangle(band, from, plot.Top, to - from, plot.Height);
                        from = x0;
                    }
                    to = x1;
                }
                g.FillRectangle(band, from, plot.Top, to - from, plot.Height);
            }

            // 일시정지 등으로 시간이 비면 선을 끊는다.
            double gapSec = Math.Max(3, IntervalSeconds * 3);
            for (int s = 0; s < Labels.Length; s++)
            {
                using (var pen = new Pen(Colors[s], Math.Max(1.2f, Theme.Scale * 1.6f)))
                {
                    pen.LineJoin = LineJoin.Round;
                    seg.Clear();
                    DateTime prev = DateTime.MinValue;
                    for (int i = first; i < Points.Length; i++)
                    {
                        HistoryPoint p = Points[i];
                        // 시계가 뒤로 조정되면 중간에도 창 밖 점이 있을 수 있어 점마다 확인은 남긴다.
                        double age = (end - p.Time).TotalSeconds;
                        if (age < 0 || age > WindowSeconds) continue;
                        float v = s < p.Rtt.Length ? p.Rtt[s] : float.NaN;
                        bool gap = prev != DateTime.MinValue && (p.Time - prev).TotalSeconds > gapSec;
                        prev = p.Time;
                        if (float.IsNaN(v) || gap)
                        {
                            Flush(g, pen, seg);
                            if (float.IsNaN(v)) continue;
                        }
                        var at = new PointF(plot.Right - (float)(age / WindowSeconds * plot.Width),
                            plot.Bottom - (float)(Math.Min((double)v, yMax) / yMax * plot.Height));
                        // 1시간을 그리면 1픽셀에 점이 여러 개다. 느린 쪽만 남겨 튐이 묻히지 않게 하고 그릴 선도 줄인다.
                        if (seg.Count > 0 && at.X - seg[seg.Count - 1].X < 1)
                        {
                            if (at.Y < seg[seg.Count - 1].Y) seg[seg.Count - 1] = new PointF(seg[seg.Count - 1].X, at.Y);
                        }
                        else seg.Add(at);
                    }
                    Flush(g, pen, seg);
                }
            }

            Font xf = Theme.Ui(8f);
            int ly = plot.Bottom + S(8);
            Theme.Draw(g, Fmt.Span(WindowSeconds) + " 전", xf, Theme.Muted, new Rectangle(plot.Left, ly, S(80), S(18)), Theme.L);
            Theme.Draw(g, Fmt.Span(WindowSeconds / 2) + " 전", xf, Theme.Muted, new Rectangle(plot.Left + plot.Width / 2 - S(40), ly, S(80), S(18)), Theme.C);
            Theme.Draw(g, "지금", xf, Theme.Muted, new Rectangle(plot.Right - S(80), ly, S(80), S(18)), Theme.R);
            if (mouseX >= 0) RenderHover(g, plot, end, first);
        }

        // 마우스가 가리키는 순간의 값.
        void RenderHover(Graphics g, Rectangle plot, DateTime end, int first)
        {
            double want = (double)(plot.Right - mouseX) / plot.Width * WindowSeconds;
            int best = -1;
            double off = double.PositiveInfinity;
            for (int i = first; i < Points.Length; i++)
            {
                double d = Math.Abs((end - Points[i].Time).TotalSeconds - want);
                if (d >= off) continue;
                off = d;
                best = i;
            }
            // 기록이 없는 곳(일시정지 등)에서는 아무 값도 보이지 않는다.
            if (best < 0 || off > Math.Max(IntervalSeconds * 1.5, WindowSeconds / plot.Width * 3)) return;
            HistoryPoint p = Points[best];
            float x = plot.Right - (float)((end - p.Time).TotalSeconds / WindowSeconds * plot.Width);
            using (var pen = new Pen(Theme.Fade(Theme.Sub, 120))) g.DrawLine(pen, x, plot.Top, x, plot.Bottom);

            Font f = Theme.Ui(8.5f);
            string head = p.Time.ToString("HH:mm:ss", Fmt.Inv) + (p.Spike ? " · 튐" : "");
            int w = Theme.Measure(head, Theme.Bold(8.5f)).Width;
            for (int s = 0; s < Labels.Length; s++) w = Math.Max(w, S(14) + Theme.Measure(Labels[s], f).Width + S(64));
            var box = new Rectangle((int)x + S(12), plot.Top + S(4), w + S(24), S(30) + Labels.Length * S(18));
            if (box.Right > plot.Right) box.X = (int)x - S(12) - box.Width;
            Theme.Box(g, box, Theme.CardHi, Theme.Border, S(8));
            Theme.Draw(g, head, Theme.Bold(8.5f), p.Spike ? Theme.Bad : Theme.Text, new Rectangle(box.X + S(12), box.Y + S(6), w, S(18)), Theme.L);
            for (int s = 0; s < Labels.Length; s++)
            {
                int y = box.Y + S(26) + s * S(18);
                float v = s < p.Rtt.Length ? p.Rtt[s] : float.NaN;
                Theme.Dot(g, box.X + S(16), y + S(9), S(7), Colors[s]);
                Theme.Draw(g, Labels[s], f, Theme.Sub, new Rectangle(box.X + S(26), y, w, S(18)), Theme.L);
                Theme.Draw(g, float.IsNaN(v) ? "손실" : Fmt.Ms(v), Theme.Num(9f), float.IsNaN(v) ? Theme.Bad : Theme.Text, new Rectangle(box.X + S(12), y, w, S(18)), Theme.R);
            }
        }

        static void Flush(Graphics g, Pen pen, List<PointF> seg)
        {
            if (seg.Count >= 2) g.DrawLines(pen, seg.ToArray());
            else if (seg.Count == 1)
            {
                using (var b = new SolidBrush(pen.Color)) g.FillEllipse(b, seg[0].X - pen.Width, seg[0].Y - pen.Width, pen.Width * 2, pen.Width * 2);
            }
            seg.Clear();
        }

        static double Nice(double raw)
        {
            double[] steps = { 10, 20, 25, 50, 100, 200, 250, 500, 1000 };
            foreach (double s in steps) if (s >= raw) return s;
            return Math.Ceiling(raw / 1000) * 1000;
        }
    }

    // 아이콘 + 라벨 + 값 카드 한 줄 (업로드, 다운로드, CPU, 감시 시간).
    sealed class StatStrip : Canvas
    {
        public string[][] Items = new string[0][];

        protected override void Render(Graphics g)
        {
            int n = Items.Length;
            if (n == 0) return;
            int gap = S(12);
            int w = (Width - gap * (n - 1)) / n;
            for (int i = 0; i < n; i++)
            {
                int x = i * (w + gap);
                var r = new Rectangle(x, 0, i == n - 1 ? Width - x : w, Height);
                Theme.Box(g, r, Theme.Card, Theme.Border, S(14));
                int d = S(34);
                Theme.Dot(g, r.X + S(16) + d / 2, r.Y + r.Height / 2, d, Theme.Fade(Theme.Accent, 36));
                Theme.Draw(g, Items[i][0], Theme.Glyph(11f), Theme.Accent, new Rectangle(r.X + S(16), r.Y + (r.Height - d) / 2, d, d), Theme.C);
                Theme.Draw(g, Items[i][1], Theme.Ui(8.5f), Theme.Sub, new Rectangle(r.X + S(62), r.Y + S(14), r.Width - S(70), S(18)), Theme.L);
                Theme.Draw(g, Items[i][2], Theme.Num(12.5f), Theme.Text, new Rectangle(r.X + S(62), r.Y + S(32), r.Width - S(70), S(26)), Theme.L);
            }
        }
    }

    // 튐 기록 화면 위쪽 요약: 유력 원인 구간, 자주 나온 이유와 의심 프로그램, 구간별 통계.
    sealed class SummaryCard : Canvas
    {
        public Summary Data;
        public string NetNote;   // 프로그램별 인터넷 사용량을 못 잴 때 이유

        protected override void Render(Graphics g)
        {
            Rectangle r = ClientRectangle;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            if (Data == null) return;
            int pad = S(22);
            int w1 = (int)(r.Width * 0.36), w2 = (int)(r.Width * 0.30);

            // 1열: 유력 원인 구간과 조치
            var c1 = new Rectangle(pad, pad, w1 - pad - S(10), r.Height - pad * 2);
            Theme.Draw(g, Data.Own != null ? "유력 원인" : "유력 원인 구간", Theme.Ui(8.5f), Theme.Sub, new Rectangle(c1.X, c1.Y, c1.Width, S(18)), Theme.L);
            int y = c1.Y + S(22);
            if (Data.EventCount == 0)
            {
                Theme.Draw(g, "아직 튐이 없어요", Theme.Bold(13f), Theme.Text, new Rectangle(c1.X, y, c1.Width, S(28)), Theme.L);
                y += S(34);
                string tip = "게임하는 동안 켜두면, 튈 때마다 어디서 왜 늦어졌는지 아래에 한 줄씩 기록해요.";
                Theme.Draw(g, tip, Theme.Ui(9f), Theme.Sub, new Rectangle(c1.X, y, c1.Width, c1.Bottom - y), Theme.Wrap);
            }
            else
            {
                string title = Data.Own != null ? SpikeKinds.Show(Data.Own.Kind) : string.Join(" / ", Data.Tops.Select(c => Categories.Short(c)));
                // 횟수가 같은 구간이 여럿이면 이름이 길어진다.
                Font tf = Theme.Bold(13f);
                if (Theme.Measure(title, tf).Width > c1.Width) tf = Theme.Bold(10.5f);
                Theme.Draw(g, title, tf, Theme.For(Data.Tops[0]), new Rectangle(c1.X, y, c1.Width, S(28)), Theme.L);
                y += S(30);
                int topN = Data.Own != null ? Data.Own.Count : Data.ByCat[0].Value;
                string share = "튐 " + Data.EventCount + "회 중 " + (Data.Own == null && Data.Tops.Count > 1 ? "각 " : "") + topN + "회 · 총 " + Data.EventSeconds + "초";
                Theme.Draw(g, share, Theme.Ui(8.5f), Theme.Muted, new Rectangle(c1.X, y, c1.Width, S(18)), Theme.L);
                y += S(24);
                string adv = Data.Own != null ? Data.Own.Advice : Categories.Advice(Data.Tops[0], Data.Wireless);
                Theme.Draw(g, adv, Theme.Ui(9f), Theme.Sub, new Rectangle(c1.X, y, c1.Width, Math.Max(0, c1.Bottom - y)), Theme.Fold);
            }

            // 2열: 자주 나온 이유와 의심 프로그램
            var c2 = new Rectangle(w1 + S(10), pad, w2 - S(20), r.Height - pad * 2);
            Theme.Draw(g, "자주 나온 이유", Theme.Ui(8.5f), Theme.Sub, new Rectangle(c2.X, c2.Y, c2.Width, S(18)), Theme.L);
            y = c2.Y + S(26);
            if (Data.Kinds.Count == 0)
            {
                Theme.Draw(g, "튐이 생기면 여기에 모여요", Theme.Ui(9f), Theme.Muted, new Rectangle(c2.X, y, c2.Width, S(20)), Theme.L);
                y += S(24);
            }
            foreach (var kv in Data.Kinds.Take(3))
            {
                Theme.Draw(g, SpikeKinds.Show(kv.Key), Theme.Ui(9f), Theme.Text, new Rectangle(c2.X, y, c2.Width - S(44), S(20)), Theme.L);
                Theme.Draw(g, kv.Value + "회", Theme.Num(9.5f), Theme.Text, new Rectangle(c2.Right - S(42), y, S(42), S(20)), Theme.R);
                y += S(24);
            }
            y += S(6);
            Theme.Draw(g, "의심 프로그램", Theme.Ui(8.5f), Theme.Sub, new Rectangle(c2.X, y, c2.Width, S(18)), Theme.L);
            y += S(22);
            bool any = Data.Suspects.Count > 0;
            string sus = NetNote != null ? "알 수 없어요 · " + NetNote : "아직 없어요";
            for (int n = Math.Min(3, Data.Suspects.Count); n > 0; n--)
            {
                sus = string.Join(" · ", Data.Suspects.Take(n).Select(kv => kv.Key + " " + kv.Value + "회"));
                if (Theme.WrapHeight(sus, Theme.Ui(9f), c2.Width) <= c2.Bottom - y) break;   // 이름이 길면 많이 나온 것만
            }
            Theme.Draw(g, sus, Theme.Ui(9f), any ? Theme.Text : NetNote != null ? Theme.Warn : Theme.Muted,
                new Rectangle(c2.X, y, c2.Width, Math.Max(0, c2.Bottom - y)), Theme.Fold);

            // 3열: 구간별 통계
            var c3 = new Rectangle(w1 + w2 + S(10), pad, r.Width - w1 - w2 - S(10) - pad, r.Height - pad * 2);
            Theme.Draw(g, "구간별 통계(ms) · 감시 " + Fmt.Duration(Data.Elapsed), Theme.Ui(8.5f), Theme.Sub, new Rectangle(c3.X, c3.Y, c3.Width, S(18)), Theme.L);
            string[] head = { "구간", "중앙값", "95%", "최대", "손실" };
            float[] cols = { 0f, 0.28f, 0.47f, 0.63f, 0.80f };
            y = c3.Y + S(30);
            for (int i = 0; i < head.Length; i++)
                Theme.Draw(g, head[i], Theme.Ui(8f), Theme.Muted, ColRect(c3, cols, i, y), i == 0 ? Theme.L : Theme.R);
            y += S(22);
            foreach (SegmentStat s in Data.Segments)
            {
                if (y > c3.Bottom - S(18)) break;
                string[] v = { s.Label, Bare(s.Median), Bare(s.P95), Bare(s.Max), s.LossPct.ToString("0.0", Fmt.Inv) + "%" };
                for (int i = 0; i < v.Length; i++)
                {
                    Color fg = i == 4 && s.LossPct >= 1 ? Theme.Bad : Theme.Text;
                    Theme.Draw(g, v[i], i == 0 ? Theme.Ui(9f) : Theme.Num(9f), fg, ColRect(c3, cols, i, y), i == 0 ? Theme.L : Theme.R);
                }
                y += S(24);
            }
        }

        static string Bare(double ms)
        {
            return double.IsNaN(ms) ? "-" : Math.Round(ms).ToString("0", Fmt.Inv);
        }

        static Rectangle ColRect(Rectangle area, float[] cols, int i, int y)
        {
            int x0 = area.X + (int)(area.Width * cols[i]);
            int x1 = i + 1 < cols.Length ? area.X + (int)(area.Width * cols[i + 1]) : area.Right;
            return new Rectangle(x0, y, x1 - x0, S(20));
        }
    }

    sealed class PathCard : Canvas
    {
        public List<string[]> Nodes = new List<string[]>();
        public string Note = "";

        protected override void Render(Graphics g)
        {
            Rectangle r = ClientRectangle;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            Theme.Draw(g, "측정 경로", Theme.Ui(8.5f), Theme.Sub, new Rectangle(S(20), S(12), r.Width - S(40), S(18)), Theme.L);
            if (Nodes.Count == 0)
            {
                Theme.Draw(g, "경로를 확인하는 중이에요", Theme.Ui(9.5f), Theme.Muted, new Rectangle(S(20), S(36), r.Width - S(40), S(30)), Theme.L);
                return;
            }
            int x = S(20), y = S(36), h = S(42);
            for (int i = 0; i < Nodes.Count; i++)
            {
                string a = Nodes[i][0], b = Nodes[i][1];
                int w = Math.Max(Theme.Measure(a, Theme.Bold(9f)).Width, Theme.Measure(b, Theme.Ui(8.5f)).Width) + S(32);
                var nr = new Rectangle(x, y, w, h);
                Theme.Box(g, nr, Theme.CardHi, Theme.Border, S(10));
                Theme.Dot(g, nr.X + S(13), nr.Y + S(13), S(6), Theme.Accent);
                Theme.Draw(g, a, Theme.Bold(9f), Theme.Text, new Rectangle(nr.X + S(22), nr.Y + S(3), w - S(26), S(20)), Theme.L);
                Theme.Draw(g, b, Theme.Ui(8.5f), Theme.Sub, new Rectangle(nr.X + S(13), nr.Y + S(21), w - S(17), S(18)), Theme.L);
                x += w;
                if (i < Nodes.Count - 1)
                {
                    Theme.Draw(g, "\uE76C", Theme.Glyph(9f), Theme.Muted, new Rectangle(x, y, S(30), h), Theme.C);
                    x += S(30);
                }
            }
            if (Note.Length > 0)
                Theme.Draw(g, Note, Theme.Ui(8.5f), Theme.Warn, new Rectangle(S(20), y + h + S(8), r.Width - S(40), S(18)), Theme.L);
        }
    }

    // 직접 그리는 스크롤 목록. ListBox는 줄 높이 255px 제한과 밝은 스크롤바 때문에 쓰지 않는다.
    abstract class ScrollList<T> : Canvas
    {
        protected List<T> Items = new List<T>();
        int[] heights = new int[0];
        int contentH, scroll, dragY, dragScroll;
        bool dragging, overBar;
        int hover = -1, pressed = -1;
        int cursor = -1;   // 고른 줄. 없으면 -1
        bool byKey;        // 마지막으로 키보드로 골랐다. 마우스로 고른 줄에는 테두리를 그리지 않는다 (누른 곳은 보면 안다)
        public string EmptyText = "";

        protected ScrollList()
        {
            AllowFocus();
        }

        // 오른쪽 클릭 메뉴의 '내용 복사'로 넘길 글. null이면 메뉴를 띄우지 않는다.
        protected virtual string CopyText(T item) { return null; }

        void ShowCopyMenu(Point at)
        {
            int i = ItemAt(at);
            string text = i < 0 ? null : CopyText(Items[i]);
            if (text == null) return;
            var menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = false;
            menu.Font = Theme.Ui(9.5f);
            menu.Items.Add("내용 복사", null, delegate { Copy(text); });
            menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
            menu.Show(this, at);
        }

        static void Copy(string text)
        {
            // 다른 프로그램이 클립보드를 잡고 있을 수 있어 몇 번 다시 해 본다.
            try { Clipboard.SetDataObject(text, true, 5, 100); }
            catch { }
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        // 누를 수 있는 목록에서는 줄을 고르고 Enter나 Space로 펼친다. 보기만 하는 목록에서는 화면을 굴린다. Ctrl+C는 고른 줄을 복사한다.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.C && e.Control)
            {
                string text = cursor >= 0 ? CopyText(Items[cursor]) : null;
                if (text != null) Copy(text);
                e.Handled = true;
                return;
            }
            if (Clickable && Items.Count > 0)
            {
                e.Handled = PickByKey(e.KeyCode);
                return;
            }
            int by;
            switch (e.KeyCode)
            {
                case Keys.Up: by = -S(56); break;
                case Keys.Down: by = S(56); break;
                case Keys.PageUp: by = -Math.Max(S(56), Height - S(56)); break;
                case Keys.PageDown: by = Math.Max(S(56), Height - S(56)); break;
                case Keys.Home: by = -contentH; break;
                case Keys.End: by = contentH; break;
                default: return;
            }
            e.Handled = true;
            scroll += by;
            Clamp();
            Invalidate();
        }

        // 줄을 고르는 키면 true. 고른 줄이 화면 밖으로 밀려나 있으면 지금 보이는 첫 줄에서 이어 간다.
        bool PickByKey(Keys key)
        {
            bool seen = cursor >= 0 && TopOf(cursor) < scroll + Height && TopOf(cursor) + heights[cursor] > scroll;
            int here = seen ? cursor : RowAt(scroll);
            switch (key)
            {
                case Keys.Down: MoveCursor(seen ? here + 1 : here); return true;
                case Keys.Up: MoveCursor(seen ? here - 1 : here); return true;
                case Keys.PageDown: MoveCursor(Math.Max(here + 1, RowAt(TopOf(here) + Height))); return true;
                case Keys.PageUp: MoveCursor(Math.Min(here - 1, RowAt(TopOf(here) - Height))); return true;
                case Keys.Home: MoveCursor(0); return true;
                case Keys.End: MoveCursor(Items.Count - 1); return true;
                case Keys.Enter:
                case Keys.Space:
                    if (seen && byKey && IsClickable(Items[cursor])) OnItemClick(Items[cursor]);
                    else MoveCursor(here);   // 어느 줄이 펼쳐질지 먼저 보여 준다
                    return true;
                default: return false;
            }
        }

        int TopOf(int row)
        {
            int y = 0;
            for (int i = 0; i < row; i++) y += heights[i] + S(10);
            return y;
        }

        // 내용의 y 위치에 걸친 줄. 끝을 넘으면 마지막 줄.
        int RowAt(int y)
        {
            int i = 0;
            for (int bottom = heights[0] + S(10); bottom <= y && i < heights.Length - 1; bottom += heights[i] + S(10)) i++;
            return i;
        }

        // 고른 줄을 옮기고 그 줄이 다 보이게 굴린다.
        void MoveCursor(int to)
        {
            cursor = Math.Max(0, Math.Min(Items.Count - 1, to));
            byKey = true;
            int top = TopOf(cursor);
            if (top < scroll) scroll = top;
            else if (top + heights[cursor] > scroll + Height) scroll = Math.Min(top, top + heights[cursor] - Height);
            Clamp();
            Invalidate();
        }

        public void SetItems(IEnumerable<T> items)
        {
            // 새 튐은 맨 위에 끼어드므로, 고른 줄은 번호가 아니라 내용으로 따라간다.
            object chosen = cursor >= 0 ? (object)Items[cursor] : null;
            Items = items.ToList();
            cursor = chosen == null ? -1 : Items.FindIndex(x => ReferenceEquals(x, chosen));
            Remeasure();
            Invalidate();
        }

        protected int ItemWidth { get { return Math.Max(0, Width - S(14)); } }
        protected abstract int MeasureItem(T item, int width);
        protected abstract void DrawItem(Graphics g, T item, Rectangle r, bool hover);

        // 항목을 눌러 펼치는 목록이면 true로 바꾸고 OnItemClick을 구현한다.
        protected virtual bool Clickable { get { return false; } }
        protected virtual void OnItemClick(T item) { }
        // 항목마다 누를 수 있는지 다를 때 (누를 수 없는 항목에는 손가락 커서를 보이지 않는다)
        protected virtual bool IsClickable(T item) { return true; }

        // 항목 높이가 바뀌었을 때 (예: 펼치기/접기)
        protected void Relayout()
        {
            Remeasure();
            Invalidate();
        }

        int ItemAt(Point p)
        {
            if (p.X >= ItemWidth) return -1;
            int y = -scroll;
            for (int i = 0; i < heights.Length; i++)
            {
                if (p.Y >= y && p.Y < y + heights[i]) return i;
                y += heights[i] + S(10);
            }
            return -1;
        }

        public override void ScaleChanged()
        {
            Remeasure();
            Invalidate();
        }

        void Remeasure()
        {
            heights = new int[Items.Count];
            contentH = 0;
            for (int i = 0; i < Items.Count; i++)
            {
                heights[i] = MeasureItem(Items[i], ItemWidth);
                contentH += heights[i] + (i > 0 ? S(10) : 0);
            }
            Clamp();
        }

        void Clamp()
        {
            scroll = Math.Max(0, Math.Min(scroll, Math.Max(0, contentH - Height)));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Remeasure();
        }

        protected override void Render(Graphics g)
        {
            if (Items.Count == 0)
            {
                Theme.Draw(g, EmptyText, Theme.Ui(9.5f), Theme.Muted, new Rectangle(0, 0, Width, S(60)), Theme.C);
                return;
            }
            int y = -scroll;
            for (int i = 0; i < Items.Count; i++)
            {
                int h = heights[i];
                if (y + h > 0 && y < Height)
                {
                    var r = new Rectangle(0, y, ItemWidth, h);
                    DrawItem(g, Items[i], r, Clickable && i == hover);
                    if (i == cursor && byKey && Focused) Theme.Box(g, r, Color.Transparent, Theme.Accent, S(12));
                }
                y += h + S(10);
            }
            if (contentH > Height)
            {
                Rectangle t = Thumb();
                Theme.Box(g, t, Theme.Fade(Theme.Sub, overBar || dragging ? 160 : 80), Color.Transparent, t.Width / 2);
            }
        }

        Rectangle Thumb()
        {
            int h = Math.Max(S(36), (int)((long)Height * Height / Math.Max(1, contentH)));
            int range = Math.Max(1, contentH - Height);
            int y = (int)((long)(Height - h) * scroll / range);
            return new Rectangle(Width - S(6), y, S(5), h);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            scroll -= e.Delta * S(80) / 120;
            Clamp();
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (FindForm() == Form.ActiveForm) Focus();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button != MouseButtons.Left) return;
            pressed = Clickable ? ItemAt(e.Location) : -1;
            if (pressed >= 0 && !IsClickable(Items[pressed])) pressed = -1;
            if (contentH <= Height || e.X < Width - S(14)) return;
            Rectangle t = Thumb();
            if (e.Y < t.Top || e.Y > t.Bottom)
            {
                // 트랙을 누르면 그 위치로 바로 이동
                scroll = (int)((long)(contentH - Height) * e.Y / Math.Max(1, Height));
                Clamp();
                Invalidate();
            }
            dragging = true;
            dragY = e.Y;
            dragScroll = scroll;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool over = e.X >= Width - S(14);
            int h = Clickable && !dragging ? ItemAt(e.Location) : -1;
            if (h >= 0 && !IsClickable(Items[h])) h = -1;
            if (over != overBar || h != hover)
            {
                overBar = over;
                hover = h;
                Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            if (!dragging) return;
            int track = Math.Max(1, Height - Thumb().Height);
            scroll = dragScroll + (int)((long)(e.Y - dragY) * (contentH - Height) / track);
            Clamp();
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right && !dragging) ShowCopyMenu(e.Location);
            if (e.Button != MouseButtons.Left) return;
            bool wasDragging = dragging;
            dragging = false;
            int p = pressed;
            pressed = -1;
            if (wasDragging || p < 0 || p >= Items.Count || ItemAt(e.Location) != p) return;
            cursor = p;
            byKey = false;
            OnItemClick(Items[p]);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (overBar || hover != -1)
            {
                overBar = false;
                hover = -1;
                Invalidate();
            }
        }
    }

    // 튐 기록 한 줄: 시각 · 길이 · 구간 · 한 줄 이유 · 최대 핑. 누르면 판단 근거와 조치가 펼쳐진다.
    sealed class EventList : ScrollList<SpikeEvent>
    {
        const float RowH = 56, LabelW = 120;
        readonly HashSet<SpikeEvent> open = new HashSet<SpikeEvent>();

        public EventList()
        {
            EmptyText = "아직 기록된 튐이 없어요";
        }

        protected override bool Clickable { get { return true; } }

        // 없어진 기록(감시를 새로 시작한 경우)의 펼침 상태는 버린다.
        public void SetEvents(SpikeEvent[] events)
        {
            open.IntersectWith(events);
            SetItems(events);
        }

        protected override void OnItemClick(SpikeEvent e)
        {
            if (!open.Remove(e)) open.Add(e);
            Relayout();
        }

        protected override string CopyText(SpikeEvent e)
        {
            return SessionLog.Text(e);
        }

        int ValueWidth(int width)
        {
            return width - S(26 + LabelW + 8 + 20);
        }

        protected override int MeasureItem(SpikeEvent e, int width)
        {
            int h = S(RowH);
            if (!open.Contains(e)) return h;
            h += S(12);
            int vw = ValueWidth(width);
            foreach (string[] f in e.Facts) h += Math.Max(S(18), Theme.WrapHeight(f[1], Theme.Ui(9f), vw)) + S(8);
            return h + S(6);
        }

        protected override void DrawItem(Graphics g, SpikeEvent e, Rectangle r, bool hover)
        {
            bool isOpen = open.Contains(e);
            Color c = Theme.For(e.Cat);
            int rowH = S(RowH);
            Theme.Box(g, r, hover || isOpen ? Theme.CardHi : Theme.Card, isOpen ? Theme.Fade(c, 140) : Theme.Border, S(12));
            Theme.Box(g, new Rectangle(r.X + S(10), r.Y + S(14), S(4), rowH - S(28)), c, Color.Transparent, S(2));

            int x = r.X + S(26);
            Theme.Draw(g, Fmt.When(e.Start), Theme.Num(10.5f), Theme.Text, new Rectangle(x, r.Y, S(82), rowH), Theme.L);
            x += S(84);
            Theme.Draw(g, Fmt.Span(e.Seconds), Theme.Ui(9f), Theme.Sub, new Rectangle(x, r.Y, S(66), rowH), Theme.L);
            x += S(66);
            // 구간 칩은 폭을 고정해서 이유 글자가 줄마다 같은 위치에서 시작하게 한다.
            int chipW = S(86), chipH = S(24);
            var chip = new Rectangle(x, r.Y + (rowH - chipH) / 2, chipW, chipH);
            Theme.Box(g, chip, Theme.Fade(c, 42), Color.Transparent, chipH / 2);
            Theme.Draw(g, Categories.Short(e.Cat), Theme.Bold(8.5f), c, chip, Theme.C);
            x += chipW + S(12);

            Theme.Draw(g, isOpen ? "\uE70E" : "\uE70D", Theme.Glyph(9f), Theme.Sub, new Rectangle(r.Right - S(38), r.Y, S(24), rowH), Theme.C);
            bool bad = double.IsNaN(e.PeakExt) || e.PeakExt >= 100;
            string peak = e.IsLoss ? "손실 " + e.LossPct.ToString("0.0", Fmt.Inv) + "%"
                : double.IsNaN(e.PeakExt) ? "외부 무응답"
                : Fmt.Ms(e.PeakExt) + (double.IsNaN(e.PeakExcess) ? "" : " (+" + Math.Round(e.PeakExcess).ToString("0") + ")");
            int peakW = Theme.Measure(peak, Theme.Num(10f)).Width + S(2);   // 남는 폭은 이유가 쓴다
            Theme.Draw(g, peak, Theme.Num(10f), bad ? Theme.Bad : Theme.Text, new Rectangle(r.Right - S(44) - peakW, r.Y, peakW, rowH), Theme.R);
            Theme.DrawRow(g, e.Headline, Theme.Ui(9.5f), Theme.Text, new Rectangle(x, r.Y, Math.Max(0, r.Right - S(58) - peakW - x), rowH));
            if (!isOpen) return;

            int y = r.Y + rowH;
            using (var p = new Pen(Theme.Border)) g.DrawLine(p, r.X + S(16), y, r.Right - S(16), y);
            y += S(12);
            int lx = r.X + S(26), lw = S(LabelW), vx = lx + lw + S(8), vw = ValueWidth(r.Width);
            const TextFormatFlags label = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            foreach (string[] f in e.Facts)
            {
                int h = Math.Max(S(18), Theme.WrapHeight(f[1], Theme.Ui(9f), vw));
                bool action = f[0] == "조치";
                Theme.Draw(g, f[0], action ? Theme.Bold(9f) : Theme.Ui(9f), action ? Theme.Accent : Theme.Sub, new Rectangle(lx, y, lw, S(18)), label);
                Theme.Draw(g, f[1], Theme.Ui(9f), Theme.Text, new Rectangle(vx, y, vw, h), Theme.Wrap);
                y += h + S(8);
            }
        }
    }

    sealed class FindingList : ScrollList<Finding>
    {
        public FindingList()
        {
            EmptyText = "점검하는 중이에요";
        }

        protected override string CopyText(Finding f)
        {
            return "[" + MonitorEngine.LevelName(f.Level) + "] " + f.Text + (f.Fix.Length > 0 ? Environment.NewLine + "조치: " + f.Fix : "");
        }

        protected override int MeasureItem(Finding f, int width)
        {
            int tw = width - S(112);
            int h = S(16) + Math.Max(S(22), Theme.WrapHeight(f.Text, Theme.Ui(10f), tw));
            if (f.Fix.Length > 0) h += S(6) + Theme.WrapHeight("조치: " + f.Fix, Theme.Ui(9f), tw);
            return h + S(16);
        }

        protected override void DrawItem(Graphics g, Finding f, Rectangle r, bool hover)
        {
            Color c = Theme.For(f.Level);
            Theme.Box(g, r, Theme.Card, Theme.Border, S(14));
            var chip = new Rectangle(r.X + S(16), r.Y + S(16), S(62), S(22));
            Theme.Box(g, chip, Theme.Fade(c, 42), Color.Transparent, S(11));
            Theme.Draw(g, MonitorEngine.LevelName(f.Level), Theme.Bold(8.5f), c, chip, Theme.C);

            int x = r.X + S(96), tw = r.Width - S(112), y = r.Y + S(16);
            int th = Math.Max(S(22), Theme.WrapHeight(f.Text, Theme.Ui(10f), tw));
            Theme.Draw(g, f.Text, Theme.Ui(10f), Theme.Text, new Rectangle(x, y + S(1), tw, th), Theme.Wrap);
            y += th;
            if (f.Fix.Length > 0)
            {
                y += S(6);
                string fix = "조치: " + f.Fix;
                int fh = Theme.WrapHeight(fix, Theme.Ui(9f), tw);
                Theme.Draw(g, fix, Theme.Ui(9f), Theme.Sub, new Rectangle(x, y, tw, fh), Theme.Wrap);
            }
        }
    }

    sealed class FlatButton : Canvas
    {
        public bool Primary;
        bool hover, down;
        // 잰 폭과 그때의 배율. 글자나 배율이 바뀌면 다시 잰다.
        int prefWidth = -1;
        float prefScale;

        public FlatButton(string text, bool primary)
        {
            // Text를 읽을 때마다 창에 물어보지 않게 한다.
            SetStyle(ControlStyles.CacheText, true);
            AllowFocus();
            AccessibleRole = AccessibleRole.PushButton;
            Text = text;
            Primary = primary;
            Cursor = Cursors.Hand;
            // 클릭은 눌렀다 뗀 위치로 직접 판단한다 (기본 처리는 화면 맨 위 창인지까지 확인해서 끼어든다).
            SetStyle(ControlStyles.StandardClick, false);
        }

        public int PreferredWidth
        {
            get
            {
                if (prefWidth < 0 || prefScale != Theme.Scale)
                {
                    prefWidth = Theme.Measure(Text, Theme.Bold(9.5f)).Width + S(40);
                    prefScale = Theme.Scale;
                }
                return prefWidth;
            }
        }

        public override void ScaleChanged()
        {
            prefWidth = -1;
            base.ScaleChanged();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool click = down && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
            down = false;
            Invalidate();
            if (click && Enabled) OnClick(EventArgs.Empty);
        }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { prefWidth = -1; base.OnTextChanged(e); Invalidate(); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Space && e.KeyCode != Keys.Enter) return;
            e.Handled = true;
            OnClick(EventArgs.Empty);
        }

        protected override void Render(Graphics g)
        {
            Color fill = Primary ? Theme.Accent : Theme.CardHi;
            if (!Enabled) fill = Theme.Mix(fill, Theme.Bg, 0.55f);
            else if (down) fill = Theme.Mix(fill, Color.Black, 0.15f);
            else if (hover) fill = Theme.Mix(fill, Color.White, 0.08f);
            Theme.Box(g, ClientRectangle, fill, ShowRing ? Theme.Text : Primary ? Color.Transparent : Theme.Border, S(10));
            Color fg = !Enabled ? Theme.Muted : Primary ? Color.White : Theme.Text;
            Theme.Draw(g, Text, Theme.Bold(9.5f), fg, ClientRectangle, Theme.C);
        }
    }

    sealed class Toggle : Canvas
    {
        bool on;

        public Toggle(string text)
        {
            SetStyle(ControlStyles.CacheText, true);
            AllowFocus();
            AccessibleRole = AccessibleRole.CheckButton;
            Text = text;
            Cursor = Cursors.Hand;
        }

        public bool Checked
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                Invalidate();
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Checked = !Checked;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode != Keys.Space) return;
            e.Handled = true;
            OnClick(EventArgs.Empty);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void Render(Graphics g)
        {
            int th = S(22), tw = S(40);
            var track = new Rectangle(0, (Height - th) / 2, tw, th);
            Theme.Box(g, track, on ? Theme.Accent : Theme.Border, ShowRing ? Theme.Text : Color.Transparent, th / 2);
            int kd = S(16);
            float kx = on ? track.Right - S(3) - kd : track.X + S(3);
            Theme.Dot(g, kx + kd / 2f, track.Y + th / 2f, kd, Color.White);
            Theme.Draw(g, Text, Theme.Ui(10f), Theme.Text, new Rectangle(tw + S(12), 0, Width - tw - S(12), Height), Theme.L);
        }
    }

    sealed class InputBox : Panel
    {
        public readonly TextBox Box = new TextBox();
        bool focused;

        public InputBox()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Card;
            Box.BorderStyle = BorderStyle.None;
            Box.BackColor = Theme.Input;
            Box.ForeColor = Theme.Text;
            Box.Font = Theme.Ui(10f);
            Box.GotFocus += delegate { focused = true; Invalidate(); };
            Box.LostFocus += delegate { focused = false; Invalidate(); };
            Controls.Add(Box);
            Cursor = Cursors.IBeam;
        }

        public string Value
        {
            get { return Box.Text; }
            set { Box.Text = value; }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (Box.Font != Theme.Ui(10f)) Box.Font = Theme.Ui(10f);   // 배율이 바뀌면 글꼴도 새것으로
            int h = Box.PreferredHeight;
            Box.SetBounds(Theme.S(12), (Height - h) / 2, Math.Max(10, Width - Theme.S(24)), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.Box(e.Graphics, ClientRectangle, Theme.Input, focused ? Theme.Accent : Theme.Border, Theme.S(10));
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Box.Focus();
        }
    }

    sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColors())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var r = new Rectangle(Point.Empty, e.Item.Size);
            using (var b = new SolidBrush(e.Item.Selected && e.Item.Enabled ? Theme.CardHi : Theme.Card)) e.Graphics.FillRectangle(b, r);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(Theme.Border)) e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(Theme.Card)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var p = new Pen(Theme.Border)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }
    }

    sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Theme.Card; } }
        public override Color ImageMarginGradientBegin { get { return Theme.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Theme.Card; } }
        public override Color ImageMarginGradientEnd { get { return Theme.Card; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Theme.CardHi; } }
        public override Color MenuItemSelected { get { return Theme.CardHi; } }
    }
}
