using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PingWatch
{
    // 버벅임 기록 위쪽: 지금 CPU·메모리·디스크와 기록 상태, 지금까지 몇 번 어떤 한계였는지.
    sealed class StutterCard : Canvas
    {
        public StutterNow Now = new StutterNow();
        public string State = "";
        public Color StateColor = Theme.Muted;
        public string Tally = "";

        protected override void Render(Graphics g)
        {
            Rectangle r = ClientRectangle;
            Theme.Box(g, r, Theme.Card, Theme.Border, S(16));
            int x = r.X + S(20), w = r.Width - S(40);
            Theme.Dot(g, x + S(5), r.Y + S(29), S(10), StateColor);
            Theme.Draw(g, State, Theme.Bold(10f), Theme.Text, new Rectangle(x + S(18), r.Y + S(16), w - S(18), S(26)), Theme.L);

            int gap = S(16), cw = (w - gap * 2) / 3, y = r.Y + S(52);
            string mem = Now.MemTotal > 0 ? (Now.MemUsed / 1073741824.0).ToString("0.0") + " / " + (Now.MemTotal / 1073741824.0).ToString("0") + "GB" : "";
            Meter(g, new Rectangle(x, y, cw, S(58)), "CPU", "", Now.Cpu, StutterWatch.CpuLimit);
            Meter(g, new Rectangle(x + cw + gap, y, cw, S(58)), "메모리", mem, Now.Mem, StutterWatch.MemLimit);
            Meter(g, new Rectangle(x + (cw + gap) * 2, y, cw, S(58)), "디스크", Now.DiskName, Now.Disk, StutterWatch.DiskLimit);

            Theme.Draw(g, Tally, Theme.Ui(8.5f), Theme.Sub, new Rectangle(x, r.Bottom - S(32), w, S(20)), Theme.L);
        }

        // 이름 · 값 · 막대. 막대 위의 세로 선이 기록 기준(한계)이다.
        void Meter(Graphics g, Rectangle r, string label, string sub, double v, double limit)
        {
            bool has = !double.IsNaN(v);
            Color c = !has ? Theme.Muted : v >= limit ? Theme.Bad : v >= limit - 15 ? Theme.Warn : Theme.Ok;
            Theme.Draw(g, label, Theme.Ui(8.5f), Theme.Sub, new Rectangle(r.X, r.Y, r.Width, S(18)), Theme.L);
            Theme.Draw(g, sub, Theme.Ui(8f), Theme.Muted, new Rectangle(r.X, r.Y, r.Width, S(18)), Theme.R);
            Theme.Draw(g, has ? Math.Round(v).ToString("0") + "%" : "-", Theme.Num(15f), has ? Theme.Text : Theme.Muted,
                new Rectangle(r.X, r.Y + S(18), r.Width, S(28)), Theme.L);
            var bar = new Rectangle(r.X, r.Bottom - S(6), r.Width, S(6));
            Theme.Box(g, bar, Theme.CardHi, Color.Transparent, S(3));
            if (has && v > 0) Theme.Box(g, new Rectangle(bar.X, bar.Y, Math.Max(S(6), (int)(bar.Width * Math.Min(100, v) / 100)), bar.Height), c, Color.Transparent, S(3));
            int lx = bar.X + (int)(bar.Width * limit / 100);
            using (var p = new Pen(Theme.Sub)) g.DrawLine(p, lx, bar.Y - S(3), lx, bar.Bottom + S(2));
        }
    }

    // 버벅임 한 줄: 시각 · 길이 · 종류 · 한 줄 이유 · 게임. 누르면 그때 많이 쓴 프로그램과 조치가 펼쳐진다.
    sealed class StutterList : ScrollList<StutterEvent>
    {
        const float RowH = 56, LabelW = 90;
        readonly HashSet<StutterEvent> open = new HashSet<StutterEvent>();

        public StutterList()
        {
            EmptyText = "아직 기록된 버벅임이 없어요";
        }

        protected override bool Clickable { get { return true; } }

        public void SetEvents(StutterEvent[] events)
        {
            open.IntersectWith(events);
            SetItems(events);
        }

        protected override void OnItemClick(StutterEvent e)
        {
            if (!open.Remove(e)) open.Add(e);
            Relayout();
        }

        protected override string CopyText(StutterEvent e)
        {
            return StutterWatch.Text(e);
        }

        public static Color ColorOf(string kind)
        {
            return kind == "메모리" ? Theme.Bad : kind == "CPU" ? Theme.Warn : Theme.Info;
        }

        int ValueWidth(int width)
        {
            return width - S(26 + LabelW + 8 + 20);
        }

        protected override int MeasureItem(StutterEvent e, int width)
        {
            int h = S(RowH);
            if (!open.Contains(e)) return h;
            h += S(12);
            int vw = ValueWidth(width);
            foreach (string[] f in e.Facts) h += Math.Max(S(18), Theme.WrapHeight(f[1], Theme.Ui(9f), vw)) + S(8);
            return h + S(6);
        }

        protected override void DrawItem(Graphics g, StutterEvent e, Rectangle r, bool hover)
        {
            bool isOpen = open.Contains(e);
            Color c = ColorOf(e.Kind);
            int rowH = S(RowH);
            Theme.Box(g, r, hover || isOpen ? Theme.CardHi : Theme.Card, isOpen ? Theme.Fade(c, 140) : Theme.Border, S(12));
            Theme.Box(g, new Rectangle(r.X + S(10), r.Y + S(14), S(4), rowH - S(28)), c, Color.Transparent, S(2));

            int x = r.X + S(26);
            Theme.Draw(g, Fmt.When(e.Start), Theme.Num(10.5f), Theme.Text, new Rectangle(x, r.Y, S(82), rowH), Theme.L);
            x += S(84);
            Theme.Draw(g, Fmt.Span(e.Seconds), Theme.Ui(9f), Theme.Sub, new Rectangle(x, r.Y, S(70), rowH), Theme.L);
            x += S(70);
            int chipW = S(70), chipH = S(24);
            var chip = new Rectangle(x, r.Y + (rowH - chipH) / 2, chipW, chipH);
            Theme.Box(g, chip, Theme.Fade(c, 42), Color.Transparent, chipH / 2);
            Theme.Draw(g, e.Kind, Theme.Bold(8.5f), c, chip, Theme.C);
            x += chipW + S(14);

            Theme.Draw(g, isOpen ? "\uE70E" : "\uE70D", Theme.Glyph(9f), Theme.Sub, new Rectangle(r.Right - S(38), r.Y, S(24), rowH), Theme.C);
            string game = e.Game != null ? GameScan.Title(e.Game) : "게임 모드";
            int gameW = Math.Min(S(150), Theme.Measure(game, Theme.Ui(8.5f)).Width + S(2));   // 남는 폭은 이유가 쓴다
            Theme.Draw(g, game, Theme.Ui(8.5f), Theme.Sub, new Rectangle(r.Right - S(44) - gameW, r.Y, gameW, rowH), Theme.R);
            Theme.DrawRow(g, e.Headline, Theme.Ui(9.5f), Theme.Text, new Rectangle(x, r.Y, Math.Max(0, r.Right - S(58) - gameW - x), rowH));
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

    sealed class StutterPage : Page
    {
        readonly TrayApp app;
        readonly StutterCard card = new StutterCard();
        readonly StutterList list = new StutterList();
        int shownAdded = -1;

        public StutterPage(TrayApp app)
        {
            this.app = app;
            Title = "버벅임 기록";
            Controls.Add(card);
            Controls.Add(list);
        }

        protected override void LayoutBody(Rectangle b)
        {
            int h = S(150);
            card.SetBounds(b.X, b.Y, b.Width, h);
            list.SetBounds(b.X, b.Y + h + S(14), b.Width, Math.Max(S(80), b.Height - h - S(14)));
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            StutterWatch sw = app.Stutter;
            int added = sw.Added;
            SetSubtitle(sw.Count == 0
                ? "게임 중 CPU·메모리·디스크가 한계에 닿은 순간을 기록해요 · 로그 " + app.Engine.LogDir
                : "버벅임 " + sw.Count + "회 · 줄을 누르면 그때 많이 쓴 프로그램과 조치가 펼쳐져요 · 로그 " + app.Engine.LogDir);

            StutterNow n = sw.Now;
            card.Now = n;
            if (n.Recording)
            {
                card.StateColor = Theme.Ok;
                bool modeOnly = n.Game == "수동";
                string game = modeOnly ? "게임 모드를 켠 동안" : GameScan.Title(n.Game);
                card.State = "기록 중 · " + game + (!modeOnly && app.Game.Manual ? " (게임 모드 켜 둠)" : "");
            }
            else if (app.Cfg.Games.Length == 0)
            {
                card.StateColor = Theme.Warn;
                card.State = "등록한 게임이 없어요 · 최적화 화면에서 게임을 넣거나 게임 모드를 켜면 기록해요";
            }
            else
            {
                card.StateColor = Theme.Accent;
                card.State = "대기 중 · 등록한 게임이나 게임 모드가 켜지면 기록해요";
            }

            if (force || added != shownAdded)
            {
                StutterEvent[] evs = sw.CopyEvents();
                Array.Reverse(evs);
                list.SetEvents(evs);
                shownAdded = added;
                card.Tally = BuildTally(evs);
            }
            card.Invalidate();
        }

        // "메모리 3회 · CPU 1회 · 자주 나온 프로그램: chrome 3회"
        static string BuildTally(StutterEvent[] evs)
        {
            if (evs.Length == 0) return "기준: CPU " + StutterWatch.CpuLimit + "% · 메모리 " + StutterWatch.MemLimit + "%(디스크에서 다시 읽을 때) · 디스크 " +
                                        StutterWatch.DiskLimit + "% 이상이 2초 넘게 이어지면 기록해요";
            var parts = evs.GroupBy(e => e.Kind).OrderByDescending(gr => gr.Count()).Select(gr => gr.Key + " " + gr.Count() + "회").ToList();
            var sus = evs.Where(e => e.Suspect.Length > 0).GroupBy(e => e.Suspect, StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(gr => gr.Count()).Take(3).Select(gr => gr.Key + " " + gr.Count() + "회").ToList();
            return string.Join(" · ", parts) + (sus.Count > 0 ? " · 자주 나온 프로그램: " + string.Join(", ", sus) : "");
        }
    }
}
