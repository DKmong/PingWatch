using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace PingWatch
{
    // 한 시간(또는 여러 날의 같은 시간)의 합계.
    sealed class HeatCell
    {
        public double Seconds, SpikeSec;
        public int Spikes, Sent, Lost;
        double pingSum, pingSec, p95Sum;

        public void Add(HistorySlot s)
        {
            Seconds += s.Seconds;
            SpikeSec += s.SpikeSec;
            Spikes += s.Spikes;
            Sent += s.Sent;
            Lost += s.Lost;
            if (double.IsNaN(s.Ping)) return;
            pingSum += s.Ping * s.Seconds;
            p95Sum += s.P95 * s.Seconds;
            pingSec += s.Seconds;
        }

        public void Merge(HeatCell c)
        {
            Seconds += c.Seconds;
            SpikeSec += c.SpikeSec;
            Spikes += c.Spikes;
            Sent += c.Sent;
            Lost += c.Lost;
            pingSum += c.pingSum;
            p95Sum += c.p95Sum;
            pingSec += c.pingSec;
        }

        public double Ping { get { return pingSec > 0 ? pingSum / pingSec : double.NaN; } }
        public double P95 { get { return pingSec > 0 ? p95Sum / pingSec : double.NaN; } }
        public double LossPct { get { return Sent > 0 ? 100.0 * Lost / Sent : 0; } }

        // 0 = 안 튐, 1~4 = 감시한 시간 가운데 튀고 있던 비율이 클수록 크다. -1 = 감시하지 않음
        public int Severity
        {
            get
            {
                if (Seconds < 30) return -1;
                if (SpikeSec <= 0) return 0;
                double share = SpikeSec / Seconds;
                return share < 0.005 ? 1 : share < 0.02 ? 2 : share < 0.06 ? 3 : 4;
            }
        }
    }

    // 날짜(줄) × 시간(칸) 지도. 칸을 누르면 그 시간, 날짜를 누르면 그날의 기록을 아래 목록에 보여 준다.
    sealed class HeatCard : Canvas
    {
        public const int Days = 14;
        static readonly string[] Week = { "일", "월", "화", "수", "목", "금", "토" };

        HeatCell[,] cells = new HeatCell[Days, 24];
        HeatCell[] byHour = new HeatCell[24];
        DateTime first = DateTime.Today.AddDays(1 - Days);
        int hoverRow = -1, hoverCol = -1;   // 칸 번호. hoverCol이 -1이면 날짜 이름 위
        public DateTime SelectedDay = DateTime.Today;
        public int SelectedHour = -1;       // -1 = 하루 전체
        public event Action Picked;

        public HeatCard()
        {
            AllowFocus();
            AccessibleName = "시간대별 튐 지도";
        }

        public void SetSlots(IEnumerable<HistorySlot> slots)
        {
            first = DateTime.Today.AddDays(1 - Days);
            cells = new HeatCell[Days, 24];
            byHour = new HeatCell[24];
            foreach (HistorySlot s in slots)
            {
                int row = (s.Start.Date - first).Days, h = s.Start.Hour;
                if (row < 0 || row >= Days) continue;
                if (cells[row, h] == null) cells[row, h] = new HeatCell();
                cells[row, h].Add(s);
                if (byHour[h] == null) byHour[h] = new HeatCell();
                byHour[h].Add(s);
            }
            Invalidate();
        }

        // 그날(hour가 -1) 또는 그 시간에 튄 횟수.
        public int SpikesAt(DateTime day, int hour)
        {
            int row = (day.Date - first).Days, n = 0;
            if (row < 0 || row >= Days) return 0;
            for (int h = 0; h < 24; h++)
                if ((hour < 0 || hour == h) && cells[row, h] != null) n += cells[row, h].Spikes;
            return n;
        }

        // 튐이 가장 최근에 있었던 날. 없으면 오늘.
        public DateTime LatestBusyDay()
        {
            for (int row = Days - 1; row >= 0; row--)
            {
                for (int h = 0; h < 24; h++)
                    if (cells[row, h] != null && cells[row, h].Spikes > 0) return first.AddDays(row);
            }
            return DateTime.Today;
        }

        public void Select(DateTime day, int hour)
        {
            SelectedDay = day.Date;
            SelectedHour = hour;
            Invalidate();
            if (Picked != null) Picked();
        }

        Rectangle Grid
        {
            get { return new Rectangle(S(96), S(68), Width - S(96) - S(20), S(15) * Days); }
        }

        Rectangle Cell(int row, int col)
        {
            Rectangle g = Grid;
            int x0 = g.X + (int)((long)g.Width * col / 24), x1 = g.X + (int)((long)g.Width * (col + 1) / 24);
            // 마지막 줄(모든 날의 합계)은 조금 띄운다.
            int y = g.Y + row * S(15) + (row == Days ? S(6) : 0);
            return new Rectangle(x0, y, x1 - x0, S(15));
        }

        // 가장 안쪽 정보: 어느 칸 위에 있는지. 날짜 이름 위면 col = -1. 아니면 false.
        bool HitTest(Point p, out int row, out int col)
        {
            row = col = -1;
            Rectangle g = Grid;
            if (p.Y < g.Y || p.X < S(16) || p.X >= g.Right) return false;
            row = (p.Y - g.Y) / S(15);
            if (row >= Days)
            {
                row = Days;
                if (!new Rectangle(g.X, Cell(Days, 0).Y, g.Width, S(15)).Contains(p)) return false;
            }
            col = p.X < g.X ? -1 : Math.Min(23, (p.X - g.X) * 24 / Math.Max(1, g.Width));
            return true;
        }

        static Color ColorOf(int severity)
        {
            switch (severity)
            {
                case -1: return Theme.Input;
                case 0: return Theme.Mix(Theme.Card, Theme.Ok, 0.28f);
                case 1: return Theme.Mix(Theme.Card, Theme.Warn, 0.45f);
                case 2: return Theme.Mix(Theme.Card, Theme.Warn, 0.85f);
                case 3: return Theme.Hex(0xFB923C);
                default: return Theme.Bad;
            }
        }

        protected override void Render(Graphics g)
        {
            Theme.Box(g, ClientRectangle, Theme.Card, ShowRing ? Theme.Accent : Theme.Border, S(16));
            Theme.Draw(g, "시간대별 튐", Theme.Bold(10f), Theme.Text, new Rectangle(S(20), S(12), S(200), S(24)), Theme.L);
            Legend(g);
            Font f = Theme.Ui(8f);
            for (int h = 0; h < 24; h += 3)
            {
                Rectangle c = Cell(0, h);
                Theme.Draw(g, h + "시", f, Theme.Muted, new Rectangle(c.X, c.Y - S(18), S(40), S(16)), Theme.L);
            }
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            for (int row = 0; row <= Days; row++)
            {
                DateTime day = first.AddDays(row);
                bool total = row == Days, sel = !total && day == SelectedDay;
                Rectangle head = Cell(row, 0);
                Color fg = sel ? Theme.Text : day.DayOfWeek == DayOfWeek.Sunday && !total ? Theme.Mix(Theme.Muted, Theme.Bad, 0.5f) : Theme.Sub;
                Theme.Draw(g, total ? "14일 합계" : day.ToString("M/d", Fmt.Inv) + " (" + Week[(int)day.DayOfWeek] + ")", sel ? Theme.Bold(8f) : f, fg,
                    new Rectangle(S(20), head.Y, S(74), S(15)), Theme.L);
                for (int h = 0; h < 24; h++)
                {
                    HeatCell c = total ? byHour[h] : cells[row, h];
                    Rectangle r = Cell(row, h);
                    using (var b = new SolidBrush(ColorOf(c == null ? -1 : c.Severity))) g.FillRectangle(b, r.X, r.Y, r.Width - S(2), r.Height - S(2));
                }
                if (row == hoverRow && !total) Outline(g, row, hoverCol, Theme.Sub);
                if (sel) Outline(g, row, SelectedHour, Theme.Accent);
            }
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Theme.Draw(g, HoverText(), Theme.Ui(8.5f), Theme.Sub, new Rectangle(S(20), Height - S(32), Width - S(40), S(20)), Theme.L);
        }

        // 칸 하나, 또는 col이 -1이면 그날 전체의 테두리.
        void Outline(Graphics g, int row, int col, Color c)
        {
            Rectangle a = Cell(row, Math.Max(0, col)), b = Cell(row, col < 0 ? 23 : col);
            using (var p = new Pen(c)) g.DrawRectangle(p, a.X - 1, a.Y - 1, b.Right - a.X - S(2) + 1, a.Height - S(2) + 1);
        }

        void Legend(Graphics g)
        {
            string[] names = { "감시 안 함", "안정", "조금", "자주", "심함" };
            int[] levels = { -1, 0, 1, 3, 4 };
            Font f = Theme.Ui(8f);
            int x = Width - S(20);
            for (int i = names.Length - 1; i >= 0; i--)
            {
                int w = Theme.Measure(names[i], f).Width;
                x -= w;
                Theme.Draw(g, names[i], f, Theme.Muted, new Rectangle(x, S(14), w + S(2), S(20)), Theme.L);
                x -= S(15);
                using (var b = new SolidBrush(ColorOf(levels[i]))) g.FillRectangle(b, x, S(19), S(10), S(10));
                x -= S(12);
            }
        }

        string HoverText()
        {
            if (hoverRow < 0) return "칸을 누르면 그 시간, 날짜를 누르면 그날의 기록을 아래에 보여 줘요";
            bool total = hoverRow == Days;
            if (total && hoverCol < 0) return "14일 동안 같은 시간대를 모두 합친 것이에요";
            DateTime day = first.AddDays(hoverRow);
            HeatCell c;
            string when = total ? "14일 합계 " + hoverCol + "시" : day.ToString("M월 d일", Fmt.Inv) + "(" + Week[(int)day.DayOfWeek] + ")" + (hoverCol < 0 ? "" : " " + hoverCol + "시");
            if (total) c = byHour[hoverCol];
            else if (hoverCol >= 0) c = cells[hoverRow, hoverCol];
            else c = Sum(hoverRow);
            if (c == null || c.Severity < 0) return when + " · 감시하지 않았어요";
            return when + " · 감시 " + Fmt.Span(c.Seconds) + " · 튐 " + c.Spikes + "회" + (c.SpikeSec > 0 ? "(" + Fmt.Span(c.SpikeSec) + ")" : "") +
                " · 핑 " + Fmt.Ms(c.Ping) + "(95% " + Fmt.Ms(c.P95) + ") · 손실 " + c.LossPct.ToString("0.0", Fmt.Inv) + "%";
        }

        // 하루의 합계. 합칠 것이 없으면 null.
        HeatCell Sum(int row)
        {
            HeatCell sum = null;
            for (int h = 0; h < 24; h++)
            {
                HeatCell c = cells[row, h];
                if (c == null) continue;
                if (sum == null) sum = new HeatCell();
                sum.Merge(c);
            }
            return sum;
        }

        // 표시한 기간 전체를 한 줄로.
        public string Summary()
        {
            HeatCell all = null;
            for (int h = 0; h < 24; h++)
            {
                if (byHour[h] == null) continue;
                if (all == null) all = new HeatCell();
                all.Merge(byHour[h]);
            }
            if (all == null || all.Seconds < 30) return "감시한 기록이 쌓이면 언제 자주 튀는지 보여 줘요";
            string text = "최근 14일 · 감시 " + Fmt.Span(all.Seconds) + " · 튐 " + all.Spikes + "회" + (all.SpikeSec > 0 ? "(" + Fmt.Span(all.SpikeSec) + ")" : "");
            // 감시 시간이 시간대마다 달라서 '1시간당 튄 시간'으로 견준다. 30분도 안 본 시간대는 빼고, 평균의 두 배는 되어야 몰린 것으로 본다.
            double mean = all.SpikeSec / all.Seconds, worst = 0;
            int at = -1;
            for (int h = 0; h < 24; h++)
            {
                if (byHour[h] == null || byHour[h].Seconds < 1800) continue;
                double share = byHour[h].SpikeSec / byHour[h].Seconds;
                if (share <= worst) continue;
                worst = share;
                at = h;
            }
            if (at >= 0 && all.Spikes >= 5 && worst >= 2 * mean) text += " · " + at + "시대에 가장 자주 튀어요";
            return text;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int row, col;
            if (!HitTest(e.Location, out row, out col)) row = col = -1;
            Cursor = row >= 0 && row < Days ? Cursors.Hand : Cursors.Default;
            if (row == hoverRow && col == hoverCol) return;
            hoverRow = row;
            hoverCol = col;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverRow < 0) return;
            hoverRow = hoverCol = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            int row, col;
            if (e.Button == MouseButtons.Left && HitTest(e.Location, out row, out col) && row < Days) Select(first.AddDays(row), col);
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        // 화살표로 칸을 옮긴다. 하루 전체는 0시의 왼쪽에 있다.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            DateTime day = SelectedDay;
            int hour = SelectedHour;
            if (e.KeyCode == Keys.Left) hour = Math.Max(-1, hour - 1);
            else if (e.KeyCode == Keys.Right) hour = Math.Min(23, hour + 1);
            else if (e.KeyCode == Keys.Up) day = day.AddDays(-1);
            else if (e.KeyCode == Keys.Down) day = day.AddDays(1);
            else return;
            e.Handled = true;
            if (day < first || day > first.AddDays(Days - 1) || (day == SelectedDay && hour == SelectedHour)) return;
            Select(day, hour);
        }
    }

    // 지난 기록: 최근 14일의 시간대별 튐과 그때의 기록. 감시를 끄고 켜도 이어진다.
    sealed class HistoryPage : Page
    {
        readonly TrayApp app;
        readonly HeatCard heat = new HeatCard();
        readonly EventList list = new EventList();
        readonly FlatButton report = new FlatButton("보고서 만들기", true);
        string head = "", status = "";
        Color statusColor = Theme.Sub;
        int headY;
        int shownVersion = -1, shownCount = -1;
        MonitorEngine shownEngine;
        DateTime shownAt = DateTime.MinValue, shownToday;
        bool picked;          // 사용자가 직접 골랐다. 그 전에는 튐이 있던 가장 최근 날을 보여 준다
        int loadId;           // 목록을 읽는 사이에 다른 칸을 골랐으면 앞의 결과는 버린다

        public HistoryPage(TrayApp app)
        {
            this.app = app;
            Title = "지난 기록";
            Controls.Add(heat);
            Controls.Add(list);
            Controls.Add(report);
            heat.Picked += delegate
            {
                picked = true;
                LoadList();
            };
            report.Click += delegate { MakeReport(); };
        }

        protected override void LayoutBody(Rectangle b)
        {
            int h = S(68) + S(15) * HeatCard.Days + S(6) + S(15) + S(42);
            heat.SetBounds(b.X, b.Y, b.Width, h);
            headY = b.Y + h + S(10);
            list.SetBounds(b.X, headY + S(26), b.Width, Math.Max(S(60), b.Bottom - headY - S(26)));
            report.SetBounds(b.Right - report.PreferredWidth, S(24), report.PreferredWidth, S(34));
        }

        protected override void RenderBody(Graphics g)
        {
            Theme.Draw(g, head, Theme.Bold(9.5f), Theme.Text, new Rectangle(heat.Left, headY, heat.Width, S(20)), Theme.L);
            int used = Theme.Measure(head, Theme.Bold(9.5f)).Width + S(16);
            Theme.Draw(g, status, Theme.Ui(8.5f), statusColor, new Rectangle(heat.Left + used, headY, Math.Max(0, heat.Width - used), S(20)), Theme.R);
        }

        public override void UpdateView(TrayApp app, EngineSnapshot s, bool force)
        {
            MonitorEngine eng = app.Engine;
            int version = app.History.Version;
            // 채우고 있는 10분 칸은 매초 바뀌지만 지도에서는 10초에 한 번이면 충분하다. 시계가 뒤로 가면 경과가 음수가 된다.
            double since = (DateTime.Now - shownAt).TotalSeconds;
            bool newDay = shownToday != DateTime.Today;
            if (force || version != shownVersion || eng != shownEngine || newDay || since >= 10 || since < 0)
            {
                shownVersion = version;
                shownAt = DateTime.Now;
                shownToday = DateTime.Today;
                heat.SetSlots(Slots(app));
                SetSubtitle(heat.Summary());
                if (!picked && heat.LatestBusyDay() != heat.SelectedDay)
                {
                    heat.SelectedDay = heat.LatestBusyDay();
                    shownCount = -1;
                }
            }
            if (force || eng != shownEngine || s.EventCount != shownCount)
            {
                shownEngine = eng;
                shownCount = s.EventCount;
                LoadList();
            }
        }

        static List<HistorySlot> Slots(TrayApp app)
        {
            List<HistorySlot> all = app.History.Since(DateTime.Today.AddDays(1 - HeatCard.Days)).ToList();
            HistorySlot now = app.Engine.CurrentSlot();
            if (now != null) all.Add(now);
            return all;
        }

        // 고른 날이나 시간의 기록을 읽어 목록에 채운다. 지난 감시의 기록은 파일에서 읽으므로 스레드 풀에서.
        void LoadList()
        {
            DateTime day = heat.SelectedDay;
            int hour = heat.SelectedHour;
            DateTime from = day.AddHours(Math.Max(0, hour)), to = hour < 0 ? from.AddDays(1) : from.AddHours(1);
            string when = day.ToString("M월 d일", Fmt.Inv) + (hour < 0 ? "" : " " + hour + "시");
            int id = ++loadId, counted = heat.SpikesAt(day, hour), keep = app.Cfg.LogKeepDays;
            MonitorEngine eng = app.Engine;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<SpikeEvent> events = Collect(eng, from, to);
                events.Reverse();
                // 지도는 180일치를 따로 두므로, 보존 기간이 지나 자세한 기록이 전부 또는 일부 지워진 날이 있을 수 있다.
                bool deleted = events.Count < counted &&
                    ((keep > 0 && from < DateTime.Now.AddDays(-keep)) || to <= PastLog.Oldest(Settings.LogRoot));
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (id != loadId) return;
                        list.EmptyText = deleted ? "자세한 기록은 보존 기간이 지나 지워졌어요 (설정 화면의 '기록 보존')" : when + "에는 기록된 튐이 없어요";
                        list.SetEvents(events.ToArray());
                        head = when + " · " + (deleted ? counted + "회 (자세한 기록은 " + events.Count + "회만 남아 있어요)" : events.Count + "회");
                        Invalidate();
                    }));
                }
                catch { }   // 종료 중
            });
        }

        // 지난 감시의 기록과 지금 감시의 목록을 합쳐 시간순으로.
        public static List<SpikeEvent> Collect(MonitorEngine eng, DateTime from, DateTime to)
        {
            List<SpikeEvent> events = PastLog.Between(Settings.LogRoot, from, to, eng.LogDir);
            SpikeEvent[] live = eng.CopyEvents();
            if (eng.Trimmed && live.Length > 0)
            {
                // 튐이 아주 많아 목록에서 밀려난 앞부분은 파일에만 있다. 파일에는 초까지만 적혀 있어서 초 단위로 견준다.
                DateTime kept = live[0].Start.AddTicks(-(live[0].Start.Ticks % TimeSpan.TicksPerSecond));
                events.AddRange(PastLog.Of(eng.LogDir).Where(e => e.Start < kept && e.Start >= from && e.Start < to));
            }
            events.AddRange(live.Where(e => e.Start >= from && e.Start < to));
            events.Sort((a, b) => a.Start.CompareTo(b.Start));
            return events;
        }

        void MakeReport()
        {
            MonitorEngine eng = app.Engine;
            EngineSnapshot snap = eng.Snapshot();
            if (snap.Stage == MonitorEngine.StageChecking || snap.Stage == MonitorEngine.StagePath)
            {
                Status("아직 연결을 확인하는 중이에요. 잠시 뒤에 다시 눌러 주세요", Theme.Warn);
                return;
            }
            report.Enabled = false;
            Status("보고서를 만드는 중이에요...", Theme.Sub);
            FixInfo fix = eng.CopyFixInfo();
            // 다른 곳(회사, 테더링 등)에서 잰 것이 섞이면 이 회선의 보고서가 아니다. 네트워크를 적기 전의 옛 기록은 넣는다.
            // 인터넷이 끊긴 채로 앱을 켰으면 마지막으로 감시한 네트워크의 것으로 만든다.
            List<HistorySlot> all = Slots(app);
            string net = eng.NetId;
            if (net.Length == 0) net = all.Select(s => s.Net).LastOrDefault(n => n.Length > 0) ?? "";
            // 네트워크를 옮긴 10분은 두 곳의 튐이 섞여 있어서 통째로 뺀다.
            var mixed = new HashSet<DateTime>(all.Where(s => s.Net.Length > 0 && s.Net != net).Select(s => s.Start));
            HistorySlot[] slots = all.Where(s => (s.Net.Length == 0 || s.Net == net) && !mixed.Contains(s.Start)).ToArray();
            var d = new ReportData
            {
                To = DateTime.Now,
                UsualRoute = eng.UsualRoute(),
                Targets = app.Cfg.Targets,
                Connected = snap.Targets.Length > 0,
                NoRouter = Categories.NoRouter,
                IspHop = snap.Targets.Where(t => t.Local && t.Label != MonitorEngine.SelfLabel).Skip(Categories.NoRouter ? 0 : 1).Select(t => t.Address).FirstOrDefault(),
                Adapter = fix.NicDescription,
                Wireless = snap.Wireless,
                LinkMbps = fix.LinkMbps,
                SpikeMs = app.Cfg.SpikeMs,
                IntervalMs = app.Cfg.IntervalMs,
                Line = app.Line,
            };
            ThreadPool.QueueUserWorkItem(delegate
            {
                string path = null, error = null;
                try
                {
                    // 보존 기간이 지나 자세한 기록이 지워진 날은 뺀다: 감시했는데 지연이 없던 날처럼 보인다.
                    DateTime oldest = HistorySlot.SlotOf(PastLog.Oldest(Settings.LogRoot));
                    d.Slots = slots.Where(s => s.Start >= oldest).ToArray();
                    d.From = d.Slots.Length > 0 ? d.Slots.Min(s => s.Start) : d.To;
                    var mine = new HashSet<DateTime>(d.Slots.Select(s => s.Start));
                    d.Events = Collect(eng, d.From, d.To).Where(e => mine.Contains(HistorySlot.SlotOf(e.Start))).ToList();
                    // 끊긴 채로 켰으면 공유기가 있는 연결인지 지금은 알 수 없다. 마지막 기록에 적힌 구간 이름으로 안다 ('통신사 너머'는 어느 쪽이든 이름이 같다).
                    SpikeEvent last = d.Events.LastOrDefault(e => e.Cat != Category.Beyond);
                    if (!d.Connected && last != null) d.NoRouter = last.NoRouter;
                    path = Report.Save(d, Path.Combine(Settings.DataDir, "reports"));
                }
                catch (Exception ex) { error = ex.Message; }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        report.Enabled = true;
                        if (error != null)
                        {
                            Status("보고서를 만들지 못했어요: " + error, Theme.Bad);
                            return;
                        }
                        Status("만들었어요 · " + path, Theme.Ok);
                        // 직접 띄우면 새로 뜨는 브라우저가 이 프로세스의 낮은 우선순위를 물려받으므로 셸을 거친다.
                        try { Process.Start("explorer.exe", "\"" + path + "\""); }
                        catch { }
                    }));
                }
                catch { }   // 종료 중
            });
        }

        void Status(string text, Color c)
        {
            status = text;
            statusColor = c;
            Invalidate();
        }
    }
}
